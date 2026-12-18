namespace Keke.CatRTC.Net;

/// <summary>
/// One measurement interval. Null means no observation. Levels are 0–100.
/// Decoded and rendered PCM counters are local diagnostics, not microphone levels.
/// </summary>
public sealed record CatMediaSample(
    CatRole Role,
    bool Muted,
    int? AudioLevel = null,
    double? TxKbps = null,
    double? RxKbps = null,
    double? TxLossPct = null,
    double? RxLossPct = null,
    int? RttMs = null,
    int? JitterMs = null,
    string? AudioMode = null,
    string? Input = null,
    string? Route = null,
    int? SampleRateHz = null,
    string? Network = null,
    long DecodedFrames = 0,
    int? DecodedLevel = null,
    bool? AecEnabled = null,
    bool BgmPlaying = false,
    int? RenderedLevel = null,
    long RenderedFrames = 0)
{
    public int? CaptureLevel { get; init; }
    public IReadOnlyList<CatRemoteAudioSample> RemoteAudio { get; init; } = Array.Empty<CatRemoteAudioSample>();
}

/// <summary>Decoded PCM per UID plus its local render contribution after gain, before final mix saturation.</summary>
public sealed record CatRemoteAudioSample(string Uid, long DecodedFrames, int? AudioLevel, bool Muted,
    int Volume, long RenderedFrames, int? RenderedLevel);
