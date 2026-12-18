// CatRtcEngine.cs
// CatRTC.Net (Windows .NET 8) 全功能核心引擎实现：
// 串联 WASAPI/ASIO 双驱动声卡全双工流 + Win10/11 指定播放器单进程伴奏内录 + NAudio 48kHz 流式伴奏/音效池 +
// 人声 80Hz HPF/AGC (声卡直通档全旁路) + 零 GC Span<float> 双总线软限幅混音 + Pinned 内存指针 P/Invoke 推拉流。

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Keke.CatRTC.Net.Audio;
using Keke.CatRTC.Net.Crypto;
using Keke.CatRTC.Net.Protocol;

namespace Keke.CatRTC.Net;

public static class CatErrorCode
{
    public const int Ok = 0;
    public const int EngineUninitialized = -1;
    public const int PublishUnauthorized = -5;
    public const int MicPermissionDenied = 1001;
    public const int AudioDeviceBusy = 1002;
    public const int WsSignalTimeout = 2001;
    public const int IceMediaFailed = 2002;
    public const int TokenExpired = 2003;
}

public sealed class CatRtcEngine : ICatRtcEngine
{
    private readonly CatAudioDeviceManager _deviceManager = new();
    private readonly CatDualBusMixer _mixer = new();
    private readonly CatVoiceDspProcessor _voiceDsp = new();
    private readonly CatBgmAndEffectMixer _bgmAndEffects = new();
    private readonly ProcessLoopbackCapture _processLoopback = new();
    private readonly CatTokenExpiryMonitor _tokenExpiryMonitor = new();
    private readonly CatGatewayClient? _gatewayClient;

    // 预分配固定托管缓冲区 (Pinned Array)，严禁在 10ms 实时音频线程中分配托管堆触发 GC 抖动
    private readonly float[] _pinnedPublishStereo10Ms;
    private readonly GCHandle _pinnedPublishHandle;
    private readonly float[] _pinnedRemoteStereo10Ms;
    private readonly GCHandle _pinnedRemoteHandle;

    private readonly float[] _scratchVoice10Ms = new float[CatDualBusMixer.FloatsPer10MsStereo];
    private readonly float[] _scratchBgm10Ms = new float[CatDualBusMixer.FloatsPer10MsStereo];
    private readonly float[] _scratchSfx10Ms = new float[CatDualBusMixer.FloatsPer10MsStereo];
    private readonly float[] _scratchLoopback10Ms = new float[CatDualBusMixer.FloatsPer10MsStereo];

    private IntPtr _nativeHandle;
    private Timer? _speakerVolumeTimer;
    private CatRtcConfig? _currentConfig;
    private CatFrameCryptor? _frameCryptor;
    private CatAudioProfile _profile = CatAudioProfile.StudioDirect;
    private CatRole _role = CatRole.Audience;
    private string? _inputDeviceId;
    private WindowsAudioDriverType _driverType = WindowsAudioDriverType.WasapiShared;
    private string? _outputDeviceId;
    private volatile bool _isJoined;
    private volatile bool _isMicMuted = true;
    private volatile int _lastLocalVolume0To255;
    private int _consecutiveConnectFailures;

    public event Action<string, string, int>? OnJoinedRoom;
    public event Action<string>? OnRemoteUserJoined;
    public event Action<string, int>? OnRemoteUserLeft;
    public event Action<string, bool>? OnRemoteAudioMuted;
    public event Action<IReadOnlyList<(string Uid, int Volume)>>? OnActiveSpeakersVolume;
    public event Action? OnTokenPrivilegeWillExpire;
    public event Action<int, string>? OnConnectionFatalError;
    public event Action<CatRtcConfig>? OnServerTriggeredAgoraFallback;

    public CatRtcEngine(CatGatewayClient? gatewayClient = null)
    {
        _gatewayClient = gatewayClient;
        _pinnedPublishStereo10Ms = GC.AllocateArray<float>(CatDualBusMixer.FloatsPer10MsStereo, pinned: true);
        _pinnedPublishHandle = GCHandle.Alloc(_pinnedPublishStereo10Ms, GCHandleType.Pinned);
        _pinnedRemoteStereo10Ms = GC.AllocateArray<float>(CatDualBusMixer.FloatsPer10MsStereo, pinned: true);
        _pinnedRemoteHandle = GCHandle.Alloc(_pinnedRemoteStereo10Ms, GCHandleType.Pinned);
    }

    public Task<int> JoinAudioAsync(CatRtcConfig config) => JoinInternalAsync(config, is1v1: true);

    public Task<int> JoinRoomAudioAsync(CatRtcConfig config) => JoinInternalAsync(config, is1v1: false);

