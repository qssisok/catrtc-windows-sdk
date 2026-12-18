// ICatRtcEngine.cs
// CatRTC.Net (Windows C# / .NET 8) — 权威契约见 kb/03-protocol-and-sdk-contract.md
// 声卡 WASAPI / ASIO 与 Win10+ 进程级伴奏内录规范见 kb/05-clients-ios-android-windows.md

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Keke.CatRTC.Net;

public enum CatAudioProfile
{
    VoiceChat,    // 48kHz 1ch, 48kbps VOIP, DTX=on
    MusicStereo,  // 48kHz 2ch, 128kbps AUDIO, 人声/伴奏双轨分离混音
    StudioDirect  // 48kHz 2ch, 192kbps AUDIO CBR, 声卡机架原声直通(3A与高通滤波全关)
}

public enum CatRole
{
    Broadcaster = 1,
    Audience = 2
}

public enum WindowsAudioDriverType
{
    WasapiShared,    // 标准声卡/耳机低延迟模式
    WasapiExclusive, // 独占模式绕过系统混音
    Asio             // 专业外置声卡机架直连 (< 8ms)
}

public sealed record CatAudioDeviceInfo(
    string DeviceId,
    string FriendlyName,
    WindowsAudioDriverType DriverType,
    int Channels,
    int SampleRate);

public sealed record CatRtcConfig(
    string Provider,
    string RoomId,
    string Uid,
    string Token,
    string? WsUrl,
    string? BackupWsUrl = null,
    CatAudioProfile AudioProfile = CatAudioProfile.StudioDirect,
    string? EncryptionKey = null,
    string? EncryptionSalt = null);

public interface ICatRtcEngine : IAsyncDisposable
{
    event Action<string, string, int>? OnJoinedRoom;
    event Action<string>? OnRemoteUserJoined;
    event Action<string, int>? OnRemoteUserLeft;
    event Action<string, bool>? OnRemoteAudioMuted;
    event Action<IReadOnlyList<(string Uid, int Volume)>>? OnActiveSpeakersVolume;
    event Action? OnTokenPrivilegeWillExpire;
    event Action<int, string>? OnConnectionFatalError;

    Task<int> JoinAudioAsync(CatRtcConfig config);
    Task<int> JoinRoomAudioAsync(CatRtcConfig config);
    void RefreshAuthInfo(string token);
    Task LeaveChannelAsync();

    Task<bool> SetRoleTypeAsync(CatRole role);
    bool SetAudioProfile(CatAudioProfile profile);

    void SetMuteLocalAudioStream(bool mute);
    int SetMuteLocalMicIgnoreMusic(bool mute);
    void SetMuteAllRemoteAudioStreams(bool mute);

    // Windows 专属声卡与单进程无回声伴奏内录能力
    IReadOnlyList<CatAudioDeviceInfo> EnumerateInputDevices();
    IReadOnlyList<CatAudioDeviceInfo> EnumerateOutputDevices();
    void SetInputDevice(string deviceId, WindowsAudioDriverType driverType);
    void SetOutputDevice(string deviceId);

    /// <summary>
    /// 使用 Win10(2004+)/Win11 ActivateAudioInterfaceAsync 仅捕获指定播放器进程(如网易云/QQ音乐)音频混入推流，
    /// 彻底避免把房间队友语音或系统提示音录进去产生回声。
    /// </summary>
    bool StartProcessLoopback(uint targetProcessId, int publishVolume = 80);
    void StopProcessLoopback();

    // 伴奏混音与小游戏本地音效
    int PlayBackgroundMusic(string filePath, int loopCount = 1);
    void PauseAudioMixing();
    void ResumeAudioMixing();
    void StopAudioMixing();
    void AdjustAudioMixingPlayoutVolume(int volume);
    void AdjustAudioMixingPublishVolume(int volume);
    int GetAudioMixingPositionMs();
    void SetAudioMixingPositionMs(int positionMs);

    bool PlayEffect(string key, string filePath, int loops = 1, int volume = 100);
    void SetEffectVolume(string key, int volume);
    void StopEffect(string key);
}

/// <summary>
/// 与底层 Rust livekit-ffi (catrtc_ffi.dll) 零拷贝交互的原生 P/Invoke 声明 (.NET 8 LibraryImport)。
/// 实时音频线程必须传入固定内存指针，严禁在 10ms 回调中分配托管堆数组触发 GC。
/// </summary>
internal static partial class CatRtcNativeFfi
{
    private const string DllName = "catrtc_ffi";

    [LibraryImport(DllName, EntryPoint = "catrtc_engine_create", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial IntPtr CreateEngine(string jsonOptions);

    [LibraryImport(DllName, EntryPoint = "catrtc_push_stereo_f32_10ms")]
    internal static unsafe partial int PushStereoFloat32Frame10Ms(
        IntPtr engineHandle,
        float* interleavedStereo48kPcm, // 固定 480 frames * 2 channels = 960 floats
        int framesPerChannel);

    [LibraryImport(DllName, EntryPoint = "catrtc_pull_playout_stereo_f32_10ms")]
    internal static unsafe partial int PullPlayoutStereoFloat32Frame10Ms(
        IntPtr engineHandle,
        float* outInterleavedStereo48kPcm,
        int framesPerChannel);

    [LibraryImport(DllName, EntryPoint = "catrtc_set_mic_enabled")]
    internal static partial int SetMicEnabled(IntPtr engineHandle, int enabled);

    [LibraryImport(DllName, EntryPoint = "catrtc_update_token", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int UpdateToken(IntPtr engineHandle, string tokenUtf8);

    [LibraryImport(DllName, EntryPoint = "catrtc_engine_destroy")]
    internal static partial void DestroyEngine(IntPtr engineHandle);
}
