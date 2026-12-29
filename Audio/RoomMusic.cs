using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Keke.CatRTC.Net.Audio;

/// <summary>Per-session mixer. Playback owns the music clock, capture supplies voice.
/// Both callbacks exchange only bounded, preallocated PCM. No file access on either thread.</summary>
internal sealed class RoomMusic
{
    private const int Rate = 48000;
    private readonly object _gate = new();
    private readonly RoomEffects _shortEffects = new();
    private readonly RoomVoiceEffects _effects = new();
    private readonly QueuePcm _toEncoder = new(12 * 480 * 2), _toHeadset = new(4 * 480);
    private short[]? _music;
    private int _cursor, _loops;
    private long _generation;
    private bool _direct;
    private bool _paused, _ear, _monitorRendered, _publishing;
    private int _local = 80, _publish = 80, _monitor = 50, _voiceEpoch;
    private int? _channels, _voiceLevel;
    private CatVoiceEffect _effect;
    private CatReverb _reverb;
    public int VoiceEpoch => Volatile.Read(ref _voiceEpoch);
    public bool VoiceMuted => (VoiceEpoch & 1) != 0;
    public int Position { get { lock (_gate) return _cursor / 96; } }

    // The read and write blocks are always aligned to the channel count.
    private sealed class QueuePcm(int capacity)
    {
        private readonly short[] _samples = new short[capacity];
        private int _head;
        internal int Count { get; private set; }
        internal void Clear() => Count = _head = 0;
        internal void Write(short sample)
        {
            if (Count == capacity) Read();
            _samples[(_head + Count++) % capacity] = sample;
        }
        internal short Read()
        {
            if (Count == 0) return 0;
            --Count;
            short sample = _samples[_head];
            if (++_head == capacity) _head = 0;
            return sample;
        }
    }

    // Parse before swapping clips. A malformed or unsupported file leaves the current song intact.
    public static short[] Load(string file, int maxSeconds = 600)
    {
        using var reader = new WaveFileReader(file);
        var fmt = reader.WaveFormat;
        if (fmt.Encoding != WaveFormatEncoding.Pcm || fmt.BitsPerSample != 16 || fmt.Channels is < 1 or > 2 ||
            fmt.SampleRate is < 8000 or > 96000 || fmt.BlockAlign != 2 * fmt.Channels ||
            reader.Length <= 0 || reader.Length % fmt.BlockAlign != 0 ||
            reader.Length > (long)maxSeconds * fmt.SampleRate * fmt.BlockAlign)
            throw new InvalidDataException("Expected a mono/stereo PCM16 WAV within the duration limit.");
        ISampleProvider source = reader.ToSampleProvider();
        if (fmt.SampleRate != Rate) source = new WdlResamplingSampleProvider(source, Rate);
        if (fmt.Channels == 1) source = new MonoToStereoSampleProvider(source);
        var pcm = new short[checked((int)(reader.Length / fmt.BlockAlign * Rate / fmt.SampleRate) * 2)];
        var scratch = new float[8192];
        int filled = 0;
        while (filled < pcm.Length)
        {
            int n = source.Read(scratch, 0, Math.Min(scratch.Length, pcm.Length - filled));
            if (n == 0) break;
            for (int i = 0; i < n; ++i)
                pcm[filled++] = (short)Math.Clamp(MathF.Round(scratch[i] * 32768), short.MinValue, short.MaxValue);
        }
        if (filled == 0 || filled % 2 != 0) throw new InvalidDataException("Empty or incomplete WAV.");
        if (filled < pcm.Length) Array.Resize(ref pcm, filled);
        return pcm;
    }

    internal bool PlayEffect(string key, string path, int loops, int volume)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        RoomEffects.Clip? slot;
        lock (_gate) slot = _shortEffects.Reserve(key, loops, volume);
        if (slot == null) return false;
        short[]? clip = null;
        try { clip = Load(path, 30); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            FormatException or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
        { /* Drop the failed reservation below. */ }
        lock (_gate) return _shortEffects.Finish(slot, clip);
    }

    internal void UpdateEffect(string key, int? volume)
    {
        lock (_gate) _shortEffects.Update(key, volume);
    }

    public long BeginLoad() => Interlocked.Increment(ref _generation);

    public bool Start(short[] music, int loops, long generation)
    {
        lock (_gate)
        {
            if (generation != Interlocked.Read(ref _generation)) return false;
            _music = music;
            _cursor = 0;
            _loops = loops;
            _paused = false;
            _toEncoder.Clear();
            return true;
        }
    }

    public void Pause(bool pause)
    {
        lock (_gate)
        {
            if (_music == null || _paused == pause) return;
            _paused = pause;
            _toEncoder.Clear();
        }
    }

