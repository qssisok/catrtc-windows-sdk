// CatDualBusMixer.cs
// 按 kb/02-audio-quality-and-3a-spec.md 第三节与 kb/05 第三节实现零 GC Span<float> 双总线 (Publish/Playout) 48kHz 立体声混音器。

using System;
using System.Runtime.CompilerServices;

namespace Keke.CatRTC.Net.Audio;

public sealed class CatDualBusMixer
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int FramesPer10Ms = 480;
    public const int FloatsPer10MsStereo = FramesPer10Ms * Channels; // 960 floats

    public const float SoftLimitKnee = 0.85f;
    public const float SoftLimitCeiling = 0.99f;

    private volatile bool _micMuted = true;
    private volatile int _recordingVolumePercent = 100; // 0 ~ 200%
    private volatile int _bgmPublishVolumePercent = 80; // 0 ~ 100%
    private volatile int _bgmPlayoutVolumePercent = 80; // 0 ~ 100%
    private volatile int _loopbackPublishVolumePercent = 80; // 0 ~ 100%
    private volatile bool _remoteMuted;

    public void SetMicMuted(bool muted) => _micMuted = muted;
    public void SetRecordingVolume(int percent) => _recordingVolumePercent = Math.Clamp(percent, 0, 200);
    public void SetBgmPublishVolume(int percent) => _bgmPublishVolumePercent = Math.Clamp(percent, 0, 100);
    public void SetBgmPlayoutVolume(int percent) => _bgmPlayoutVolumePercent = Math.Clamp(percent, 0, 100);
    public void SetLoopbackPublishVolume(int percent) => _loopbackPublishVolumePercent = Math.Clamp(percent, 0, 100);
    public void SetRemoteMuted(bool muted) => _remoteMuted = muted;

    /// <summary>
    /// 防爆音软限幅器 (kb/02 第三节)：|x| &lt;= 0.85 线性直通；|x| &gt; 0.85 使用平滑 tanh 压制在 0.99 (-0.1 dBFS) 以内。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SoftClipSample(float x)
    {
        float absX = MathF.Abs(x);
        if (absX <= SoftLimitKnee)
        {
            return x;
        }
        const float headroom = SoftLimitCeiling - SoftLimitKnee; // 0.14f
        float compressed = SoftLimitKnee + headroom * MathF.Tanh((absX - SoftLimitKnee) / headroom);
        return x >= 0f
            ? MathF.Min(compressed, SoftLimitCeiling)
            : MathF.Max(-compressed, -SoftLimitCeiling);
    }

    /// <summary>
    /// 零堆分配混合 10ms 上行推流总线 (Publish Bus: 麦克风/声卡输入 + 文件伴奏 + Win10/11 单进程播放器内录)。
    /// 本地小游戏音效 (PlayEffect) 严禁混入此总线，确保 publish=false。
    /// </summary>
    public void MixPublishBusZeroGc(
        ReadOnlySpan<float> micOrSoundCardStereo,
        ReadOnlySpan<float> fileBgmStereo,
        ReadOnlySpan<float> processLoopbackStereo,
        Span<float> destinationPublishStereo)
    {
        float micGain = _micMuted ? 0f : _recordingVolumePercent / 100f;
        float bgmGain = _bgmPublishVolumePercent / 100f;
        float loopGain = _loopbackPublishVolumePercent / 100f;

        int len = destinationPublishStereo.Length;
        for (int i = 0; i < len; i++)
        {
            float sum = 0f;
            if (i < micOrSoundCardStereo.Length)
            {
                sum += micOrSoundCardStereo[i] * micGain;
            }
            if (i < fileBgmStereo.Length)
            {
                sum += fileBgmStereo[i] * bgmGain;
            }
            if (i < processLoopbackStereo.Length)
            {
                sum += processLoopbackStereo[i] * loopGain;
            }
            destinationPublishStereo[i] = SoftClipSample(sum);
        }
    }

    /// <summary>
    /// 零堆分配混合 10ms 本地监听总线 (Playout Bus: 远端队友语音 + 本地伴奏监听 + 小游戏本地音效)。
    /// </summary>
    public void MixPlayoutBusZeroGc(
        ReadOnlySpan<float> remoteNetStereo,
        ReadOnlySpan<float> fileBgmStereo,
        ReadOnlySpan<float> localEffectsStereo,
        int effectVolumePercent,
        Span<float> destinationPlayoutStereo)
    {
        bool muteRemote = _remoteMuted;
        float bgmPlayGain = _bgmPlayoutVolumePercent / 100f;
        float fxGain = Math.Clamp(effectVolumePercent, 0, 100) / 100f;

        int len = destinationPlayoutStereo.Length;
        for (int i = 0; i < len; i++)
        {
            float sum = 0f;
            if (!muteRemote && i < remoteNetStereo.Length)
            {
                sum += remoteNetStereo[i];
            }
            if (i < fileBgmStereo.Length)
            {
                sum += fileBgmStereo[i] * bgmPlayGain;
            }
            if (i < localEffectsStereo.Length)
            {
                sum += localEffectsStereo[i] * fxGain;
            }
            destinationPlayoutStereo[i] = SoftClipSample(sum);
        }
    }
}
