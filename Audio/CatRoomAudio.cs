using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Keke.CatRTC.Net.Audio;

/// <summary>Room media uses independent WASAPI clients. Listening never opens the microphone.</summary>
internal sealed partial class CatRoomAudio(Action<Exception> onError) : IRoomAudio
{
    private const int FrameLength = RoomEchoCanceller.FrameLength;
    private readonly object _lifecycle = new();
    private readonly RoomPlayout _playout = new();
    private volatile WasapiCapture? _capture;
    private volatile WasapiOut? _output;
    private bool _disposed;
    private string? _input, _route;
    private int? _inputRate, _outputRate, _outputChannels;
    private int _micLevel = -1, _rawLevel = -1;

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
            var format = info.MixFormat;
            _outputRate = format.SampleRate;
            _outputChannels = format.Channels is 1 or 2 ? format.Channels : null;
            HadRenderCallback = false;
            _route = FormFactor(device);
            _activeOutputId = device.ID;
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
            _activeInputId = device.ID;
            _usbCapture = IsUsb(device);
            _profile = profile;
            var frame = new short[FrameLength];
            int filled = 0;
            try
            {
                var capture = new WasapiCapture(device, true, 20);
                _capture = capture;
                capture.WaveFormat = new WaveFormat(48000, 16, 1);
                InstallProcessing(_preferences);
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
                        Peak(ref _rawLevel, Level(frame));
                        lock (_processing)
                        {
                            if (!ReferenceEquals(capture, _capture)) return;
                            _playout.Echo?.ProcessCapture(frame);
                            _measured = true;
                            Peak(ref _micLevel, Level(frame));
                            sendFrame(frame);
                        }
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
            RoomEchoCanceller? echo;
            lock (_processing)
            {
                echo = _playout.Echo;
                _playout.Echo = null;
                _policy = null;
                _measured = false;
                _playout.SetDirect(false);
            }
            capture.RecordingStopped -= DeviceStopped;
            // Dispose joins NAudio's capture thread before releasing its DSP state.
            try { capture.Dispose(); }
            finally
            {
                echo?.Dispose();
                Interlocked.Exchange(ref _micLevel, -1);
                Interlocked.Exchange(ref _rawLevel, -1);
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

    public RoomPlayout Output => _playout;

    private static void Peak(ref int value, int current)
    {
        int old = Volatile.Read(ref value);
        while (current > old && Interlocked.CompareExchange(ref value, current, old) != old)
            old = Volatile.Read(ref value);
    }

    public int? TakeCaptureLevel()
    {
        int level = Interlocked.Exchange(ref _rawLevel, -1);
        return level < 0 ? null : level;
    }

    /// <summary>True if WASAPI requested output in the last completed TakeMeters interval.</summary>
    public bool HadRenderCallback { get; private set; }
    // Report the actual shared endpoint, not the WaveProvider buffer fed into the Windows mixer.
    public int? PlayoutChannels => Playing && HadRenderCallback ? _outputChannels : null;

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
        private readonly Dictionary<string, Listener> _users = new(StringComparer.Ordinal);

        private sealed class Listener
        {
            internal bool Muted;
            internal int Volume = 100;
        }

        private Listener For(string uid)
        {
            if (!_users.TryGetValue(uid, out var user)) _users.Add(uid, user = new());
            return user;
        }

        // Keep controls tied to a room identity, never an ephemeral publication SID.
        internal bool Set(string uid, bool? mute = null, int? volume = null)
        {
            if (string.IsNullOrWhiteSpace(uid) || volume is < 0 or > 100) return false;
            lock (_tracks)
            {
                var user = For(uid);
                user.Muted = mute ?? user.Muted;
                user.Volume = volume ?? user.Volume;
                if (user.Muted || user.Volume == 0)
                    foreach (var queue in _tracks.Values)
                        if (queue.User == user) queue.Flush();
                return true;
            }
        }

        internal CatRemoteAudioSample TakeUser(string uid, long frames, int? level)
        {
            lock (_tracks)
            {
                // A UID can have several publications. Keep pending render meters on
                // the queues so removing one SID also removes only that SID's peak.
                if (!_users.TryGetValue(uid, out var user))
                    return new CatRemoteAudioSample(uid, frames, level, _muted, 100, 0, null);
                long rendered = 0;
                int? peak = null;
                foreach (var queue in _tracks.Values)
                {
                    if (queue.User != user) continue;
                    rendered += queue.Frames;
                    if (queue.Level is int value) peak = Math.Max(peak ?? 0, value);
                    queue.Frames = 0;
                    queue.Level = null;
                }
                return new CatRemoteAudioSample(uid, frames, level,
                    _muted || user.Muted, user.Volume, rendered, peak);
            }
        }
        internal volatile RoomEchoCanceller? Echo;
        private bool _muted, _callback;
        private long _callbacks;
        internal long Callbacks => Interlocked.Read(ref _callbacks);
        private int? _peak;
        private long _frames;
        public WaveFormat WaveFormat { get; private set; } = new(48000, 16, 1);
        private RoomMusic? _music;
        internal void SetDirect(bool direct) => _music?.SetDirect(direct);
        private Func<bool>? _headphones, _sending;

        // Called before WASAPI opens. Hardware can resample the negotiated PCM format.
        internal void Configure(int channels, RoomMusic music, Func<bool> headphones, Func<bool> sending)
        {
            WaveFormat = new WaveFormat(48000, 16, channels);
            _music = music;
            _headphones = headphones;
            _sending = sending;
        }

        public void Push(string id, ReadOnlySpan<short> samples, string? uid = null)
        {
            if (samples.IsEmpty) return;
            lock (_tracks)
            {
                if (_muted) return;
                var user = For(uid ?? id);
                if (user.Muted || user.Volume == 0) return;
                if (!_tracks.TryGetValue(id, out var queue) || queue.User != user)
                    _tracks[id] = queue = new TrackQueue(user, uid ?? id, WaveFormat.Channels);
                queue.Push(samples);
            }
        }

        public void Remove(string id)
        {
            lock (_tracks)
            {
                if (!_tracks.Remove(id, out var removed)) return;
                var user = removed.User;
                if (_tracks.Values.Any(q => q.User == user)) return;
                if (!user.Muted && user.Volume == 100) _users.Remove(removed.Uid);
            }
        }

        public void Mute(bool muted)
        {
            lock (_tracks)
            {
                _muted = muted;
                if (muted) _tracks.Clear();
            }
        }

        public void Reset(bool leave = false)
        {
            lock (_tracks)
            {
                _tracks.Clear();
                if (leave)
                {
                    _users.Clear();
                    _muted = false;
                }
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
            int channels = WaveFormat.Channels;
            if (count % WaveFormat.BlockAlign != 0) throw new ArgumentException("Partial PCM frame.", nameof(count));
            var echo = Echo;
            Span<int> mix = stackalloc int[FrameLength * channels];
            Span<short> reference = stackalloc short[FrameLength];
            lock (_tracks)
            {
                _callback = true;
                while (!output.IsEmpty)
                {
                    var block = mix[..Math.Min(mix.Length, output.Length)];
                    block.Clear();
                    int valid = 0;
                    foreach (var queue in _tracks.Values) valid = Math.Max(valid, queue.AddTo(block));
                    int local = _music?.Render(block, channels, _headphones!(), _sending!()) ?? 0;
                    valid = Math.Max(valid, local);
                    for (int i = 0; i < block.Length; ++i)
                        output[i] = i < local
                            ? (short)(32768 * CatDualBusMixer.SoftClipSample(block[i] / 32768f))
                            : (short)Math.Clamp(block[i], short.MinValue, short.MaxValue);
                    if (valid > 0)
                    {
                        _frames += valid / channels;
                        _peak = Math.Max(_peak ?? 0, Level(output[..valid]));
                    }
                    // Feed AEC the final speaker signal, including local music and underrun padding.
                    if (echo != null)
                    {
                        if (channels == echo.RenderChannels) echo.Render(output[..block.Length]);
                        else
                        {
                            for (int i = 0; i < block.Length / 2; ++i)
                                reference[i] = (short)((output[2 * i] + output[2 * i + 1]) / 2);
                            echo.Render(reference[..(block.Length / 2)]);
                        }
                    }
                    output = output[block.Length..];
                }
            }
            if (count > 0) Interlocked.Increment(ref _callbacks);
            return count;
        }

        // Each SFU subscription has its own latency bound. Drop oldest audio on overflow.
        private sealed class TrackQueue(Listener user, string uid, int channels)
        {
            internal readonly Listener User = user;
            internal readonly string Uid = uid;
            internal long Frames;
            internal int? Level;
            internal void Flush()
            {
                _size = 0;
                Frames = 0;
                Level = null;
            }
            private readonly short[] _ring = new short[12 * FrameLength * channels];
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
                if (n == 0) return 0;
                Span<short> part = stackalloc short[n];
                for (int i = 0; i < n; ++i)
                {
                    part[i] = (short)(_ring[_head] * User.Volume / 100);
                    mixed[i] += part[i];
                    if (++_head == _ring.Length) _head = 0;
                }
                _size -= n;
                Frames += n / channels;
                Level = Math.Max(Level ?? 0, CatRoomAudio.Level(part));
                return n;
            }
        }
    }
}