    public void Seek(int ms)
    {
        lock (_gate)
        {
            if (_music == null) return;
            _cursor = (int)Math.Clamp(ms * 96L, 0, _music.Length - 2);
            _toEncoder.Clear();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _generation);
            _music = null;
            _cursor = 0;
            _paused = false;
            _toEncoder.Clear();
        }
    }

    public void Gain(int? local = null, int? publish = null, int? monitor = null)
    {
        lock (_gate)
        {
            if (local.HasValue) _local = Math.Clamp(local.Value, 0, 100);
            if (publish.HasValue)
            {
                _publish = Math.Clamp(publish.Value, 0, 100);
                if (_publish == 0) _toEncoder.Clear();
            }
            if (monitor.HasValue) _monitor = Math.Clamp(monitor.Value, 0, 100);
        }
    }

    public bool Monitor(bool enable, bool headphones)
    {
        lock (_gate)
        {
            _ear = enable && headphones && !VoiceMuted;
            _toHeadset.Clear();
            _monitorRendered = false;
            return enable == _ear;
        }
    }

    internal void SetDirect(bool direct)
    {
        lock (_gate)
        {
            if (_direct == direct) return;
            _direct = direct;
            Interlocked.Add(ref _voiceEpoch, 2);
            _effects.Clear();
            Monitor(false, false);
        }
    }

    public void Effects(CatVoiceEffect? voice = null, CatReverb? reverb = null)
    {
        lock (_gate)
        {
            if ((voice ?? _effect) == _effect && (reverb ?? _reverb) == _reverb) return;
            _effect = voice ?? _effect;
            _reverb = reverb ?? _reverb;
            _effects.Clear();
            _toHeadset.Clear();
        }
    }

    public void MuteVoice(bool muted)
    {
        lock (_gate)
        {
            if (VoiceMuted == muted) return;
            Interlocked.Increment(ref _voiceEpoch);
            _effects.Clear();
            _voiceLevel = null;
            if (muted) Monitor(false, false);
        }
    }

    // Full mute or device loss discards queued audio. Seat loss additionally stops local playback.
    public void Detach(bool drop)
    {
        lock (_gate)
        {
            Monitor(false, false);
            _toEncoder.Clear();
            _effects.Clear();
            _voiceLevel = _channels = null;
            _publishing = false;
            Interlocked.Increment(ref _generation);
            if (drop)
            {
                _shortEffects.StopAll();
                Stop();
                MuteVoice(false);
            }
        }
    }

    // The local gain does not affect what goes to the encoder. The monitor is mixed only here.
    public int Render(Span<int> mix, int channels, bool headphones, bool sending)
    {
        lock (_gate)
        {
            if (_ear && !headphones) Monitor(false, false);
            if (_toHeadset.Count != 0 && _monitor > 0) _monitorRendered = true;
            int valid = _shortEffects.Render(mix, channels);
            if (_music == null && _toHeadset.Count == 0) return valid;
            for (int i = 0; i < mix.Length; i += channels)
            {
                int monitor = _toHeadset.Read() * _monitor / 100;
                if (monitor != 0) valid = Math.Max(valid, i + channels);
                int l = 0, r = 0;
                if (_music is { } source && !_paused)
                {
                    l = source[_cursor++];
                    r = source[_cursor++];
                    if (sending && _publish > 0)
                    {
                        _toEncoder.Write((short)l);
                        _toEncoder.Write((short)r);
                    }
                    if (_local > 0) valid = Math.Max(valid, i + channels);
                    if (_cursor == source.Length)
                    {
                        _cursor = 0;
                        if (_loops > 0 && --_loops == 0) _music = null;
                    }
                }
                if (channels == 1) mix[i] += (l + r) * _local / 200 + monitor;
                else
                {
                    mix[i] += l * _local / 100 + monitor;
                    mix[i + 1] += r * _local / 100 + monitor;
                }
            }
            return valid;
        }
    }

    // Only post-AEC voice enters the effects path. Reject pre-mute queued voice even after unmute.
    public bool Mix(Span<short> voice, int epoch, Span<short> tx)
    {
        lock (_gate)
        {
            int channels = tx.Length / voice.Length;
            if (VoiceMuted || epoch != VoiceEpoch) voice.Clear();
            else
            {
                if (!_direct) _effects.Process(voice, _effect, _reverb);
                _voiceLevel = Math.Max(_voiceLevel ?? 0, CatRoomAudio.Level(voice));
            }
            bool music = _publish > 0 && _toEncoder.Count > 0;
            for (int i = 0; i < voice.Length; ++i)
            {
                short v = voice[i];
                if (_ear) _toHeadset.Write(v);
                int l = _toEncoder.Read(), r = _toEncoder.Read();
                short Sum(float bgm) => bgm == 0 ? v :
                    (short)(32768 * CatDualBusMixer.SoftClipSample((v + bgm * _publish / 100) / 32768f));
                if (channels == 1) tx[i] = Sum((l + r) * 0.5f);
                else
                {
                    tx[2 * i] = Sum(l);
                    tx[2 * i + 1] = Sum(r);
                }
            }
            return music;
        }
    }

    public void Accepted(int channels, bool music)
    {
        lock (_gate)
        {
            _channels = channels;
            _publishing |= music;
        }
    }

    public CatMediaSample Sample(CatMediaSample sample)
    {
        lock (_gate)
        {
            bool active = !sample.Muted;
            var data = sample with
            {
                Muted = !active || VoiceMuted,
                CaptureLevel = active && !VoiceMuted ? sample.CaptureLevel : null,
                AudioLevel = active && !VoiceMuted ? _voiceLevel : null,
                BgmState = _music == null ? "stopped" : _paused ? "paused" : "playing",
                BgmPlaying = _music != null && !_paused,
                BgmPositionMs = Position,
                BgmLocalVolume = _local, BgmPublishVolume = _publish,
                BgmPublishing = active && _publishing,
                EarMonitoring = active && _ear && _monitorRendered,
                VoiceEffect = _direct ? "original" : _effect.ToString().ToLowerInvariant(),
                Reverb = _direct ? "off" : _reverb.ToString().ToLowerInvariant(),
                TxChannels = active ? _channels : null
            };
            _voiceLevel = _channels = null;
            _publishing = _monitorRendered = false;
            return data;
        }
    }
}