    private async Task<int> JoinInternalAsync(CatRtcConfig config, bool is1v1)
    {
        if (string.IsNullOrWhiteSpace(config.RoomId) || string.IsNullOrWhiteSpace(config.Token))
        {
            return CatErrorCode.TokenExpired;
        }

        long started = Environment.TickCount64;
        _currentConfig = config;
        _profile = config.AudioProfile;
        _role = is1v1 ? CatRole.Broadcaster : CatRole.Audience;
        _isMicMuted = !is1v1;
        _mixer.SetMicMuted(_isMicMuted);
        _voiceDsp.Reset();

        _frameCryptor = !string.IsNullOrEmpty(config.EncryptionKey)
            ? new CatFrameCryptor(config.EncryptionKey, config.EncryptionSalt ?? "keke_rtc_salt_v1")
            : null;

        // 1. 创建底层 Rust catrtc_ffi 原生 WebRTC 实例
        try
        {
            string optsJson = JsonSerializer.Serialize(new
            {
                room_id = config.RoomId,
                uid = config.Uid,
                ws_url = config.WsUrl,
                backup_ws_url = config.BackupWsUrl,
                token = config.Token,
                fmtp = CatOpusSdpRewriter.GetFmtpParameters(_profile),
                opus_audio_mode = _profile != CatAudioProfile.VoiceChat,
                encryption_key = config.EncryptionKey ?? "",
                encryption_salt = config.EncryptionSalt ?? "keke_rtc_salt_v1"
            });
            _nativeHandle = CatRtcNativeFfi.CreateEngine(optsJson);
            if (_nativeHandle == IntPtr.Zero)
            {
                return await HandleConnectFailureAsync(config, CatErrorCode.WsSignalTimeout, "ffi_connect_failed").ConfigureAwait(false);
            }
            _ = CatRtcNativeFfi.SetMicEnabled(_nativeHandle, _isMicMuted ? 0 : 1);
        }
        catch (DllNotFoundException)
        {
            // 纯托管音频单测环境未放置 catrtc_ffi.dll 时保持托管音频管线工作
            _nativeHandle = IntPtr.Zero;
        }

        // 2. 启动 Windows WASAPI / ASIO 全双工 10ms 硬件音频流
        _ = _deviceManager.StartDuplexHardwareStream(_inputDeviceId, _driverType, _outputDeviceId, OnRealtimeHardwareDuplex10Ms);

        _consecutiveConnectFailures = 0;
        _isJoined = true;
        ScheduleTokenExpiry(config.Token);
        Start200MsSpeakerVolumeTimer();

        int elapsed = (int)(Environment.TickCount64 - started);
        OnJoinedRoom?.Invoke(config.RoomId, config.Uid, elapsed);
        return CatErrorCode.Ok;
    }

    public void RefreshAuthInfo(string token)
    {
        if (_currentConfig is not null)
        {
            _currentConfig = _currentConfig with { Token = token };
        }
        if (_nativeHandle != IntPtr.Zero)
        {
            try { _ = CatRtcNativeFfi.UpdateToken(_nativeHandle, token); } catch { }
        }
        ScheduleTokenExpiry(token);
    }

    public Task LeaveChannelAsync()
    {
        _isJoined = false;
        _role = CatRole.Audience;
        _isMicMuted = true;
        _mixer.SetMicMuted(true);
        _tokenExpiryMonitor.Cancel();
        Stop200MsSpeakerVolumeTimer();
        _deviceManager.StopDuplexHardwareStream();
        _processLoopback.Stop();
        _bgmAndEffects.StopBgm();
        _bgmAndEffects.StopAllEffects();

        IntPtr handle = Interlocked.Exchange(ref _nativeHandle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            try { CatRtcNativeFfi.DestroyEngine(handle); } catch { }
        }
        return Task.CompletedTask;
    }

    public Task<bool> SetRoleTypeAsync(CatRole role)
    {
        if (!_isJoined) return Task.FromResult(false);
        _role = role;
        if (role == CatRole.Audience)
        {
            _isMicMuted = true;
            _mixer.SetMicMuted(true);
            _processLoopback.Stop();
            _bgmAndEffects.StopBgm();
            if (_nativeHandle != IntPtr.Zero)
            {
                try { _ = CatRtcNativeFfi.SetMicEnabled(_nativeHandle, 0); } catch { }
            }
        }
        return Task.FromResult(true);
    }

    public bool SetAudioProfile(CatAudioProfile profile)
    {
        _profile = profile;
        return true;
    }

