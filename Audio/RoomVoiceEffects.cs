namespace Keke.CatRTC.Net.Audio;

/// <summary>Post-AEC mono vocal path. Never feed music or other participants through these delays.</summary>
internal sealed class RoomVoiceEffects
{
    // Two crossfaded, fractional read heads keep the output clock at 48 kHz.
    private const int Window = 1920;
    private readonly float[] _pitch = new float[Window + 4];
    private int _write;
    private double _phase;
    private readonly Comb _left = new(1493), _right = new(1867), _center = new(2213);

    private sealed class Comb(int length)
    {
        private readonly float[] _line = new float[length];
        private int _cursor;
        private float _low;
        internal float Feed(float input, float feedback)
        {
            float delayed = _line[_cursor];
            _low += 0.65f * (delayed - _low);
            _line[_cursor] = input + _low * feedback;
            if (++_cursor == length) _cursor = 0;
            return delayed;
        }

        internal void Clear()
        {
            Array.Clear(_line);
            _low = _cursor = 0;
        }
    }

    private float Read(double phase)
    {
        double pos = _write + _pitch.Length - 2 - phase * Window;
        int i = (int)pos;
        float fraction = (float)(pos - i);
        if (i >= _pitch.Length) i -= _pitch.Length;
        float a = _pitch[i], b = _pitch[i + 1 == _pitch.Length ? 0 : i + 1];
        return a + fraction * (b - a);
    }

    public void Clear()
    {
        Array.Clear(_pitch);
        _phase = _write = 0;
        _left.Clear();
        _right.Clear();
        _center.Clear();
    }

    public void Process(Span<short> voice, CatVoiceEffect effect, CatReverb reverb)
    {
        if (effect == CatVoiceEffect.Original && reverb == CatReverb.Off) return;
        double step = (1 - Math.Pow(2, (effect == CatVoiceEffect.Bright ? 3 : -3) / 12.0)) / Window;
        float feedback = reverb == CatReverb.Hall ? 0.74f : 0.46f;
        float wet = reverb == CatReverb.Hall ? 0.15f : 0.10f;
        for (int i = 0; i < voice.Length; i++)
        {
            float sample = voice[i] / 32768f;
            if (effect != CatVoiceEffect.Original)
            {
                _pitch[_write] = sample;
                double other = _phase < 0.5 ? _phase + 0.5 : _phase - 0.5;
                float gain = (float)(0.5 - 0.5 * Math.Cos(Math.Tau * _phase));
                sample = Read(_phase) * gain + Read(other) * (1 - gain);
                if (++_write == _pitch.Length) _write = 0;
                _phase += step;
                _phase -= Math.Floor(_phase);
            }
            if (reverb != CatReverb.Off)
            {
                float reflections = _left.Feed(sample, feedback) + _right.Feed(sample, feedback) +
                    _center.Feed(sample, feedback);
                sample = (1 - wet) * sample + wet * reflections;
            }
            voice[i] = (short)(32768f * CatDualBusMixer.SoftClipSample(sample));
        }
    }
}
