using LiveKit.Rtc;

namespace Keke.CatRTC.Net.Audio;

/// <summary>
/// One WebRTC echo canceller per microphone run. Render only copies the actual
/// playout into a bounded queue. The capture thread owns all native DSP calls.
/// </summary>
internal sealed class RoomEchoCanceller : IDisposable
{
    internal const int FrameLength = 480; // mono PCM16 at 48 kHz, 10 ms
    private const int QueueLength = 12;
    private readonly short[] _queue = new short[QueueLength * FrameLength];
    private readonly AudioFrame _render = AudioFrame.Create(48000, 1, FrameLength);
    private readonly AudioFrame _capture = AudioFrame.Create(48000, 1, FrameLength);
    private readonly AudioProcessingModule _module = new(echoCancellation: true);
    private int _head, _count;
    // Report active only after successful processing with a recent render reference.
    private volatile int _framesWithoutReference = QueueLength;
    public bool Active => _framesWithoutReference < QueueLength;

    internal static bool ShouldEnable(CatAudioProfile profile, string? route) =>
        profile != CatAudioProfile.StudioDirect && route is not ("headphones" or "earpiece");

    // The mixer can be read in arbitrary sample counts. Overflow drops only
    // complete 10 ms blocks so the next native call is always frame aligned.
    public void Render(ReadOnlySpan<short> samples)
    {
        lock (_queue)
        {
            while (!samples.IsEmpty)
            {
                if (_count == _queue.Length)
                {
                    _head = (_head + FrameLength) % _queue.Length;
                    _count -= FrameLength;
                }
                int tail = (_head + _count) % _queue.Length;
                int n = Math.Min(samples.Length, Math.Min(_queue.Length - _count, _queue.Length - tail));
                samples[..n].CopyTo(_queue.AsSpan(tail));
                _count += n;
                samples = samples[n..];
            }
        }
    }

    private bool TryRead()
    {
        lock (_queue)
        {
            if (_count < FrameLength) return false;
            _queue.AsSpan(_head, FrameLength).CopyTo(_render.DataMutable);
            _head = (_head + FrameLength) % _queue.Length;
            _count -= FrameLength;
            return true;
        }
    }

    public void ProcessCapture(Span<short> samples)
    {
        if (samples.Length != FrameLength) throw new ArgumentException("Expected 10 ms of PCM.", nameof(samples));
        bool processedReference = false;
        for (int i = 0; i < QueueLength && TryRead(); i++)
        {
            _module.ProcessReverseStream(_render);
            processedReference = true;
        }
        samples.CopyTo(_capture.DataMutable);
        _module.ProcessStream(_capture);
        _capture.Data.CopyTo(samples);
        _framesWithoutReference = processedReference ? 0 : Math.Min(QueueLength, _framesWithoutReference + 1);
    }

    public void Dispose()
    {
        _module.Dispose();
        _framesWithoutReference = QueueLength;
    }
}