    public void SetMuteLocalAudioStream(bool mute)
    {
        _isMicMuted = mute || _role != CatRole.Broadcaster;
        _mixer.SetMicMuted(_isMicMuted);
        if (_nativeHandle != IntPtr.Zero)
        {
            try { _ = CatRtcNativeFfi.SetMicEnabled(_nativeHandle, _isMicMuted ? 0 : 1); } catch { }
        }
    }

    public int SetMuteLocalMicIgnoreMusic(bool mute)
    {
        if (!_isJoined) return CatErrorCode.EngineUninitialized;
        _isMicMuted = mute;
        _mixer.SetMicMuted(mute);
        return CatErrorCode.Ok;
    }

    public void SetMuteAllRemoteAudioStreams(bool mute) => _mixer.SetRemoteMuted(mute);

    public IReadOnlyList<CatAudioDeviceInfo> EnumerateInputDevices() => _deviceManager.EnumerateInputDevices();
    public IReadOnlyList<CatAudioDeviceInfo> EnumerateOutputDevices() => _deviceManager.EnumerateOutputDevices();

    public void SetInputDevice(string deviceId, WindowsAudioDriverType driverType)
    {
        _inputDeviceId = deviceId;
        _driverType = driverType;
        if (driverType is WindowsAudioDriverType.Asio or WindowsAudioDriverType.WasapiExclusive)
        {
            _profile = CatAudioProfile.StudioDirect;
        }
        if (_isJoined)
        {
            _ = _deviceManager.StartDuplexHardwareStream(_inputDeviceId, _driverType, _outputDeviceId, OnRealtimeHardwareDuplex10Ms);
        }
    }

    public void SetOutputDevice(string deviceId)
    {
        _outputDeviceId = deviceId;
        if (_isJoined)
        {
            _ = _deviceManager.StartDuplexHardwareStream(_inputDeviceId, _driverType, _outputDeviceId, OnRealtimeHardwareDuplex10Ms);
        }
    }

    public bool StartProcessLoopback(uint targetProcessId, int publishVolume = 80)
    {
        if (!_isJoined || _role != CatRole.Broadcaster) return false;
        _mixer.SetLoopbackPublishVolume(publishVolume);
        return _processLoopback.Start(targetProcessId);
    }

    public void StopProcessLoopback() => _processLoopback.Stop();

    /// <summary>
    /// 10ms 实时硬件全双工回调（零堆内存分配）：
    /// 1. 仅对麦克风人声运行 80Hz HPF + AGC（StudioDirect 声卡档 100% 旁路）；
    /// 2. 读取文件伴奏、Win10/11 指定音乐播放器单进程内录与小游戏本地音效；
    /// 3. 上行 Publish Bus 零拷贝推入 catrtc_ffi.dll；下行 Playout Bus 送入声卡/耳机输出。
    /// </summary>
    private unsafe void OnRealtimeHardwareDuplex10Ms(ReadOnlySpan<float> capturedMic48KStereo, Span<float> playout48KStereo)
    {
        if (!_isJoined)
        {
            playout48KStereo.Clear();
            return;
        }

        // 1. 拉取远端下行混音流
        if (_nativeHandle != IntPtr.Zero)
        {
            float* remotePtr = (float*)_pinnedRemoteHandle.AddrOfPinnedObject();
            _ = CatRtcNativeFfi.PullPlayoutStereoFloat32Frame10Ms(_nativeHandle, remotePtr, CatDualBusMixer.FramesPer10Ms);
        }
        else
        {
            Array.Clear(_pinnedRemoteStereo10Ms);
        }

        // 2. 拉取伴奏与本地小游戏音效
        _bgmAndEffects.ReadBgmStereo10Ms(_scratchBgm10Ms);
        _bgmAndEffects.MixActiveEffectsInto(_scratchSfx10Ms);

        // 3. 混合本地监听总线 (Playout Bus)
        _mixer.MixPlayoutBusZeroGc(_pinnedRemoteStereo10Ms, _scratchBgm10Ms, _scratchSfx10Ms, 100, playout48KStereo);

        // 4. 若当前在麦上作为主播，混合上行推流总线 (Publish Bus，不含本地小游戏音效!) 并零拷贝推入 FFI
        if (_role == CatRole.Broadcaster)
        {
            if (capturedMic48KStereo.Length >= _scratchVoice10Ms.Length)
            {
                capturedMic48KStereo[.._scratchVoice10Ms.Length].CopyTo(_scratchVoice10Ms);
            }
            else
            {
                Array.Clear(_scratchVoice10Ms);
            }
            _voiceDsp.ProcessVoiceInPlace(_scratchVoice10Ms, _profile);

            if (_processLoopback.IsCapturing)
            {
                _processLoopback.ReadStereo10Ms(_scratchLoopback10Ms);
            }
            else
            {
                Array.Clear(_scratchLoopback10Ms);
            }

            _mixer.MixPublishBusZeroGc(_scratchVoice10Ms, _scratchBgm10Ms, _scratchLoopback10Ms, _pinnedPublishStereo10Ms);
            _lastLocalVolume0To255 = CatVoiceDspProcessor.ComputeVolume0To255(_pinnedPublishStereo10Ms);

            if (_nativeHandle != IntPtr.Zero)
            {
                float* pubPtr = (float*)_pinnedPublishHandle.AddrOfPinnedObject();
                _ = CatRtcNativeFfi.PushStereoFloat32Frame10Ms(_nativeHandle, pubPtr, CatDualBusMixer.FramesPer10Ms);
            }
        }
        else
        {
            _lastLocalVolume0To255 = 0;
        }
    }

