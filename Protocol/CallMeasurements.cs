using System.Diagnostics;

namespace Keke.CatRTC.Net;

/// <summary>One explicit join. Routing and capture changes do not reset the call clock.</summary>
internal sealed class CallMeasurements
{
    private readonly string _id = Guid.NewGuid().ToString("D");
    private readonly long _start = Stopwatch.GetTimestamp();
    private long _next, _joined = -1, _first = -1;
    private int _reconnected;

    private long Elapsed => Stopwatch.GetElapsedTime(_start).Ticks / TimeSpan.TicksPerMillisecond;
    internal void Connected() => Interlocked.CompareExchange(ref _joined, Elapsed, -1);
    internal void Recovered() => Interlocked.Increment(ref _reconnected);
    internal void Decoded() => Interlocked.CompareExchange(ref _first, Elapsed, -1);

    internal CatMediaSample Stamp(CatMediaSample value)
    {
        long joined = Interlocked.Read(ref _joined);
        long first = Interlocked.Read(ref _first);
        return value with
        {
            CallId = _id,
            SampleSeq = Interlocked.Increment(ref _next),
            JoinMs = joined >= 0 ? joined : null,
            FirstAudioMs = first >= 0 ? first : null,
            ReconnectCount = Volatile.Read(ref _reconnected)
        };
    }
}
