using System.Diagnostics;
using LiveKit.Rtc;
using Keke.CatRTC.Net.Audio;
using RtcStats = LiveKit.Proto.RtcStats;

namespace Keke.CatRTC.Net.Protocol;

/// <summary>Owned by one connected room and sampled serially from its reporting loop.</summary>
internal sealed class CatRtpStatistics
{
    private readonly record struct StreamKey(string TrackSid, string Id, uint Ssrc);
    private readonly record struct Counter(
        long SampledAt, long? RtcTimestamp, ulong? Bytes, ulong? Received, long? Lost, ulong? Concealed = null,
        ulong? Retransmitted = null, uint? Nacks = null, double? Jitter = null, ulong? Emitted = null,
        double? Delay = null, double? Target = null);

    private readonly record struct Delta(double? Kbps, double? LossPct, long? Concealed,
        double? RetransmitKbps, long? Nacks, int? DelayMs, int? TargetMs, long? EmittedSamples);

    private sealed class Window
    {
        private Dictionary<StreamKey, Counter> _previous = new();

        private readonly Dictionary<StreamKey, RoomJitterControl> _floors = new();

        private static int? AverageMs(double accumulated, double emitted)
        {
            double value = accumulated * 1000 / emitted;
            return value is >= 0 and <= int.MaxValue
                ? (int)Math.Round(value, MidpointRounding.AwayFromZero) : null;
        }

        public Delta Update(Dictionary<StreamKey, Counter> current, bool receiver = false)
        {
            double? kbps = null;
            double received = 0, lost = 0;
            long concealed = 0;
            int known = 0, haveNacks = 0, haveRetransmissions = 0, haveDelay = 0, haveTarget = 0;
            long nacks = 0;
            double retransmissions = 0, delay = 0, target = 0;
            long emitted = 0;
            int haveEmitted = 0;
            bool sameSet = current.Count == _previous.Count;
            if (receiver)
            {
                foreach (var key in _floors.Keys.Where(k => !current.ContainsKey(k)).ToArray())
                {
                    _floors[key].Apply(key.TrackSid, 0);
                    _floors.Remove(key);
                }
            }
            foreach (var (key, now) in current)
            {
                if (!_previous.TryGetValue(key, out var old)) continue;
                if (now.RtcTimestamp <= old.RtcTimestamp) continue;
                var seconds = Stopwatch.GetElapsedTime(old.SampledAt, now.SampledAt).TotalSeconds;
                if (seconds is <= 0 or >= 5) continue;
                // A payload counter reset, source change or partial aggregate must not
                // turn old repair bytes into fresh congestion on another stream.
                if (sameSet && now.Retransmitted is ulong total && old.Retransmitted is ulong previous &&
                    total >= previous && now.Bytes is ulong sentNow && old.Bytes is ulong sentBefore &&
                    sentNow >= sentBefore && total - previous <= sentNow - sentBefore)
                {
                    retransmissions += (total - previous) * .008 / seconds;
                    ++haveRetransmissions;
                }
                uint? reports = null;
                if (now.Nacks is uint sent && old.Nacks is uint initial && sent >= initial)
                {
                    reports = sent - initial;
                    nacks += reports.Value;
                    ++haveNacks;
                }
                if (now.Emitted is ulong samples && old.Emitted is ulong first && samples >= first &&
                    samples - first <= (ulong)(long.MaxValue - emitted))
                {
                    emitted += (long)(samples - first);
                    ++haveEmitted;
                    if (now.Delay >= old.Delay)
                    {
                        if (samples > first) delay += now.Delay!.Value - old.Delay!.Value;
                        ++haveDelay;
                    }
                    if (now.Target >= old.Target)
                    {
                        if (samples > first) target += now.Target!.Value - old.Target!.Value;
                        ++haveTarget;
                    }
                }
                ulong? plc = null;
                if (now.Concealed is ulong count && old.Concealed is ulong before &&
                    count >= before && count - before <= (ulong)(long.MaxValue - concealed))
                {
                    plc = count - before;
                    concealed += (long)plc;
                    ++known;
                }
                if (receiver)
                {
                    if (!_floors.TryGetValue(key, out var control)) _floors[key] = control = new();
                    control.Apply(key.TrackSid, control.Observe(now.Jitter, plc, reports));
                }
                if (now.Bytes is ulong bytes && old.Bytes is ulong prevBytes && bytes >= prevBytes)
                    kbps = (kbps ?? 0) + (bytes - prevBytes) * 0.008 / seconds;
                if (now.Received is ulong packets && old.Received is ulong prevPackets &&
                    now.Lost is long missing && old.Lost is long prevLost &&
                    packets >= prevPackets && prevLost >= 0 && missing >= prevLost)
                {
                    received += packets - prevPackets;
                    lost += missing - prevLost;
                }
            }
            // Subscriptions, mutes and republished SSRCs start a new interval.
            _previous = current;
            bool Complete(int valid) => valid > 0 && valid == current.Count;
            return new Delta(kbps, received + lost > 0 ? lost * 100 / (received + lost) : null,
                Complete(known) ? concealed : null,
                Complete(haveRetransmissions) ? retransmissions : null,
                Complete(haveNacks) ? nacks : null,
                Complete(haveDelay) && emitted > 0 ? AverageMs(delay, emitted) : null,
                Complete(haveTarget) && emitted > 0 ? AverageMs(target, emitted) : null,
                sameSet && Complete(haveEmitted) && Complete(known) ? emitted : null);
        }
    }

