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
    private readonly int _renderSize;
    private readonly short[] _queue;
    private readonly bool _echo;
    private long _lastRender;
    public int RenderChannels { get; }
    public bool SuppressionActive { get; private set; }
    private readonly AudioFrame _render;
    private readonly AudioFrame _capture = AudioFrame.Create(48000, 1, FrameLength);
    private readonly AudioProcessingModule _module;
    private readonly RoomNeuralSuppressor? _neural;
    private readonly RoomResidualEcho? _residual;
    private readonly RoomSpeechGuard? _speech;
    private int _processed;
    internal bool? TakeNeuralStatus() => Interlocked.Exchange(ref _processed, 0) switch
    {
        1 => false, 2 => true, _ => null
    };

    internal RoomEchoCanceller(bool echo = true, int renderChannels = 1)
    {
        if (renderChannels is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(renderChannels));
        _echo = echo;
        _residual = echo ? new RoomResidualEcho() : null;
        _speech = echo ? new RoomSpeechGuard() : null;
        RenderChannels = renderChannels;
        _renderSize = FrameLength * renderChannels;
        _queue = new short[QueueLength * _renderSize];
        _render = AudioFrame.Create(48000, renderChannels, FrameLength);
        // One APM handles AEC and WebRTC's adaptive spectral noise estimator together.
        // No AGC or high pass in the music path. Accompaniment is mixed after this stage.
        _module = new AudioProcessingModule(echoCancellation: echo, noiseSuppression: true);
        _neural = RoomNeuralSuppressor.TryCreate();
    }

    internal static RoomEchoCanceller? Create(CatAudioProfile profile, string? route, int channels) =>
        profile == CatAudioProfile.StudioDirect ? null : new(ShouldEnable(profile, route), channels);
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
        if (!_echo || samples.IsEmpty) return;
        lock (_queue)
        {
            long now = Environment.TickCount64;
            if (now - _lastRender >= QueueLength * 10) _head = _count = 0;
            _lastRender = now;
            while (!samples.IsEmpty)
            {
                if (_count == _queue.Length)
                {
                    _head = (_head + _renderSize) % _queue.Length;
                    _count -= _renderSize;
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
            if (_count < _renderSize) return false;
            if (Environment.TickCount64 - _lastRender >= QueueLength * 10)
            {
                _head = _count = 0;
                return false;
            }
            _queue.AsSpan(_head, _renderSize).CopyTo(_render.DataMutable);
            _head = (_head + _renderSize) % _queue.Length;
            _count -= _renderSize;
            return true;
        }
    }

    public void ProcessCapture(Span<short> samples)
    {
        if (samples.Length != FrameLength) throw new ArgumentException("Expected 10 ms of PCM.", nameof(samples));
        bool processedReference = false;
        for (int i = 0; _echo && i < QueueLength && TryRead(); i++)
        {
            _residual?.Reference(_render.Data, RenderChannels);
            _speech?.Reference(_render.Data, RenderChannels);
            _module.ProcessReverseStream(_render);
            processedReference = true;
        }
        _speech?.Capture(samples, processedReference);
        samples.CopyTo(_capture.DataMutable);
        _module.ProcessStream(_capture);
        _capture.Data.CopyTo(samples);
        _residual?.Process(samples, processedReference);
        _speech?.Protect(samples);
        if (_neural?.Process(samples) == true) Interlocked.Exchange(ref _processed, 2);
        else Interlocked.CompareExchange(ref _processed, 1, 0);
        SuppressionActive = true;
        _framesWithoutReference = processedReference ? 0 : Math.Min(QueueLength, _framesWithoutReference + 1);
    }

    public void Dispose()
    {
        _neural?.Dispose();
        _module.Dispose();
        SuppressionActive = false;
        _framesWithoutReference = QueueLength;
    }
}
