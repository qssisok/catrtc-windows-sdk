using System;
using System.Diagnostics;
using Keke.CatRTC.Net.Audio;
using Keke.CatRTC.Net.Protocol;
using LiveKit.Proto;

namespace Keke.CatRTC.Net.Tests;

internal static class AdaptiveTests
{
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    public static void Run()
    {
        foreach (var (profile, ceiling) in new[] {
            (CatAudioProfile.VoiceChat, 48), (CatAudioProfile.MusicStereo, 128), (CatAudioProfile.StudioDirect, 192) })
        {
            var cap = new RoomUplink(profile);
            Require(cap.Target == ceiling && cap.Observe(3, null) == "good", "Single moderate report");
            Require(cap.Observe(null, 250) == "strained" && cap.Target == ceiling * 3 / 4, "Moderate loss");
            Require(cap.Observe(0, 500) == "poor" && cap.Target == ceiling / 2, "High RTT");
            for (int i = 0; i < 5; ++i) Require(cap.Observe(0, 40) == "poor", "Early recovery");
            Require(cap.Observe(null, null) == null && cap.Observe(double.NaN, -1) == null, "Missing feedback");
            Require(cap.Observe(0, 40) == "strained" && cap.Target == ceiling * 3 / 4, "Recovery step");
            for (int i = 0; i < 6; ++i) cap.Observe(1.0, 42);
            Require(cap.Target == ceiling && cap.Observe(10, null) == "poor", "Recovery and severe loss");
        }

        CheckPressure();
        CheckReceiver();
        var stats = new CatRtpStatistics();
        CatMediaSample Read(int tick, ulong? concealed, ulong number)
        {
            var inbound = new InboundRtpStreamStats { BytesReceived = (ulong)tick * 1000 };
            if (concealed.HasValue) inbound.ConcealedSamples = concealed.Value;
            return stats.Measure(new CatMediaSample(CatRole.Broadcaster, false), new[] {
                new CatRtpStatistics.Report("uplink", true, Stopwatch.Frequency * tick, new RtcStats[] {
                    new() { RemoteInboundRtp = new() {
                        Rtc = new() { Id = "sender", Timestamp = tick * 1000000L },
                        Stream = new() { Kind = "audio", Ssrc = 1 },
                        RemoteInbound = new() { FractionLost = .125, RoundTripTime = .54, RoundTripTimeMeasurements = number }
                    } }
                }),
                new CatRtpStatistics.Report("downlink", false, Stopwatch.Frequency * tick, new RtcStats[] {
                    new() { InboundRtp = new() {
                        Rtc = new() { Id = "receiver", Timestamp = tick * 1000000L },
                        Stream = new() { Kind = "audio", Ssrc = 2 },
                        Inbound = inbound
                    } }
                })
            });
        }
        Require(Read(1, 100, 1) is { ConcealedSamples: null, TxLossPct: 12.5, UplinkRttMs: 540 }, "Baseline");
        Require(Read(2, 580, 1) is { ConcealedSamples: 480, TxLossPct: null, UplinkRttMs: null }, "Duplicate RTCP");
        Require(Read(3, 580, 2) is { ConcealedSamples: 0, TxLossPct: 12.5 }, "New RTCP");
        Require(Read(4, 0, 3).ConcealedSamples == null && Read(5, null, 4).ConcealedSamples == null &&
            Read(6, 1000, 5).ConcealedSamples == null, "Counter reset or missing");
        Console.WriteLine("PASS fresh uplink feedback, hysteresis, all profiles and loss concealment counters");
    }

    private static void CheckPressure()
    {
        foreach (var profile in Enum.GetValues<CatAudioProfile>())
        {
            var control = new RoomUplink(profile);
            int full = control.Target;
            Require(control.Observe(null, null, 15.99, 8) == null &&
                control.Observe(null, null, 32, 32.1) == null &&
                control.Observe(null, null, double.PositiveInfinity, 8) == null &&
                control.Observe(null, null, 32, -1) == null &&
                control.Observe(null, null, 16, double.NaN) == null, "Invalid send window");
            control.Observe(0, 25, 100, 25);
            control.Observe(0, 25, 100, null);
            Require(control.Observe(0, 25, 100, 18) == "good", "missing data breaks pressure streak");
            Require(control.Observe(null, null, 100, 25) == "strained" && control.Target == full * 3 / 4,
                "two warning windows without waiting for another receiver report");
            Require(control.Observe(0, 12, 16, 4) == "poor" && control.Target == full / 2,
                "repairs consume bandwidth with no residual loss");
            for (int i = 0; i < 10; ++i)
            {
                control.Observe(0, 30, 100, 8);
                control.Observe(null, null, 100, 0);
            }
            for (int i = 0; i < 5; ++i) control.Observe(0, null, 100, 7.99);
            Require(control.Target == full / 2, "recovery requires fresh RTCP and low repair share");
            Require(control.Observe(0, 30, 100, 1) == "strained", "recover by one tier");
            for (int i = 0; i < 6; ++i) control.Observe(0, 30, 100, 12);
            Require(control.Target == full * 3 / 4, "protection remains until full quality");
            for (int i = 0; i < 6; ++i) control.Observe(0, 30);
            Require(control.Target == full, "no retransmit measurement retains RTCP recovery");
            control.Observe(14, null);
            for (int i = 0; i < 6; ++i) control.Observe(0, 30, 100, 12);
            Require(control.Target == full * 3 / 4, "normal RTCP recovery after protection cleared");
            var emergency = new RoomUplink(profile);
            Require(emergency.Observe(null, null, 100, 40) == "poor", "Emergency retransmission threshold");
            for (int i = 0; i < 9; ++i) emergency.Observe(null, 19);
            Require(emergency.Target == full / 2, "RTT alone cannot prove loss recovery");
            var ice = new RoomUplink(profile);
            Require(ice.Observe(null, null, 0, null, 900) == null &&
                ice.Observe(null, null, 100, null, 500) == "poor", "High ICE RTT requires live uplink");
            var receiverOnly = new CatMediaSample(CatRole.Broadcaster, false, RxLossPct: 80, RttMs: 700)
                { ConcealedSamples = 24000, RxNackCount = 100 };
            Require(control.Apply(receiverOnly, "").NetworkState == null, "downlink must not drive uplink");
        }
        Console.WriteLine("PASS sender-only pressure, RTCP recovery, low-rate and missing counters");
    }

