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
    long RenderedFrames = 0);
