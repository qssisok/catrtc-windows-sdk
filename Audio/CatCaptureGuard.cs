using System;

namespace Keke.CatRTC.Net.Audio;

/// <summary>One 48 kHz mono microphone channel before digital music is added.
/// A periodic-content hint and a narrow, persistent feedback guard.
/// No allocations or storage of raw microphone samples on the audio thread.</summary>
internal sealed class CatCaptureGuard
{
    public bool MusicDetected => _periodic >= 12;
    public bool FeedbackSuppressed { get; private set; }
    private int _periodic, _streak;
    private double _frequency, _initial, _z1, _z2;

    public void Reset()
    {
        _periodic = 0;
        ClearTone();
    }

    private void ClearTone()
    {
        _streak = 0;
        FeedbackSuppressed = false;
        _z1 = _z2 = 0;
    }

    // Positive autocorrelation of first differences, ignoring DC.
    private static bool Repeats(ReadOnlySpan<short> x)
    {
        for (int lag = 48; lag <= 288; lag += 4)
        {
            double xy = 0, xx = 0, yy = 0;
            for (int i = lag; i < 476; i += 4)
            {
                double d = x[i - lag + 4] - x[i - lag];
                double e = x[i + 4] - x[i];
                xy += d * e;
                xx += d * d;
                yy += e * e;
            }
            if (xy > 0 && xy * xy > .72 * xx * yy) return true;
        }
        return false;
    }

    public void Process(Span<short> samples, bool speaker)
    {
        if (samples.Length != 480) { Reset(); return; }
        double power = 0, dot = 0;
        for (int i = 1; i < 479; i++)
        {
            double value = samples[i];
            power += value * value;
            dot += value * (samples[i - 1] + samples[i + 1]);
        }
        double level = power / 478;
        _periodic = Math.Clamp(_periodic + (level > 1600 && Repeats(samples) ? 1 : -3), 0, 16);
        if (!speaker || level < 350.0 * 350) { ClearTone(); return; }
        double c = Math.Clamp(dot / (2 * power), -1, 1);
        double hz = Math.Acos(c) * 48000 / (2 * Math.PI);
        if (hz < 850 || hz > 7600) { ClearTone(); return; }
        // Confirm single-bin purity before touching the PCM.
        double u = 0, v = 0;
        for (int i = 0; i < 480; i++)
        {
            double next = samples[i] + 2 * c * u - v;
            v = u;
            u = next;
        }
        if (2 * (u * u + v * v - 2 * c * u * v) < .93 * 480 * power)
        { ClearTone(); return; }
        if (_streak == 0 || Math.Abs(hz - _frequency) > 32)
        {
            ClearTone();
            _frequency = hz;
            _initial = level;
        }
        _streak = Math.Min(_streak + 1, 100);
        if (_streak >= 6 && level > 2500.0 * 2500 &&
            (level > _initial * 2 || (_streak >= 12 && level > 7500.0 * 7500))) FeedbackSuppressed = true;
        if (!FeedbackSuppressed) return;
        const double r = .994;
        double k = 2 * Math.Cos(2 * Math.PI * _frequency / 48000);
        for (int i = 0; i < 480; i++)
        {
            double x = samples[i];
            double y = r * x + _z1;
            _z1 = r * k * (y - x) + _z2;
            _z2 = r * (x - r * y);
            samples[i] = (short)Math.Clamp(y, short.MinValue, short.MaxValue);
        }
        _periodic = 0;
    }
}
