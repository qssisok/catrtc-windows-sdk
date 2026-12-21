using System;
using System.Runtime.InteropServices;
using Keke.CatRTC.Net.Audio;

namespace Keke.CatRTC.Net.Tests;

/// <summary>Deterministic acoustic path, passing through the production mixer and WebRTC APM.</summary>
internal static class EchoCancellationTests
{
    private const int Frame = 480;

    public static void Run()
    {
        if (!RoomEchoCanceller.ShouldEnable(CatAudioProfile.MusicStereo, "speaker") ||
            !RoomEchoCanceller.ShouldEnable(CatAudioProfile.VoiceChat, "display") ||
            RoomEchoCanceller.ShouldEnable(CatAudioProfile.MusicStereo, "headphones") ||
            RoomEchoCanceller.ShouldEnable(CatAudioProfile.StudioDirect, "speaker"))
            throw new InvalidOperationException("Incorrect speaker/isolated route AEC policy.");

        CheckReferenceLifecycle();
        CheckNoiseAndSpeech();
        CheckPath(30);
        CheckPath(57, reflection: true);
        CheckPath(90);
        CheckPath(57, reflection: true, channels: 2);
    }

    private static void CheckNoiseAndSpeech()
    {
        if (RoomEchoCanceller.Create(CatAudioProfile.StudioDirect, "speaker", 2) != null)
            throw new InvalidOperationException("Processing must not enter studio direct.");
        using var ns = RoomEchoCanceller.Create(CatAudioProfile.MusicStereo, "headphones", 2)!;
        var mic = new short[Frame];
        var input = new double[Frame * 100];
        var output = new double[input.Length];
        var random = new Random(674);
        double power = 0, remaining = 0, phase = 0;
        for (int tick = 0; tick < 450; ++tick)
        {
            for (int i = 0; i < Frame; ++i)
            {
                phase += Math.Tau * (196 + 32 * Math.Sin(.06 * tick)) / 48000;
                double voice = tick < 300 ? 0 : (Math.Sin(phase) + .6 * Math.Sin(5 * phase) +
                    .35 * Math.Sin(13 * phase)) * (3600 + 1900 * Math.Sin(tick * .2));
                mic[i] = (short)(voice + 760 * (2 * random.NextDouble() - 1));
                if (tick >= 150 && tick < 300) power += mic[i] * mic[i];
                if (tick >= 350) input[(tick - 350) * Frame + i] = voice;
            }
            ns.ProcessCapture(mic);
            for (int i = 0; i < Frame; ++i)
            {
                if (tick >= 150 && tick < 300) remaining += mic[i] * mic[i];
                if (tick >= 350) output[(tick - 350) * Frame + i] = mic[i];
            }
        }
        double attenuation = 10 * Math.Log10(power / Math.Max(1, remaining));
        var fidelity = Fidelity(input, output);
        Console.WriteLine($"NS steady-noise={attenuation:F1}dB voice-gain={fidelity.Gain:F2}dB r={fidelity.Correlation:F3}");
        if (ns.Active || !ns.SuppressionActive || attenuation < 5 || Math.Abs(fidelity.Gain) > 3 ||
            fidelity.Correlation < .8) throw new InvalidOperationException("Noise or near speech check failed.");
    }

    private static void CheckReferenceLifecycle()
    {
        using var aec = new RoomEchoCanceller();
        var mixer = new CatRoomAudio.RoomPlayout { Echo = aec };
        var empty = new byte[Frame * 2];
        var mic = new short[Frame];
        aec.ProcessCapture(mic);
        if (aec.Active) throw new InvalidOperationException("Missing render reference reported as active");
        mixer.Read(empty, 0, empty.Length);
        aec.ProcessCapture(mic);
        if (!aec.Active) throw new InvalidOperationException("Underrun padding skipped the render reference");
        for (int i = 0; i < 15; ++i) aec.ProcessCapture(mic);
        if (aec.Active) throw new InvalidOperationException("Stale render reference reported as active");
        Array.Fill(mic, (short)1000);
        mixer.Push("remote", mic);
        mixer.Mute(true);
        mixer.Read(empty, 0, empty.Length);
        aec.ProcessCapture(mic);
        if (!aec.Active || empty.AsSpan().IndexOfAnyExcept((byte)0) >= 0)
            throw new InvalidOperationException("Remote mute must feed a silent reference");
    }

