namespace Keke.CatRTC.Net.Audio;

/// <summary>Device boundary. A room owns and disposes exactly one audio session.</summary>
internal interface IRoomAudio : IDisposable
{
    bool Capturing { get; }
    bool AecEnabled { get; }
    bool Playing { get; }
    string? Input { get; }
    string? Route { get; }
    string? Mode { get; }
    int? SampleRateHz { get; }
    void StartPlayback(string? deviceId = null);
    void StartCapture(Action<short[]> sendFrame, CatAudioProfile profile, string? deviceId = null);
    void StopCapture();
    CatRoomAudio.RoomPlayout Output { get; }
    int? TakeCaptureLevel() => null;
    (int? AudioLevel, int? RenderedLevel, long RenderedFrames) TakeMeters();
}
