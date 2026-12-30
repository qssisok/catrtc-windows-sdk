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
    private readonly bool _echo, _ans, _agc, _speaker;
    private readonly CatCaptureGuard _guard = new();
    private int _music, _feedback;
    private float _gain = 1;
    public bool GainActive { get; private set; }
    internal bool TakeMusic() => Interlocked.Exchange(ref _music, 0) != 0;
    internal bool TakeFeedback() => Interlocked.Exchange(ref _feedback, 0) != 0;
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

    internal RoomEchoCanceller(bool echo = true, int renderChannels = 1, bool ans = true, bool agc = false, bool speaker = false)
    {
        if (renderChannels is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(renderChannels));
        (_echo, _ans, _agc, _speaker) = (echo, ans, agc, speaker);
        _residual = echo ? new RoomResidualEcho() : null;
        // The double-talk reconstruction filter is calibrated to the AEC + NS delay.
        _speech = echo && ans ? new RoomSpeechGuard() : null;
        RenderChannels = renderChannels;
        _renderSize = FrameLength * renderChannels;
        _queue = new short[QueueLength * _renderSize];
        _render = AudioFrame.Create(48000, renderChannels, FrameLength);
        // One APM handles AEC and WebRTC's adaptive spectral noise estimator together.
        // No AGC or high pass in the music path. Accompaniment is mixed after this stage.
        _module = new AudioProcessingModule(echoCancellation: echo, noiseSuppression: ans);
        _neural = ans ? RoomNeuralSuppressor.TryCreate() : null;
    }

    internal static RoomEchoCanceller? Create(CatAudioProfile profile, string? route, int channels) =>
        new CapturePreferences().Resolve(profile, null, route, false).Create(channels);
    private int _head, _count;
    // Report active only after successful processing with a recent render reference.
    private volatile int _framesWithoutReference = QueueLength;
    public bool Active => _framesWithoutReference < QueueLength;

    internal static bool ShouldEnable(CatAudioProfile profile, string? route) =>
        new CapturePreferences().Resolve(profile, null, route, false).Aec;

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

    // Shared by the two mono guards only. Never alter the native AEC or the actual playback.
    internal static void FoldReference(ReadOnlySpan<short> play, int channels, Span<float> mono)
    {
        if (channels == 1)
        {
            for (int i = 0; i < FrameLength; ++i) mono[i] = play[i];
            return;
        }
        long power = 0, sumPower = 0;
        for (int i = 0; i < FrameLength; ++i)
        {
            long left = play[2 * i], right = play[2 * i + 1], sum = left + right;
            power += left * left + right * right;
            sumPower += sum * sum;
            mono[i] = sum * .5f;
        }
        // The mid signal retained less than 1/8 of the mean per-channel power.
        // Use a fixed side: alternating between similarly loud sides flips phase.
        if (4 * sumPower < power)
            for (int i = 0; i < FrameLength; ++i) mono[i] = play[2 * i];
    }

    public void ProcessCapture(Span<short> samples)
    {
        if (samples.Length != FrameLength) throw new ArgumentException("Expected 10 ms of PCM.", nameof(samples));
        Span<float> reference = stackalloc float[FrameLength];
        bool processedReference = false;
        for (int i = 0; _echo && i < QueueLength && TryRead(); i++)
        {
            FoldReference(_render.Data, RenderChannels, reference);
            _residual?.Reference(reference);
            _speech?.Reference(reference);
            _module.ProcessReverseStream(_render);
            processedReference = true;
        }
        _guard.Process(samples, _speaker);
        if (_guard.MusicDetected) Interlocked.Exchange(ref _music, 1);
        if (_guard.FeedbackSuppressed) Interlocked.Exchange(ref _feedback, 1);
        _speech?.Capture(samples, processedReference);
        if (_echo || _ans)
        {
            samples.CopyTo(_capture.DataMutable);
            _module.ProcessStream(_capture);
            _capture.Data.CopyTo(samples);
        }
        _residual?.Process(samples, processedReference);
        _speech?.Protect(samples);
        if (_neural?.Process(samples, _guard.MusicDetected) == true) Interlocked.Exchange(ref _processed, 2);
        else Interlocked.CompareExchange(ref _processed, 1, 0);
        SuppressionActive = _ans;
        GainActive = _agc && !_guard.MusicDetected && !_guard.FeedbackSuppressed;
        if (GainActive) AdjustVoiceGain(samples);
        else _gain = 1;
        _framesWithoutReference = processedReference ? 0 : Math.Min(QueueLength, _framesWithoutReference + 1);
    }

    // Apply bounded, smoothed AGC only to voice. Never amplify the noise floor.
    private void AdjustVoiceGain(Span<short> pcm)
    {
        double energy = 0;
        int peak = 1;
        foreach (short sample in pcm)
        {
            energy += (double)sample * sample;
            peak = Math.Max(peak, Math.Abs((int)sample));
        }
        float rms = (float)Math.Sqrt(energy / FrameLength);
        float target = rms < 180 ? 1 : Math.Clamp(3500f / rms, .5f, 2f);
        float ceiling = 31000f / peak;
        float next = Math.Min(ceiling, _gain + (target - _gain) * (target < _gain ? .30f : .025f));
        for (int i = 0; i < FrameLength; ++i)
        {
            float gain = Math.Min(ceiling, _gain + (next - _gain) * (i + 1) / FrameLength);
            pcm[i] = (short)MathF.Round(pcm[i] * gain);
        }
        _gain = next;
    }

    public void Dispose()
    {
        _neural?.Dispose();
        _module.Dispose();
        SuppressionActive = false;
        _framesWithoutReference = QueueLength;
    }
}
