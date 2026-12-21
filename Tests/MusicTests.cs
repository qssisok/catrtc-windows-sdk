using System;
using System.IO;
using System.Linq;
using Keke.CatRTC.Net.Audio;
using NAudio.Wave;

namespace Keke.CatRTC.Net.Tests;

internal static class MusicTests
{
    internal static string TestSong(int rate = 48000, int channels = 2)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".wav");
        using var wave = new WaveFileWriter(path, new WaveFormat(rate, 16, channels));
        var pcm = new short[rate * channels];
        for (int i = 0; i < rate; ++i)
        {
            pcm[channels * i] = (short)(8200 * Math.Sin(Math.Tau * 700 * i / rate));
            if (channels > 1) pcm[channels * i + 1] = (short)(8200 * Math.Sin(Math.Tau * 1900 * i / rate));
        }
        wave.WriteSamples(pcm, 0, pcm.Length);
        return path;
    }

    internal static void Run()
    {
        static void Check(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException("Music check failed: " + detail);
        }

        string path = TestSong(44100, 1);
        try
        {
            var decoded = RoomMusic.Load(path);
            Check(decoded.Length is >= 95000 and <= 96000 && decoded[5678] == decoded[5679] &&
                  decoded.Any(x => x > 5000), "resample mono WAV");
        }
        finally { File.Delete(path); }

        var music = new RoomMusic();
        music.Gain(local: 0, publish: 50);
        var pcm = Enumerable.Range(0, 4800).Select(i => (short)(i % 2 == 0 ? 5000 : -7000)).ToArray();
        var local = new int[960];
        var voice = new short[480];
        var tx = new short[960];
        var sample = new CatMediaSample(CatRole.Broadcaster, false);
        long obsolete = music.BeginLoad();
        music.Stop();
        Check(!music.Start(pcm, 2, obsolete), "stop must invalidate pending load");
        Check(music.Start(pcm, 2, music.BeginLoad()), "start");
        music.MuteVoice(true);
        Array.Fill(voice, (short)3000);
        Check(music.Render(local, 2, false, true) == 0 && local.All(x => x == 0), "local silence");
        Check(music.Mix(voice, music.VoiceEpoch, tx) && tx[0] == 2500 && tx[1] == -3500,
            "independent stereo and voice mute");
        Check(music.Sample(sample) is { TxChannels: null, BgmPublishing: false }, "no premature tx report");
        music.Accepted(2, true);
        Check(music.Sample(sample) is { BgmState: "playing", BgmPositionMs: 10, BgmLocalVolume: 0,
            BgmPublishVolume: 50, BgmPlaying: true, BgmPublishing: true, TxChannels: 2, Muted: true,
            AudioLevel: null }, "accepted sample");
        music.Pause(true);
        music.Render(local, 2, false, true);
        Check(music.Position == 10 && !music.Mix(voice, music.VoiceEpoch, tx) && tx.All(x => x == 0),
            "pause flush");
        music.Seek(40);
        music.Gain(local: 25, publish: 0);
        music.Pause(false);
        music.Render(local, 2, false, true);
        Check(music.Position == 0 && local[0] == 1250 && local[1] == -1750 &&
              !music.Mix(voice, music.VoiceEpoch, tx) && tx.All(x => x == 0), "seek, loop, publish silence");
        music.Render(new int[4800], 2, false, true);
        Check(music.Sample(sample) is { BgmState: "stopped", BgmPlaying: false }, "loop termination");

        music.MuteVoice(false);
        Check(!music.Monitor(true, false) && music.Monitor(true, true), "headset guard");
        Array.Fill(voice, (short)1200);
        music.Mix(voice, music.VoiceEpoch, tx);
        Array.Clear(local);
        music.Render(local, 2, true, true);
        Check(local.All(x => x == 600) && tx.All(x => x == 1200) &&
              music.Sample(sample).EarMonitoring == true, "local monitor only");
        music.Mix(voice, music.VoiceEpoch, tx);
        Array.Clear(local);
        music.Render(local, 2, false, true);
        Check(local.All(x => x == 0) && music.Sample(sample).EarMonitoring == false, "route safety");
        int epoch = music.VoiceEpoch;
        music.Effects(reverb: CatReverb.Hall);
        for (int i = 0; i < 10; ++i) music.Mix(voice, epoch, tx);
        music.MuteVoice(true);
        music.MuteVoice(false);
        music.Mix(voice, epoch, tx);
        Check(tx.All(x => x == 0), "discard pre-mute voice");
        for (int i = 0; i < 10; ++i)
        {
            music.Mix(voice, music.VoiceEpoch, tx);
            Check(tx.All(x => x == 0), "reverb tail cleared");
        }

        foreach (var preset in new[] { CatVoiceEffect.Bright, CatVoiceEffect.Deep })
        {
            var dsp = new RoomVoiceEffects();
            var tone = Enumerable.Range(0, 48000).Select(i => (short)(6000 * Math.Sin(i * Math.Tau / 96))).ToArray();
            dsp.Process(tone, preset, CatReverb.Off);
            int crossings = Enumerable.Range(1, tone.Length - 1).Count(i => tone[i] >= 0 && tone[i - 1] < 0);
            Check(preset == CatVoiceEffect.Bright ? crossings > 550 : crossings < 460 && crossings > 350,
                $"pitch {preset} crossings={crossings}");
        }

        foreach (var preset in new[] { CatReverb.Room, CatReverb.Hall })
        {
            var dsp = new RoomVoiceEffects();
            var impulse = new short[4800];
            impulse[0] = 16000;
            dsp.Process(impulse, CatVoiceEffect.Original, preset);
            Check(impulse.Skip(1400).Any(x => x > 1000), "audible reflections");
        }
        Console.WriteLine("PASS WAV, loops, stereo gains, mute isolation, safe monitor, pitch and reverb");
    }
}
