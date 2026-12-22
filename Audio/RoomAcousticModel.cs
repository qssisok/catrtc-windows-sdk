namespace Keke.CatRTC.Net.Audio;

/// <summary>
/// Estimate the linear part of the speaker path over several frames. A strong vowel
/// may bury the delay peak for one 10 ms frame while the room path is still stable.
/// The model only supplies a candidate to the double-talk guard, never a speech gate.
/// </summary>
internal sealed class RoomAcousticModel
{
    private const int Frame = RoomEchoCanceller.FrameLength;
    private const int Step = 6, MaxDelay = Frame * 18, Delays = MaxDelay / Step + 1;
    private const int Window = Frame * 8, History = Window + MaxDelay;
    private readonly float[] _filtered = new float[History * 2], _low = new float[History * 2 / Step];
    private readonly float[] _near = new float[Window], _residual = new float[Window], _capture = new float[Frame / Step];
    private readonly float[] _scores = new float[Delays], _cross = new float[Delays], _power = new float[Delays];
    private int _cursor, _frames;
    private float _lastFar, _lastNear, _lastFarLow, _lastNearLow;
    private double _level;

    // Pre-emphasize both signals so periodic fundamentals dominate the delay search less.
    internal void Reference(ReadOnlySpan<float> samples)
    {
        for (int i = 0; i < Frame; i += Step)
        {
            float sum = 0;
            for (int j = 0; j < Step; ++j)
            {
                float x = samples[i + j];
                _filtered[_cursor] = _filtered[History + _cursor] = x - .96f * _lastFar;
                _lastFar = x;
                sum += x;
                ++_cursor;
            }
            int p = _cursor / Step - 1;
            _low[p] = _low[History / Step + p] = sum - .97f * _lastFarLow;
            _lastFarLow = sum;
        }
        if (_cursor == History) _cursor = 0;
    }

    internal void Clear()
    {
        if (_frames == 0) return;
        _cursor = _frames = 0;
        _lastFar = _lastNear = _lastFarLow = _lastNearLow = 0;
        _level = 0;
        Array.Clear(_near);
        Array.Clear(_low);
        Array.Clear(_filtered);
        Array.Clear(_power);
        Array.Clear(_cross);
    }

    internal void Track(ReadOnlySpan<float> samples)
    {
        const double memory = .90;
        Array.Copy(_near, Frame, _near, 0, Window - Frame);
        _frames = Math.Min(_frames + 1, Window / Frame);
        double energy = 0;
        for (int i = 0; i < Frame; i += Step)
        {
            float sum = 0;
            for (int j = 0; j < Step; ++j)
            {
                float x = samples[i + j];
                _near[Window - Frame + i + j] = x - .96f * _lastNear;
                _lastNear = x;
                sum += x;
            }
            float y = sum - .97f * _lastNearLow;
            _capture[i / Step] = y;
            _lastNearLow = sum;
            energy += y * y;
        }
        _level = memory * _level + energy;
        // Update all coarse lag estimates at 8 kHz, including during far-only speech.
        int start = (History + _cursor - Frame) / Step;
        double power = 0;
        for (int j = 0; j < _capture.Length; ++j) power += _low[start + j] * _low[start + j];
        for (int i = 0; i < Delays; ++i)
        {
            int p = start - i;
            if (i > 0) power += _low[p] * _low[p] - _low[p + _capture.Length] * _low[p + _capture.Length];
            double dot = 0;
            for (int j = 0; j < _capture.Length; ++j) dot += _capture[j] * _low[p + j];
            _cross[i] = (float)(memory * _cross[i] + dot);
            _power[i] = (float)(memory * _power[i] + power);
            _scores[i] = (float)(_cross[i] * _cross[i] / Math.Max(1, _level * _power[i]));
        }
    }

    // The projection consumes the scores, so this check must run before Project.
    internal float PeakCorrelationSquared
    {
        get
        {
            if (_frames < Window / Frame) return 1;
            float peak = 0;
            foreach (float score in _scores)
                peak = Math.Max(peak, score);
            return peak;
        }
    }

    // Refine at most four distinct peaks at full resolution. Fit each additional
    // path to the remaining error. Subtract from the original full-band signal.
    internal bool Project(Span<float> samples, ReadOnlySpan<float> render, bool loudReference)
    {
        if (_frames < 4) return false;
        bool matched = false;
        Array.Copy(_near, _residual, Window);
        for (int k = 0; k < 4; ++k)
        {
            int index = -1;
            float top = .075f * .075f;
            for (int j = 0; j < Delays; ++j)
            {
                if (_scores[j] <= top) continue;
                top = _scores[j];
                index = j;
            }
            if (index < 0) break;
            for (int j = Math.Max(0, index - 2); j <= Math.Min(Delays - 1, index + 2); ++j) _scores[j] = 0;

            int delay = -1, last = Math.Min(render.Length - Frame, index * Step + Step);
            double best = 0, gain = 0;
            for (int lag = Math.Max(0, index * Step - Step); lag <= last; ++lag)
            {
                int q = History + _cursor - Window - lag;
                double xy = 0, xx = 0;
                for (int j = 0; j < Window; ++j)
                {
                    float x = _filtered[q + j];
                    xy += _residual[j] * x;
                    xx += x * x;
                }
                double score = xy * xy / Math.Max(1, xx);
                if (score <= best) continue;
                gain = xy / Math.Max(1, xx);
                best = score;
                delay = lag;
            }
            if (delay < 0 || Math.Abs(gain) < (loudReference ? .01 : .035) || Math.Abs(gain) > .90) continue;
            matched = true;
            int filtered = History + _cursor - Window - delay;
            int original = render.Length - Frame - delay;
            for (int j = 0; j < Window; ++j) _residual[j] -= (float)gain * _filtered[filtered + j];
            for (int j = 0; j < Frame; ++j) samples[j] -= (float)gain * render[original + j];
        }
        return matched;
    }
}
