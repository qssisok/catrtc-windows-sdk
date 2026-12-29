// ICatRtcEngine.cs
// CatRTC.Net (Windows C# / .NET 8) — 权威契约见 kb/03-protocol-and-sdk-contract.md
// 声卡 WASAPI / ASIO 与 Win10+ 进程级伴奏内录规范见 kb/05-clients-ios-android-windows.md

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Keke.CatRTC.Net;

public enum CatAudioProfile
{
    VoiceChat,    // 48kHz 1ch, 48kbps VOIP, DTX=on
    MusicStereo,  // 48kHz 2ch, 128kbps AUDIO, 人声/伴奏双轨分离混音
    StudioDirect  // 48kHz 2ch, 192kbps AUDIO CBR, 外部采集与输出条件允许时声卡直通
}

public enum CatVoiceEffect { Original, Bright, Deep }
public enum CatReverb { Off, Room, Hall }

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
    CatAudioProfile AudioProfile = CatAudioProfile.MusicStereo,
    string? EncryptionKey = null,
    string? EncryptionSalt = null)
{
    public long RouteVersion { get; init; }
    /// <summary>True only when this session's SFU explicitly supports stereo microphone publications.</summary>
    public bool StereoSupported { get; init; }
    public string? Region { get; init; }
    public string? NodeId { get; init; }
    public string? AppId { get; init; }
    public string? MediaRoomId { get; init; }
    internal string SignalRoom => MediaRoomId ?? RoomId;
}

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
    /// <summary>auto, direct or processed. Bypass requires a confirmed external capture and protected output.</summary>
    bool SetSoundCardMode(string mode) => false;
    /// <summary>Software preferences. Open speakers and unknown routes retain echo protection.</summary>
    bool SetAudio3A(bool aec, bool ans, bool agc) => false;
    /// <summary>Music and studio uplink preference. Set before joining, default true.</summary>
    bool SetMusicStereoEnabled(bool enabled) => false;

    void SetMuteLocalAudioStream(bool mute);
    int SetMuteLocalMicIgnoreMusic(bool mute);
    void SetMuteAllRemoteAudioStreams(bool mute);
    /// <summary>Locally silence one remote identity. Decoding and metering continue.</summary>
    bool SetMuteRemoteAudioStream(string uid, bool mute) => false;
    /// <summary>Linear gain 0..100. Retained across subscription changes until leaving.</summary>
    bool SetRemoteUserVolume(string uid, int volume) => false;

    // Windows 专属声卡与单进程无回声伴奏内录能力
    IReadOnlyList<CatAudioDeviceInfo> EnumerateInputDevices();
    IReadOnlyList<CatAudioDeviceInfo> EnumerateOutputDevices();
    void SetInputDevice(string deviceId, WindowsAudioDriverType driverType);
    void SetOutputDevice(string deviceId);

    /// <summary>
    /// 预留接口，当前房间不支持进程伴奏。规划使用 Win10(2004+)/Win11 ActivateAudioInterfaceAsync 仅捕获指定播放器进程(如网易云/QQ音乐)音频混入推流，
    /// </summary>
    bool StartProcessLoopback(uint targetProcessId, int publishVolume = 80);
    void StopProcessLoopback();

    bool SetVoiceEffect(CatVoiceEffect effect) => false;
    bool SetReverb(CatReverb reverb) => false;
    bool EnableInEarMonitoring(bool enabled) => false;
    bool SetInEarMonitoringVolume(int volume) => false;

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
