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
    public string? CallId { get; init; }
    /// <summary>Local LiveKit participant at sample time. May change within the same call.</summary>
    public string? ParticipantSid { get; init; }
    public long? SampleSeq { get; init; }
    public long? JoinMs { get; init; }
    public long? FirstAudioMs { get; init; }
    public int? ReconnectCount { get; init; }
    public long? EmittedSamples { get; init; }

    public int? TxTargetKbps { get; init; }
    public string? NetworkState { get; init; }
    public string? SoundCardMode { get; init; }
    public bool? ExternalInput { get; init; }
    public bool? SoundCardDirect { get; init; }
    public bool? AgcEnabled { get; init; }
    public bool? MusicDetected { get; init; }
    public bool? FeedbackSuppressed { get; init; }
    public bool? NsEnabled { get; init; }
    /// <summary>Actual and target NetEq delays, weighted by emitted samples over this interval.</summary>
    public int? JitterBufferMs { get; init; }
    public int? JitterTargetMs { get; init; }
    /// <summary>Retransmitted RTP payload only. The sender bitrate already includes these bytes.</summary>
    public double? TxRetransmitKbps { get; init; }
    /// <summary>Receiver NACK messages sent, not recovered packets.</summary>
    public long? RxNackCount { get; init; }
    public bool? NeuralNsEnabled { get; init; }
    public long? ConcealedSamples { get; init; }
    /// <summary>Fresh sender-side RTCP feedback. ICE and receiver measurements never drive the encoder.</summary>
    public int? UplinkRttMs { get; init; }
    internal int? UplinkIceRttMs { get; init; }
    public string? BgmState { get; init; }
    public int? BgmPositionMs { get; init; }
    public int? BgmLocalVolume { get; init; }
    public int? BgmPublishVolume { get; init; }
    public bool? BgmPublishing { get; init; }
    public bool? EarMonitoring { get; init; }
    public string? VoiceEffect { get; init; }
    public string? Reverb { get; init; }
    public int? RequestedChannels { get; init; }
    public int? TxChannels { get; init; }
    public int? PlayoutChannels { get; init; }
    public string? ChannelFallback { get; init; }
    public int? CaptureLevel { get; init; }
    public IReadOnlyList<CatRemoteAudioSample> RemoteAudio { get; init; } = Array.Empty<CatRemoteAudioSample>();
}

/// <summary>Decoded PCM per UID plus its local render contribution after gain, before final mix saturation.</summary>
public sealed record CatRemoteAudioSample(string Uid, long DecodedFrames, int? AudioLevel, bool Muted,
    int Volume, long RenderedFrames, int? RenderedLevel)
{
    /// <summary>Channel count on decoded PCM callbacks. Does not imply distinct left and right content.</summary>
    public int? RxChannels { get; init; }
}