    private static void CheckReceiver()
    {
        var burst = new RoomJitterControl();
        Require(burst.Observe(.090, 4800, 0) == 40, "Severe simultaneous jitter and concealment");
        var floor = new RoomJitterControl();
        Require(floor.Observe(.04, 0, 0) == 0 && floor.Observe(.03, 0, 0) == 40, "persistent jitter");
        Require(floor.Observe(null, 480, 1) == 40 && floor.Observe(null, 1440, 0) == 80, "late repair");
        for (int i = 0; i < 10; ++i) floor.Observe(.1, 0, 0);
        Require(floor.MinimumMs == 120 && floor.Observe(null, null, null) == 120, "bounded floor");
        for (int i = 0; i < 15; ++i) floor.Observe(.002, 0, 3);
        Require(floor.MinimumMs == 0, "release to NetEq on healthy playout");

        var stats = new CatRtpStatistics();
        CatMediaSample Read(int tick, uint source, int count, bool extended = true)
        {
            var received = new RtcStats[2];
            for (int i = 0; i < 2; ++i)
                received[i] = new RtcStats { InboundRtp = new() {
                    Rtc = new() { Id = "rx" + i, Timestamp = tick * 1000000L },
                    Stream = new() { Kind = "audio", Ssrc = (uint)i + source },
                    Inbound = new() {
                        ConcealedSamples = (ulong)(count * 2),
                        NackCount = (uint)(count * (i + 1)),
                        JitterBufferDelay = count * (i == 0 ? 2.0 : 18.0),
                        JitterBufferTargetDelay = count * (i == 0 ? 3.0 : 21.0),
                        JitterBufferEmittedCount = (ulong)(count * (i == 0 ? 100 : 300))
                    }
                } };
            var outbound = new RtcStats { OutboundRtp = new() {
                Rtc = new() { Id = "tx", Timestamp = tick * 1000000L },
                Stream = new() { Kind = "audio", Ssrc = source },
                Sent = new() { BytesSent = (ulong)count * 10000 },
                Outbound = new() { RetransmittedBytesSent = (ulong)count * 1500 }
            } };
            return stats.Measure(new(CatRole.Broadcaster, false), new[] {
                new CatRtpStatistics.Report("local", true, tick * Stopwatch.Frequency, new[] { outbound }, extended),
                new CatRtpStatistics.Report("remote", false, tick * Stopwatch.Frequency, received, extended)
            });
        }
        static bool Unknown(CatMediaSample s) => s is
            { RxNackCount: null, EmittedSamples: null, TxRetransmitKbps: null, JitterBufferMs: null, JitterTargetMs: null };
        Require(Unknown(Read(1, 41, 1)), "first sample is a baseline");
        Require(Read(2, 41, 2) is { RxNackCount: 3, TxRetransmitKbps: 12, EmittedSamples: 400, ConcealedSamples: 4,
            JitterBufferMs: 50, JitterTargetMs: 60 }, "weighted delay and payload deltas");
        Require(Unknown(Read(3, 51, 3)) && Unknown(Read(4, 51, 1)), "replaced source and counter reset");
        Require(Read(5, 51, 1) is { RxNackCount: 0, TxRetransmitKbps: 0, EmittedSamples: 0, ConcealedSamples: 0,
            JitterBufferMs: null, JitterTargetMs: null }, "measured zero vs no emitted samples");
        Require(Unknown(Read(6, 51, 2, false)) && Unknown(Read(7, 51, 3)), "runtime missing metrics");
        Console.WriteLine("PASS measured delay, target, receiver NACK and uplink retransmission counters");
    }
}
