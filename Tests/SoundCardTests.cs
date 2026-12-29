using System;
using System.IO;
using System.Linq;
using Keke.CatRTC.Net.Audio;

namespace Keke.CatRTC.Net.Tests;

internal static class SoundCardTests
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Sound card regression: " + reason);
    }

    internal static void Run()
    {
        var prefs = new CapturePreferences();
        const CatAudioProfile studio = CatAudioProfile.StudioDirect;
        Check(prefs.Resolve(studio, "line", "headphones", false) is
            { Direct: true, Aec: false, Ans: false, Agc: false }, "studio line in");
        Check(!prefs.Resolve(studio, "headset_mic", "headphones", true).Direct, "ordinary USB headset");
        Check(prefs.Resolve(CatAudioProfile.VoiceChat, "microphone", "speaker", false).Agc &&
            !prefs.Resolve(CatAudioProfile.MusicStereo, "microphone", "speaker", false).Agc,
            "AGC profile defaults");
        prefs = new("direct", false, false, false);
        Check(prefs.Resolve(studio, "microphone", "headphones", true).Direct, "explicit USB");
        Check(!prefs.Resolve(studio, "microphone", "headphones", false).Direct, "unplug");
        foreach (var route in new[] { "speaker", "display", null })
            Check(prefs.Resolve(studio, "line", route, true) is { Direct: false, Aec: true }, "speaker safeguard");
        prefs = new("processed", false, false, false);
        var policy = prefs.Resolve(studio, "line", "headphones", true);
        Check(policy is { Direct: false, External: true }, "software selection on card");
        using var flat = policy.Create(2)!;
        short[] signal = Tone(370, 5800), input = signal.ToArray();
        flat.ProcessCapture(input);
        Check(signal.SequenceEqual(input) && !flat.Active && !flat.SuppressionActive && !flat.GainActive,
            "all 3A off");
        Check(policy.TakeDiagnostics(true, flat) is { Agc: false, Music: false, Feedback: false },
            "observed frame without detector events");
        var direct = new CapturePreferences("direct", Agc: true).Resolve(studio, "line", "headphones", true);
        Check(direct.TakeDiagnostics(false, null) == null &&
            direct.TakeDiagnostics(true, null) is { Direct: true, Agc: false, Music: null, Feedback: null },
            "direct bypass skips detectors and disables AGC");
        var autoGain = new CapturePreferences("processed", false, false, true)
            .Resolve(studio, "microphone", "headphones", false);
        using var gain = autoGain.Create(1)!;
        Check(autoGain.TakeDiagnostics(false, gain) == null, "no AGC telemetry before capture");
        gain.ProcessCapture(new short[480]);
        Check(autoGain.TakeDiagnostics(true, gain) is { Agc: true, Music: false, Feedback: false },
            "silence preserves AGC enabled status");
        input = Tone(300, 600);
        gain.ProcessCapture(input);
        Check(gain.GainActive && input.Max() > 600, "gain actually changes quiet speech samples");
        for (int i = 0; i < 16; i++)
        {
            input = Tone(300, 1800);
            gain.ProcessCapture(input);
        }
        Check(autoGain.TakeDiagnostics(true, gain) is { Agc: true, Music: true, Feedback: false } &&
            !gain.GainActive && input.SequenceEqual(Tone(300, 1800)), "music holds gain without disabling AGC");
        Check(autoGain.TakeDiagnostics(false, gain) == null, "no stale AGC during capture gap");
        CaptureGuard();
        LocalEffects();
        var engine = new CatRtcEngine();
        Check(engine.SetSoundCardMode("direct") && engine.SetAudio3A(true, true, false) &&
            !engine.SetSoundCardMode("n/a"), "public controls");
        engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Check(!engine.SetSoundCardMode("auto") && !engine.SetAudio3A(true, true, true), "closed engine");
        Console.WriteLine("Sound card policy, 3A, feedback guard and local effects passed");
    }

    private static short[] Tone(int hz, int amplitude) => Enumerable.Range(0, 480)
        .Select(i => (short)(amplitude * Math.Sin(Math.Tau * hz * i / 48000))).ToArray();

    private static void CaptureGuard()
    {
        var guard = new CatCaptureGuard();
        var loud = Tone(2100, 15000);
        var frame = new short[480];
        for (int i = 0; i < 20; ++i)
        {
            loud.CopyTo(frame, 0);
            guard.Process(frame, false);
            Check(loud.SequenceEqual(frame) && !guard.FeedbackSuppressed, "isolated tone changed");
        }
        guard.Reset();
        for (int i = 0; i < 20; ++i)
        {
            loud.CopyTo(frame, 0);
            guard.Process(frame, true);
            if (i < 5) Check(loud.SequenceEqual(frame), "short tone damaged");
        }
        Check(guard.FeedbackSuppressed && !guard.MusicDetected &&
            frame.Max(x => Math.Abs((int)x)) < 200, "persistent feedback was not notched");
        guard.Reset();
        Check(!guard.FeedbackSuppressed && !guard.MusicDetected, "reset after route change");
    }

    private static void LocalEffects()
    {
        var bus = new RoomMusic();
        string path = MusicTests.TestSong();
        try
        {
            Check(bus.PlayEffect("gift", path, -1, 100) && !bus.PlayEffect("bad", path, 0, 100), "WAV playback");
            var mix = new int[960];
            var tx = new short[960];
            Check(bus.Render(mix, 2, false, true) == 960 && mix.Max() > 8000, "local effect output");
            Check(!bus.Mix(new short[480], bus.VoiceEpoch, tx) && tx.All(x => x == 0), "effect leaked to encoder");
            bus.UpdateEffect("gift", 0);
            Array.Clear(mix);
            Check(bus.Render(mix, 2, false, true) == 0 && mix.All(x => x == 0), "effect volume");
            bus.UpdateEffect("gift", null);
            bus.UpdateEffect("gift", 100);
            Check(bus.Render(mix, 2, false, true) == 0, "stopped effect resumed");
            bus.Effects(CatVoiceEffect.Deep, CatReverb.Hall);
            bus.SetDirect(true);
            var voice = Tone(400, 3000);
            var raw = voice.ToArray();
            bus.Mix(voice, bus.VoiceEpoch, tx);
            Check(raw.SequenceEqual(voice), "direct path modified by voice effects");
            bus.MuteVoice(true);
            bus.SetDirect(false);
            Check(bus.VoiceMuted, "route change unmuted the speaker");
        }
        finally { File.Delete(path); }
    }
}
