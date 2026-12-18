using Keke.CatRTC.Net.Tests;
using LiveKit.Rtc;

using var source = new AudioSource(48000, 1, 60);
using var track = source.CreateTrack("self-check");
await CatRtcNetSpecTests.RunAllSelfChecksAsync();
System.Console.WriteLine("CatRTC Windows self-checks passed");
if (System.Array.IndexOf(args, "--room-smoke") >= 0)
    await RoomSmoke.RunAsync();
