namespace Keke.CatRTC.Net.Audio;

/// <summary>Supplement NetEq only on a persistently impaired receiver. No second PCM queue.</summary>
internal sealed class RoomJitterControl
{
    private int _impaired, _healthy;
    internal int MinimumMs { get; private set; }

    internal int Observe(double? jitter, ulong? concealed, uint? nack)
    {
        if (jitter is not (>= 0 and < 3600)) jitter = null;
        if (jitter == null && concealed == null && nack == null) return MinimumMs;
        // A few successful retransmissions without PLC need no extra latency.
        if (jitter >= .030 || concealed >= 1440 || (nack > 0 && concealed >= 480))
        {
            _healthy = 0;
            if (++_impaired >= 2 || (jitter >= .090 && concealed >= 4800))
            {
                MinimumMs = Math.Min(120, MinimumMs + 40);
                _impaired = 0;
            }
        }
        else
        {
            _impaired = 0;
            if (++_healthy >= 5)
            {
                MinimumMs = Math.Max(0, MinimumMs - 40);
                _healthy = 0;
            }
        }
        return MinimumMs;
    }

    private int _applied;
    internal void Apply(string sid, int minimumMs)
    {
        if (minimumMs != _applied && RoomNativeAudio.SetJitterMinimum(sid, minimumMs))
            _applied = minimumMs;
    }
}
