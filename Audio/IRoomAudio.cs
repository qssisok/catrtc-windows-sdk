namespace Keke.CatRTC.Net.Audio;

/// <summary>Device boundary. A room owns and disposes exactly one audio session.</summary>
internal interface IRoomAudio : IDisposable
{
    bool ConfigureProcessing(CapturePreferences preferences) => true;
    bool EndpointChanged(string? inputId, string? outputId) => false;
    CaptureDiagnostics? TakeDiagnostics() => null;
    bool Capturing { get; }
    bool AecEnabled { get; }
    bool? NsEnabled => Capturing ? Output.Echo?.SuppressionActive : null;
    bool? TakeNeuralStatus() => Output.Echo?.TakeNeuralStatus();
    bool Playing { get; }
    string? Input { get; }
    string? Route { get; }
    string? Mode { get; }
    int? SampleRateHz { get; }
    int? PlayoutChannels => null;
    // Only injected test devices implement this synchronous meter. Never retain the frame.
    void ObserveDecoded(string uid, ReadOnlySpan<short> frame, int channels) { }
    void StartPlayback(string? deviceId = null);
    void StartCapture(Action<short[]> sendFrame, CatAudioProfile profile, string? deviceId = null);
    void StopCapture();
    CatRoomAudio.RoomPlayout Output { get; }
    int? TakeCaptureLevel() => null;
    (int? AudioLevel, int? RenderedLevel, long RenderedFrames) TakeMeters();
}
