using Keke.CatRTC.Net.Tests;
using LiveKit.Rtc;

System.Console.WriteLine($"Native RTP control={Keke.CatRTC.Net.Audio.RoomNativeAudio.Available}");
if (System.Environment.GetEnvironmentVariable("CATRTC_REQUIRE_ADAPTIVE") == "1" &&
    (!Keke.CatRTC.Net.Audio.RoomNativeAudio.Available || !Keke.CatRTC.Net.Audio.RoomNativeAudio.HasExtendedStats))
    throw new System.InvalidOperationException("Adaptive RTP extension unavailable");
using var source = new AudioSource(48000, 1, 60);
using var track = source.CreateTrack("self-check");
await CatRtcNetSpecTests.RunAllSelfChecksAsync();
System.Console.WriteLine("CatRTC Windows self-checks passed");
if (System.Array.IndexOf(args, "--room-smoke") >= 0)
    await RoomSmoke.RunAsync();
