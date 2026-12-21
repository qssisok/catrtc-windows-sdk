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
}