    // Use independent, time-varying broadband signals. Tones alone
    // cannot prove an adaptive filter has identified the acoustic delay.
    private static void CheckPath(int delayMs, bool reflection = false, int channels = 1)
    {
        using var aec = new RoomEchoCanceller(renderChannels: channels);
        var mixer = new CatRoomAudio.RoomPlayout { Echo = aec };
        mixer.Configure(channels, new RoomMusic(), () => false, () => true);
        var far = new short[Frame * channels];
        var speaker = new byte[Frame * channels * 2];
        var playback = MemoryMarshal.Cast<byte, short>(speaker.AsSpan());
        var mic = new short[Frame];
        int extra = reflection ? 13 * 48 : 0;
        var history = new short[48 * delayMs + extra];
        var random = new Random(705);
        double f = 0, n = 0, phase = 0;
        double before = 0, after = 0;
        const int window = 100 * Frame;
        var near = new double[window];
        var speech = new double[window];
        var both = new double[window];
        var mixed = new double[window];
        int pos = 0;
        for (int tick = 0; tick < 1000; tick++)
        {
            // Echo only, double talk, then near end alone.
            double gain = 0.7 + 0.3 * Math.Sin(tick * 0.174);
            for (int i = 0; i < far.Length; i++)
            {
                f = 0.85 * f + 3700 * (2 * random.NextDouble() - 1);
                far[i] = tick < 800 ? (short)(gain * f) : (short)0;
            }
            mixer.Push("a", far);
            // WASAPI is allowed to split frames, including into uneven chunks.
            mixer.Read(speaker, 0, 378 * channels);
            mixer.Read(speaker, 378 * channels, speaker.Length - 378 * channels);
            if (!playback.SequenceEqual(far)) throw new InvalidOperationException("AEC altered remote audio");
            for (int i = 0; i < Frame; i++)
            {
                double echo = history[(pos + extra) % history.Length] * 0.42;
                if (reflection) echo += history[pos] * 0.16;
                history[pos] = channels == 1 ? playback[i] : (short)((playback[i * 2] + playback[i * 2 + 1]) / 2);
                pos = (pos + 1) % history.Length;
                // Swept vocal harmonics plus independent breath noise and a syllabic envelope.
                n = 0.75 * n + 750 * (2 * random.NextDouble() - 1);
                phase += Math.Tau * (178 + 30 * Math.Sin(tick * 0.07)) / 48000;
                double voice = 2600 * Math.Sin(2 * phase) + 4600 * Math.Sin(4 * phase) +
                    2600 * Math.Sin(9 * phase) + 1350 * Math.Sin(16 * phase) + n;
                double local = tick >= 600 ? voice * (0.65 + 0.35 * Math.Sin(tick * 0.197)) : 0;
                mic[i] = (short)(echo + local);
                if (tick >= 400 && tick < 600) before += echo * echo;
                if (tick >= 700 && tick < 800) both[(tick - 700) * Frame + i] = local;
                if (tick >= 900) near[(tick - 900) * Frame + i] = local;
            }
            aec.ProcessCapture(mic);
            for (int i = 0; i < Frame; i++)
            {
                double sample = mic[i];
                if (tick >= 400 && tick < 600) after += sample * sample;
                if (tick >= 700 && tick < 800) mixed[(tick - 700) * Frame + i] = sample;
                if (tick >= 900) speech[(tick - 900) * Frame + i] = sample;
            }
        }
        double erle = 10 * Math.Log10(before / Math.Max(after, 1));
        var solo = Fidelity(near, speech);
        var dual = Fidelity(both, mixed);
        Console.WriteLine($"AEC delay={delayMs}ms channels={channels} reflection={reflection} ERLE={erle:F1}dB solo={solo.Gain:F2}dB r={solo.Correlation:F3} double-talk={dual.Gain:F2}dB r={dual.Correlation:F3} latency={solo.Delay/48.0:F2}ms");
        if (!aec.Active || !double.IsFinite(erle) || erle < 15 ||
            Math.Abs(solo.Gain) > 3 || solo.Correlation < 0.8 ||
            Math.Abs(dual.Gain) > 6 || dual.Correlation < 0.6)
            throw new InvalidOperationException("AEC attenuation or voice preservation failed");
    }

    // Account for processing latency before comparing the input and output waveforms.
    private static (double Gain, double Correlation, int Delay) Fidelity(double[] input, double[] output)
    {
        double xx = 0, yy = 0, best = 0;
        for (int i = 0; i < input.Length; i++)
        {
            xx += input[i] * input[i];
            yy += output[i] * output[i];
        }
        // AEC and spectral suppression each maintain a short analysis window.
        int delay = 0;
        for (int lag = 0; lag < Frame * 2; ++lag)
        {
            double xy = 0;
            for (int i = lag; i < input.Length; ++i) xy += input[i - lag] * output[i];
            if (xy > best) { delay = lag; best = xy; }
        }
        return (10 * Math.Log10(Math.Max(1, yy) / xx), best / Math.Sqrt(Math.Max(1, xx * yy)), delay);
    }
}
