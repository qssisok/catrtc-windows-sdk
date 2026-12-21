namespace Keke.CatRTC.Net.Audio;

/// <summary>
/// Post-AEC residual guard. Search a short downsampled render history on every capture block
/// so a reflection can overtake the previous dominant path without freezing an old delay.
/// The real stereo render is never modified. All state belongs to the capture thread.
/// </summary>
internal sealed class RoomResidualEcho
{
    private const int Step = 8, Block = RoomEchoCanceller.FrameLength / Step;
    private const int Window = Block * 2, History = Block * 20;
    private readonly float[] _far = new float[History * 2], _near = new float[Window];
    private int _cursor, _blocks;
    private float _gain = 1;

    internal void Reference(ReadOnlySpan<short> play, int channels)
    {
        int stride = Step * channels;
        for (int i = 0; i < Block; ++i)
        {
            int sum = 0;
            for (int k = i * stride; k < (i + 1) * stride; ++k) sum += play[k];
            _far[_cursor + History] = _far[_cursor] = (float)sum / stride;
            ++_cursor;
        }
        if (_cursor == History) _cursor = 0;
        _blocks = Math.Min(History / Block, _blocks + 1);
    }

    internal void Process(Span<short> samples, bool aligned)
    {
        if (!aligned)
        {
            // Discontinuity: never compare stale reference data with the new capture.
            _blocks = 0;
            _gain = 1;
            return;
        }
        Array.Copy(_near, Block, _near, 0, Block);
        for (int i = 0; i < Block; ++i)
        {
            int sum = 0;
            for (int k = i * Step; k < (i + 1) * Step; ++k) sum += samples[k];
            _near[Block + i] = (float)sum / Step;
        }
        if (_blocks < 2) return;
        double nearEnergy = 0;
        for (int i = 0; i < Window; ++i) nearEnergy += _near[i] * _near[i];
        double best = 0;
        if (nearEnergy > Window * 4)
        {
            int first = History + _cursor - _blocks * Block;
            int last = History + _cursor - Window;
            double farEnergy = 0;
            for (int i = 0; i < Window; ++i) farEnergy += _far[first + i] * _far[first + i];
            for (int p = first; p <= last; ++p)
            {
                if (p > first)
                    farEnergy += _far[p + Window - 1] * _far[p + Window - 1] - _far[p - 1] * _far[p - 1];
                if (farEnergy < nearEnergy * 2.5) continue;
                double cross = 0;
                for (int i = 0; i < Window; ++i) cross += _near[i] * _far[p + i];
                best = Math.Max(best, cross * cross / (nearEnergy * farEnergy));
            }
        }
        // A strong near voice or decorrelated residual releases attenuation immediately.
        float target = 1 - .76f * Math.Clamp(((float)Math.Sqrt(best) - .62f) / .26f, 0, 1);
        if (_gain == 1 && target == 1) return;
        for (int i = 0; i < samples.Length; ++i)
        {
            _gain += (target - _gain) * (target > _gain ? .035f : .008f);
            samples[i] = (short)MathF.Round(samples[i] * _gain);
        }
    }
}