    // RTCP updates less frequently than GetStats. Only consume a report once.
    private StreamKey? _feedbackSource;
    private ulong? _measurements;
    private long? _timestamp;

    private bool Fresh(string sid, RtcStats.Types.RemoteInboundRtp report)
    {
        var feedback = report.RemoteInbound;
        ulong? measurements = feedback is { HasRoundTripTimeMeasurements: true, RoundTripTimeMeasurements: > 0 }
            ? feedback.RoundTripTimeMeasurements : null;
        long? timestamp = report.Rtc is { HasTimestamp: true } rtc ? rtc.Timestamp : null;
        var key = new StreamKey(sid, report.Rtc?.Id ?? "", report.Stream.Ssrc);
        if (_feedbackSource == key)
        {
            if (measurements.HasValue && _measurements.HasValue)
            {
                if (measurements == _measurements) return false;
            }
            else if (timestamp.HasValue && _timestamp.HasValue && timestamp <= _timestamp) return false;
        }
        _feedbackSource = key;
        _measurements = measurements;
        _timestamp = timestamp;
        return measurements.HasValue || timestamp.HasValue;
    }

    private readonly Window _tx = new(), _rx = new();
    internal readonly record struct Report(string Sid, bool Sending, long SampledAt, IReadOnlyList<RtcStats> Stats, bool Extended = true);

    private static async Task<Report> ReadAsync(Track track, bool sending, CancellationToken token)
    {
        try
        {
            var stats = await track.GetStatsAsync(token).ConfigureAwait(false);
            // Compare counters over the elapsed monotonic time between the two reads.
            return new Report(track.Sid, sending, Stopwatch.GetTimestamp(), stats, RoomNativeAudio.HasExtendedStats);
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException or InvalidOperationException)
        {
            // A disposed or late track must not suppress the other participants' samples.
            return new Report(track.Sid, sending, 0, Array.Empty<RtcStats>());
        }
    }

    public async Task<CatMediaSample> SampleAsync(CatMediaSample baseline, LocalAudioTrack? published,
        RemoteAudioTrack[] subscribed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(700);
        var requests = new List<Task<Report>>(subscribed.Length + 1);
        // The same track can carry music while its vocal path is muted.
        if (published is { IsMuted: false })
            requests.Add(ReadAsync(published, true, timeout.Token));
        // The caller filters subscriptions using publication.IsMuted, which is updated on remote events.
        foreach (var track in subscribed)
            requests.Add(ReadAsync(track, false, timeout.Token));
        var reports = await Task.WhenAll(requests).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return Measure(baseline, reports);
    }

