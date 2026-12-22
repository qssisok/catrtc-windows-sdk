namespace Keke.CatRTC.Net.Audio;

/// <summary>
/// Protect strong near speech in double talk when WebRTC's nonlinear AEC suppressor
/// briefly removes it together with the echo. Compare an aligned, linearly de-echoed
/// candidate with the actual AEC output. Do not increase the gain of the AEC output.
/// </summary>
internal sealed class RoomSpeechGuard
{
    private const int Frame = RoomEchoCanceller.FrameLength;
    private const int History = Frame * 19, Step = 6;
    // Pinned 48 kHz WebRTC AEC + NS analysis path: 15 ms before the RNNoise stage.
    private const int Alignment = Frame + Frame / 2;
    private readonly float[] _far = new float[History * 2], _low = new float[History * 2 / Step];
    private readonly float[] _near = new float[Frame / Step], _candidate = new float[Frame];
    private readonly float[] _pending = new float[Alignment], _aligned = new float[Frame];
    private readonly bool[] _accepted = new bool[Alignment], _selected = new bool[Frame];
    private int _cursor, _length, _read;
    private readonly RoomAcousticModel _model = new();
    private readonly float[] _projection = new float[Frame];
    private double _powerIn, _powerOut;
    private float _mix;
    private int _active;
    private int _lag, _confidence;

    // Mirror the latest 190 ms in a circular buffer, allowing a contiguous 10 ms
    // comparison at any delay up to 180 ms, including across its wrap point.
    internal void Reference(ReadOnlySpan<short> play, int channels)
    {
        for (int i = 0; i < Frame; i += Step)
        {
            float sum = 0;
            for (int j = 0; j < Step; ++j)
            {
                int k = (i + j) * channels;
                float v = channels == 1 ? play[k] : (play[k] + play[k + 1]) * .5f;
                _far[_cursor + History] = _far[_cursor] = v;
                ++_cursor;
                sum += v;
            }
            int p = _cursor / Step - 1;
            _low[p] = _low[p + History / Step] = sum / Step;
        }
        _model.Reference(_far.AsSpan(_cursor - Frame, Frame));
        if (_cursor == History) _cursor = 0;
        _length = Math.Min(History, _length + Frame);
    }

    private static double Energy(ReadOnlySpan<float> source)
    {
        double energy = 0;
        foreach (float value in source) energy += value * value;
        return energy;
    }

    // Estimate a coherent delayed copy of the speaker at reduced rate and refine
    // it at full rate before subtraction. Ignore weak matches to unrelated speech.
    private bool Subtract(bool direct)
    {
        double energy = 0;
        for (int i = 0; i < _near.Length; i++)
        {
            float sum = 0;
            for (int j = 0; j < Step; ++j) sum += _candidate[Step * i + j];
            _near[i] = sum / Step;
            energy += _near[i] * _near[i];
        }
        int begin = History + _cursor - _length, end = History + _cursor - Frame;
        int first = begin / Step, last = end / Step;
        double best = .66 * .66;
        int match = -1;
        double power = Energy(_low.AsSpan(first, _near.Length));
        for (int p = first; p <= last; ++p)
        {
            if (p > first)
                power += _low[p + _near.Length - 1] * _low[p + _near.Length - 1] - _low[p - 1] * _low[p - 1];
            if (power < energy * .7 || power < 1) continue;
            double cross = 0;
            for (int i = 0; i < _near.Length; ++i) cross += _near[i] * _low[p + i];
            double score = cross * cross / Math.Max(1, power * energy);
            if (score > best) { best = score; match = p * Step; }
        }
        // A strong near voice can mask the global correlation peak. A recently confirmed
        // delay still needs a positive local match on this frame before subtracting it.
        bool tracked = direct && _confidence > 0;
        if (match < 0 && tracked) match = end - _lag;
        if (match < 0) return false;
        int offset = -1;
        float gain = 0;
        bool local = tracked && Math.Abs(end - match - _lag) <= Step;
        best = local ? .20 * .20 : .63 * .63;
        energy = Energy(_candidate);
        for (int p = Math.Max(begin, match - Step); p <= Math.Min(end, match + Step); ++p)
        {
            double cross = 0;
            power = 0;
            for (int i = 0; i < Frame; ++i)
            {
                cross += _candidate[i] * _far[p + i];
                power += _far[p + i] * _far[p + i];
            }
            double score = cross * cross / Math.Max(1, power * energy);
            if (score > best)
            {
                offset = p;
                gain = (float)Math.Clamp(cross / Math.Max(1, power), -.9, .9);
                best = score;
            }
        }
        if (offset < 0) return false;
        if (direct && best >= .55 * .55)
        {
            _lag = end - offset;
            _confidence = 30;
        }
        for (int i = 0; i < Frame; i++) _candidate[i] -= gain * _far[offset + i];
        return true;
    }

