using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Keke.CatRTC.Net.Audio;

/// <summary>Room media uses independent WASAPI clients. Listening never opens the microphone.</summary>
internal sealed class CatRoomAudio(Action<Exception> onError) : IRoomAudio
{
    private const int FrameLength = RoomEchoCanceller.FrameLength;
    private readonly object _lifecycle = new();
    private readonly RoomPlayout _playout = new();
    private volatile WasapiCapture? _capture;
    private volatile WasapiOut? _output;
    private bool _disposed;
    private string? _input, _route;
    private int? _inputRate, _outputRate;
    private int _micLevel = -1;

    public bool Capturing => _capture?.CaptureState == CaptureState.Capturing;
    public bool AecEnabled => Capturing && Playing && _playout.Echo is { Active: true };
    public bool Playing => _output?.PlaybackState == PlaybackState.Playing;
    public string? Input => Capturing ? _input : null;
    public string? Route => Playing ? _route : null;
    public string? Mode => Playing || Capturing ? "WASAPI_SHARED_MULTIMEDIA" : null;
    // Windows' selected shared endpoint mix format may differ from the 48 kHz RTC stream.
    public int? SampleRateHz => Capturing ? _inputRate : Playing ? _outputRate : null;

    private static MMDevice Endpoint(DataFlow direction, string? id)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = string.IsNullOrWhiteSpace(id)
            ? enumerator.GetDefaultAudioEndpoint(direction, Role.Multimedia)
            : enumerator.GetDevice(id);
        if (device is null) throw new InvalidOperationException($"Missing {direction} endpoint.");
        try
        {
            if (device.State != DeviceState.Active || device.DataFlow != direction)
                throw new InvalidOperationException($"Inactive or incompatible {direction} endpoint.");
            return device;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    // PKEY_AudioEndpoint_FormFactor in mmdeviceapi.h. Do not send device names or IDs.
    private static string? FormFactor(MMDevice device)
    {
        try
        {
            var value = device.Properties[PropertyKeys.PKEY_AudioEndpoint_FormFactor]?.Value;
            if (value is null) return null;
            return Convert.ToUInt32(value) switch
            {
                1 => "speaker",
                2 => "line",
                3 => "headphones",
                4 => "microphone",
                5 => device.DataFlow == DataFlow.Capture ? "headset_mic" : "headphones",
                6 => device.DataFlow == DataFlow.Capture ? "handset_mic" : "earpiece",
                8 => "spdif",
                9 => "display",
                _ => null
            };
        }
        catch (COMException) { return null; }
    }

    public void StartPlayback(string? deviceId = null)
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopPlayback();
            using var device = Endpoint(DataFlow.Render, deviceId);
            using var info = device.AudioClient;
            _outputRate = info.MixFormat.SampleRate;
            _route = FormFactor(device);
            try
            {
                var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 20);
                _output = output;
                output.PlaybackStopped += DeviceStopped;
                output.Init(_playout);
                output.Play();
            }
            catch
            {
                StopPlayback();
                throw;
            }
        }
    }

    /// <summary>Each mono PCM16 buffer is valid only for the duration of sendFrame.
    /// Enqueue a copy without waiting for network or performing lifecycle calls on the audio thread.</summary>
    public void StartCapture(Action<short[]> sendFrame, CatAudioProfile profile, string? deviceId = null)
    {
        ArgumentNullException.ThrowIfNull(sendFrame);
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopCapture();
            using var device = Endpoint(DataFlow.Capture, deviceId);
            using var info = device.AudioClient;
            _inputRate = info.MixFormat.SampleRate;
            _input = FormFactor(device);
            var frame = new short[FrameLength];
            int filled = 0;
            try
            {
                var capture = new WasapiCapture(device, true, 20);
                _capture = capture;
                capture.WaveFormat = new WaveFormat(48000, 16, 1);
                var echo = RoomEchoCanceller.ShouldEnable(profile, _route) ? new RoomEchoCanceller() : null;
                _playout.Echo = echo;
                capture.RecordingStopped += DeviceStopped;
                capture.DataAvailable += (_, data) =>
                {
                    var samples = MemoryMarshal.Cast<byte, short>(data.Buffer.AsSpan(0, data.BytesRecorded));
                    while (!samples.IsEmpty && ReferenceEquals(capture, _capture))
                    {
                        int n = Math.Min(FrameLength - filled, samples.Length);
                        samples[..n].CopyTo(frame.AsSpan(filled));
                        samples = samples[n..];
                        filled += n;
                        if (filled != FrameLength) continue;
                        filled = 0;
                        echo?.ProcessCapture(frame);
                        int level = Level(frame);
                        int old = Volatile.Read(ref _micLevel);
                        while (level > old && Interlocked.CompareExchange(ref _micLevel, level, old) != old)
                            old = Volatile.Read(ref _micLevel);
                        if (ReferenceEquals(capture, _capture)) sendFrame(frame);
                    }
                };
                capture.StartRecording();
            }
            catch
            {
                StopCapture();
                throw;
            }
        }
    }

    private void DeviceStopped(object? sender, StoppedEventArgs args)
    {
        // NAudio can notify on its own worker. Teardown joins that worker.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_lifecycle)
            {
                if (sender is WasapiCapture && ReferenceEquals(sender, _capture)) StopCapture();
                else if (sender is WasapiOut && ReferenceEquals(sender, _output)) StopPlayback();
                else return; // late notification from a device we stopped or replaced
            }
            onError(args.Exception ?? new InvalidOperationException("The WASAPI endpoint stopped."));
        });
    }

    public void StopCapture()
    {
        lock (_lifecycle)
        {
            var capture = _capture;
            _capture = null;
            if (capture is null) return;
            var echo = _playout.Echo;
            _playout.Echo = null;
            capture.RecordingStopped -= DeviceStopped;
            // Dispose joins NAudio's capture thread before releasing its DSP state.
            try { capture.Dispose(); }
            finally
            {
                echo?.Dispose();
                Interlocked.Exchange(ref _micLevel, -1);
            }
        }
    }

    public void StopPlayback()
    {
        lock (_lifecycle)
        {
            var output = _output;
            _output = null;
            if (output is null) return;
            output.PlaybackStopped -= DeviceStopped;
            output.Dispose();
            _playout.Reset();
        }
    }

    public void PushRemote(string trackId, ReadOnlySpan<short> samples)
    {
        if (Playing) _playout.Push(trackId, samples);
    }

    public void RemoveRemote(string trackId) => _playout.Remove(trackId);
    public void MuteRemote(bool muted) => _playout.Mute(muted);

    /// <summary>True if WASAPI requested output in the last completed TakeMeters interval.</summary>
    public bool HadRenderCallback { get; private set; }

    /// <summary>Peaks of block RMS levels (0..100) since the last read. Null means no samples.
    /// Count mixed frames consumed by WASAPI, excluding underrun padding and local mute.</summary>
    public (int? AudioLevel, int? RenderedLevel, long RenderedFrames) TakeMeters()
    {
        int mic = Interlocked.Exchange(ref _micLevel, -1);
        var stats = _playout.TakeMeters();
        HadRenderCallback = stats.Callback;
        return (mic >= 0 ? mic : null, stats.Level, stats.Frames);
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            _disposed = true;
            try { StopCapture(); }
            finally { StopPlayback(); }
        }
    }

    internal static int Level(ReadOnlySpan<short> samples)
    {
        long energy = 0;
        foreach (int sample in samples) energy += sample * sample;
        if (energy == 0) return 0;
        double db = 10 * Math.Log10(energy / (samples.Length * 32768.0 * 32768.0));
        return Math.Clamp((int)Math.Round((db + 60) * 100 / 60), 0, 100);
    }

    internal sealed class RoomPlayout : IWaveProvider
    {
        private readonly Dictionary<string, TrackQueue> _tracks = new(StringComparer.Ordinal);
        internal volatile RoomEchoCanceller? Echo;
        private bool _muted, _callback;
        private int? _peak;
        private long _frames;
        public WaveFormat WaveFormat { get; } = new(48000, 16, 1);

        public void Push(string id, ReadOnlySpan<short> samples)
        {
            if (samples.IsEmpty) return;
            lock (_tracks)
            {
                if (_muted) return;
                if (!_tracks.TryGetValue(id, out var queue)) _tracks.Add(id, queue = new TrackQueue());
                queue.Push(samples);
            }
        }

        public void Remove(string id) { lock (_tracks) _tracks.Remove(id); }

        public void Mute(bool muted)
        {
            lock (_tracks)
            {
                _muted = muted;
                if (muted) _tracks.Clear();
            }
        }

        public void Reset()
        {
            lock (_tracks)
            {
                _tracks.Clear();
                TakeMeters();
            }
        }

        public (bool Callback, int? Level, long Frames) TakeMeters()
        {
            lock (_tracks)
            {
                var result = (_callback, _peak, _frames);
                _callback = false;
                _peak = null;
                _frames = 0;
                return result;
            }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            var output = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(offset, count));
            var rendered = output;
            var echo = Echo;
            Span<int> mix = stackalloc int[FrameLength];
            lock (_tracks)
            {
                _callback = true;
                while (!output.IsEmpty)
                {
                    var block = mix[..Math.Min(mix.Length, output.Length)];
                    block.Clear();
                    int valid = 0;
                    foreach (var queue in _tracks.Values) valid = Math.Max(valid, queue.AddTo(block));
                    for (int i = 0; i < block.Length; ++i)
                        output[i] = (short)Math.Clamp(block[i], short.MinValue, short.MaxValue);
                    if (valid > 0)
                    {
                        _frames += valid;
                        _peak = Math.Max(_peak ?? 0, Level(output[..valid]));
                    }
                    output = output[block.Length..];
                }
            }
            // Reference the post-mix, post-mute, saturated signal including zero padding.
            echo?.Render(rendered);
            return count;
        }

        // Each SFU subscription has its own latency bound. Drop oldest audio on overflow.
        private sealed class TrackQueue
        {
            private readonly short[] _ring = new short[12 * FrameLength];
            private int _head, _size;

            public void Push(ReadOnlySpan<short> samples)
            {
                if (samples.Length > _ring.Length) samples = samples[^_ring.Length..];
                int tail = (_head + _size) % _ring.Length;
                int first = Math.Min(samples.Length, _ring.Length - tail);
                samples[..first].CopyTo(_ring.AsSpan(tail));
                samples[first..].CopyTo(_ring);
                int overflow = Math.Max(_size + samples.Length - _ring.Length, 0);
                _head = (_head + overflow) % _ring.Length;
                _size += samples.Length - overflow;
            }

            public int AddTo(Span<int> mixed)
            {
                int n = Math.Min(_size, mixed.Length);
                for (int i = 0; i < n; ++i)
                {
                    mixed[i] += _ring[_head];
                    if (++_head == _ring.Length) _head = 0;
                }
                _size -= n;
                return n;
            }
        }
    }
}