    private static int? MaxMs(int? previous, double seconds) =>
        seconds is >= 0 and < 3600
            ? Math.Max(previous ?? 0, (int)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero))
            : previous;

    internal CatMediaSample Measure(CatMediaSample baseline, IEnumerable<Report> reports)
    {
        var tx = new Dictionary<StreamKey, Counter>();
        var rx = new Dictionary<StreamKey, Counter>();
        int? iceRtt = null, senderIceRtt = null, feedbackRtt = null, jitter = null, feedbackJitter = null;
        double? txLoss = null;
        bool allReceived = true;

        foreach (var report in reports)
        {
            if (!report.Sending && !report.Stats.Any(s => s.InboundRtp is
                { Rtc: not null, Stream: { Kind: "audio", HasSsrc: true } })) allReceived = false;
            var selected = report.Stats.Select(s => s.Transport?.Transport_?.SelectedCandidatePairId)
                .Where(id => !string.IsNullOrEmpty(id)).ToHashSet();
            foreach (var s in report.Stats)
            {
                if (s.CandidatePair is { Rtc: { } rtc, CandidatePair_: { HasCurrentRoundTripTime: true } pair }
                    && selected.Contains(rtc.Id))
                {
                    iceRtt = MaxMs(iceRtt, pair.CurrentRoundTripTime);
                    if (report.Sending) senderIceRtt = MaxMs(senderIceRtt, pair.CurrentRoundTripTime);
                }

                if (report.Sending)
                {
                    if (s.OutboundRtp is { Rtc: { } local, Stream: { Kind: "audio", HasSsrc: true } up,
                            Sent: { HasBytesSent: true } sent } output)
                        tx[new StreamKey(report.Sid, local.Id, up.Ssrc)] = new Counter(report.SampledAt,
                            local.HasTimestamp ? local.Timestamp : null, sent.BytesSent, null, null,
                            Retransmitted: report.Extended && output.Outbound is
                                { HasRetransmittedBytesSent: true, RetransmittedBytesSent: < ulong.MaxValue } counter
                                ? counter.RetransmittedBytesSent : null);

                    if (s.RemoteInboundRtp is not { Stream.Kind: "audio" } feedback) continue;
                    if (feedback.Received is { HasJitter: true } remote)
                        feedbackJitter = MaxMs(feedbackJitter, remote.Jitter);
                    if (feedback.RemoteInbound is not { } rtcp || !Fresh(report.Sid, feedback)) continue;
                    if (rtcp.HasRoundTripTime) feedbackRtt = MaxMs(feedbackRtt, rtcp.RoundTripTime);
                    if (rtcp.HasFractionLost && rtcp.FractionLost is >= 0 and <= 1)
                        txLoss = Math.Max(txLoss ?? 0, rtcp.FractionLost * 100);
                }
                else if (s.InboundRtp is { Rtc: { } inbound, Stream: { Kind: "audio", HasSsrc: true } down } data)
                {
                    var recv = data.Received;
                    var extended = report.Extended ? data.Inbound : null;
                    if (recv?.HasJitter == true) jitter = MaxMs(jitter, recv.Jitter);
                    rx[new StreamKey(report.Sid, inbound.Id, down.Ssrc)] = new Counter(report.SampledAt,
                        inbound.HasTimestamp ? inbound.Timestamp : null,
                        data.Inbound?.HasBytesReceived == true ? data.Inbound.BytesReceived : null,
                        recv?.HasPacketsReceived == true ? recv.PacketsReceived : null,
                        recv?.HasPacketsLost == true ? recv.PacketsLost : null,
                        data.Inbound?.HasConcealedSamples == true ? data.Inbound.ConcealedSamples : null,
                        Nacks: extended is { HasNackCount: true, NackCount: < uint.MaxValue } ? extended.NackCount : null,
                        Jitter: recv?.HasJitter == true ? recv.Jitter : null,
                        Emitted: extended is { HasJitterBufferEmittedCount: true, JitterBufferEmittedCount: < ulong.MaxValue }
                            ? extended.JitterBufferEmittedCount : null,
                        Delay: extended is { HasJitterBufferDelay: true, JitterBufferDelay: >= 0 and < double.PositiveInfinity }
                            ? extended.JitterBufferDelay : null,
                        Target: extended is { HasJitterBufferTargetDelay: true, JitterBufferTargetDelay: >= 0 and < double.PositiveInfinity }
                            ? extended.JitterBufferTargetDelay : null);
                }
            }
        }

        var upload = _tx.Update(tx);
        var download = _rx.Update(rx, receiver: true);
        return baseline with
        {
            TxKbps = upload.Kbps, RxKbps = download.Kbps,
            TxLossPct = txLoss, RxLossPct = download.LossPct,
            UplinkRttMs = feedbackRtt, UplinkIceRttMs = senderIceRtt,
            TxRetransmitKbps = upload.RetransmitKbps,
            RxNackCount = allReceived ? download.Nacks : null,
            JitterBufferMs = allReceived ? download.DelayMs : null,
            JitterTargetMs = allReceived ? download.TargetMs : null,
            EmittedSamples = allReceived ? download.EmittedSamples : null,
            ConcealedSamples = allReceived ? download.Concealed : null,
            RttMs = iceRtt ?? feedbackRtt, JitterMs = jitter ?? feedbackJitter
        };
    }
}