    public int PlayBackgroundMusic(string filePath, int loopCount = 1)
    {
        if (!_isJoined) return CatErrorCode.EngineUninitialized;
        if (_role != CatRole.Broadcaster) return CatErrorCode.PublishUnauthorized;
        return _bgmAndEffects.StartBgm(filePath, loopCount);
    }

    public void PauseAudioMixing() => _bgmAndEffects.PauseBgm();
    public void ResumeAudioMixing() { if (_role == CatRole.Broadcaster) _bgmAndEffects.ResumeBgm(); }
    public void StopAudioMixing() => _bgmAndEffects.StopBgm();
    public void AdjustAudioMixingPlayoutVolume(int volume) => _mixer.SetBgmPlayoutVolume(volume);
    public void AdjustAudioMixingPublishVolume(int volume) => _mixer.SetBgmPublishVolume(volume);
    public int GetAudioMixingPositionMs() => _bgmAndEffects.GetBgmPositionMs();
    public void SetAudioMixingPositionMs(int positionMs) => _bgmAndEffects.SeekBgmPositionMs(positionMs);

    public bool PlayEffect(string key, string filePath, int loops = 1, int volume = 100)
    {
        if (!_isJoined) return false;
        return _bgmAndEffects.PlayEffect(key, filePath, loops, volume);
    }

    public void SetEffectVolume(string key, int volume) => _bgmAndEffects.SetEffectVolume(key, volume);

    public void StopEffect(string key) => _bgmAndEffects.StopEffect(key);

    private async Task<int> HandleConnectFailureAsync(CatRtcConfig cfg, int code, string detail)
    {
        int fails = Interlocked.Increment(ref _consecutiveConnectFailures);
        OnConnectionFatalError?.Invoke(code, detail);
        if (fails >= 2 && _gatewayClient is not null)
        {
            try
            {
                CatFallbackDecision fb = await _gatewayClient.ReportFallbackAsync(cfg.Uid, cfg.RoomId, code, detail).ConfigureAwait(false);
                if (fb.Triggered && fb.NewSession is not null)
                {
                    OnServerTriggeredAgoraFallback?.Invoke(fb.NewSession);
                }
            }
            catch { /* ignore network failure during fallback report */ }
        }
        return code;
    }

    private void ScheduleTokenExpiry(string jwt)
    {
        _tokenExpiryMonitor.Schedule(jwt, () =>
        {
            if (_isJoined) OnTokenPrivilegeWillExpire?.Invoke();
        });
    }

    private void Start200MsSpeakerVolumeTimer()
    {
        Stop200MsSpeakerVolumeTimer();
        _speakerVolumeTimer = new Timer(_ =>
        {
            if (!_isJoined || _currentConfig is null) return;
            int vol = _lastLocalVolume0To255;
            if (_role == CatRole.Broadcaster && vol > 0)
            {
                OnActiveSpeakersVolume?.Invoke(new[] { (_currentConfig.Uid, vol) });
            }
        }, null, 200, 200);
    }

    private void Stop200MsSpeakerVolumeTimer()
    {
        _speakerVolumeTimer?.Dispose();
        _speakerVolumeTimer = null;
    }

    public async ValueTask DisposeAsync()
    {
        await LeaveChannelAsync().ConfigureAwait(false);
        _tokenExpiryMonitor.Dispose();
        _deviceManager.Dispose();
        _bgmAndEffects.Dispose();
        _processLoopback.Dispose();
        if (_pinnedPublishHandle.IsAllocated) _pinnedPublishHandle.Free();
        if (_pinnedRemoteHandle.IsAllocated) _pinnedRemoteHandle.Free();
    }
}