    internal void Capture(ReadOnlySpan<short> samples, bool aligned)
    {
        if (!aligned || _length == 0)
        {
            _length = 0;
            _mix = 0;
            _model.Clear();
            _powerIn = _powerOut = 0;
            _active = _confidence = 0;
            Array.Clear(_pending);
            Array.Clear(_aligned);
            Array.Clear(_accepted);
            Array.Clear(_selected);
            return;
        }
        if (_confidence > 0) --_confidence;
        double farEnergy = 0, farTotal = 0;
        for (int i = 0; i < _length; i += Frame)
        {
            double frame = Energy(_far.AsSpan(History + _cursor - i - Frame, Frame));
            farEnergy = Math.Max(farEnergy, frame);
            farTotal += frame;
        }
        double input = 0;
        for (int i = 0; i < Frame; i++)
        {
            _candidate[i] = samples[i];
            input += (double)samples[i] * samples[i];
        }
        _model.Track(_candidate);
        // Reject quiet/no-reference blocks. Project up to three delayed render
        // components out of the mic before deciding whether near speech is present.
        double typical = farTotal * Frame / _length;
        // A loud, unrelated playback stream can keep the ordinary energy gate
        // closed. Require an entire window of delay evidence before admitting a
        // quieter near speaker. Never carry this exception into a later frame.
        float coherence = typical > Frame * 8000.0 * 8000 && input < typical * .07
            ? _model.PeakCorrelationSquared : 1;
        bool loudReference = coherence < .5f * .5f;
        double threshold = loudReference ? Frame * 500.0 * 500 : Math.Max(Frame * 350.0 * 350, farEnergy * .018);
        bool protect = farEnergy > Frame * 160.0 * 160 && input > threshold;
        if (protect)
        {
            for (int tap = 0; tap < 3 && Subtract(tap == 0); ++tap)
            {
                if (Energy(_candidate) < threshold) { protect = false; break; }
            }
        }
        // A strong onset must exceed both recent average and peak echo guards.
        // Retain eligibility for 160 ms across syllables, but never below threshold.
        double remaining = Energy(_candidate);
        if (!loudReference && protect && remaining > Math.Max(typical * .19, farEnergy * .06)) _active = 16;
        else _active = Math.Max(0, _active - 1);
        protect &= _active > 0 || loudReference;
        if (protect)
        {
            // Preserve the conservative single-block gate. Only after it accepts a
            // near signal, try a multi-frame projection. Reject a stale path fit
            // if subtracting it adds significant energy to this capture block.
            for (int j = 0; j < Frame; ++j) _projection[j] = samples[j];
            // A modest path gain is still audible against a loud reference.
            // A partial match must yield a credible residual. A failed fit is
            // acceptable only for a highly decorrelated signal.
            if (_model.Project(_projection, _far.AsSpan(History + _cursor - _length, _length), loudReference))
            {
                double projected = Energy(_projection);
                if (projected < threshold || loudReference && projected < .12 * input) protect = false;
                else if (projected < input * 1.15) _projection.CopyTo(_candidate, 0);
                else if (loudReference) protect = false;
            }
            else if (loudReference && coherence > .18f * .18f) protect = false;
        }
        for (int i = 0; i < Frame; i++)
        {
            _aligned[i] = _pending[_read];
            _selected[i] = _accepted[_read];
            _pending[_read] = _candidate[i];
            _accepted[_read] = protect;
            if (++_read == Alignment) _read = 0;
        }
    }

    internal void Protect(Span<short> samples)
    {
        double candidate = 0, output = 0;
        for (int i = 0; i < Frame; ++i)
        {
            if (!_selected[i]) continue;
            candidate += _aligned[i] * _aligned[i];
            output += samples[i] * samples[i];
        }
        // Leave healthy AEC output alone. Blend in only a time-aligned candidate
        // when the measured attenuation on accepted samples is excessive.
        // Compare recent energies, not a single vowel period. Fade in only on
        // sustained attenuation beyond 7 dB. Keep some WebRTC output throughout.
        _powerIn = _powerIn * .85 + candidate;
        _powerOut = _powerOut * .85 + output;
        float target = candidate == 0 ? 0 :
            .88f * (float)Math.Clamp((.44 - Math.Sqrt(_powerOut / _powerIn)) / .20, 0, 1);
        if (target == 0 && _mix == 0) return;
        for (int i = 0; i < Frame; i++)
        {
            // Fade out within the last accepted block. Never mix an unapproved
            // mic sample while the gain is decaying after a near-end syllable.
            if (!_selected[i]) { _mix = 0; continue; }
            int ahead = i + 72;
            bool held = ahead < Frame ? _selected[ahead] : _accepted[(_read + ahead - Frame) % Alignment];
            float desired = held ? target : 0;
            _mix += (desired - _mix) * (desired > _mix ? .03f : .08f);
            if (_mix < .0001f) { _mix = 0; continue; }
            samples[i] = (short)Math.Clamp(MathF.Round(samples[i] + _mix * (_aligned[i] - samples[i])),
                short.MinValue, short.MaxValue);
        }
    }
}
