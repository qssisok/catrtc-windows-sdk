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
            !RoomEchoCanceller.ShouldEnable(CatAudioProfile.StudioDirect, "speaker"))
            throw new InvalidOperationException("Incorrect speaker/isolated route AEC policy.");

        CheckReferenceLifecycle();
        CheckNoiseAndSpeech();
        CheckPath(30);
        CheckPath(57, reflection: true);
        CheckPath(90);
        CheckPath(57, reflection: true, channels: 2);
        CheckPath(57, reflection: true, channels: 2, inverted: true);
        CheckPath(38, reflection: true, channels: 2, changing: true);
        CheckReferenceFold();
        CheckResidualGuard();
        CheckDoubleTalkProtection();
        CheckResidualGuard(true);
        CheckDoubleTalkProtection(true);
        CheckLoudRender(0, true);
        CheckLoudRender(.3, false);
        CheckLoudRender(.06, false);
        CheckLoudRender(.06, true);
    }

    private static void CheckNoiseAndSpeech()
    {
        if (new CapturePreferences().Resolve(CatAudioProfile.StudioDirect, "line", "headphones", false).Create(2) != null)
            throw new InvalidOperationException("Verified direct capture must bypass processing.");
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
        bool? neural = ns.TakeNeuralStatus();
        if (neural == null || ns.TakeNeuralStatus() != null ||
            (Environment.GetEnvironmentVariable("CATRTC_REQUIRE_ADAPTIVE") == "1" && neural != true))
            throw new InvalidOperationException("Neural suppression status or sampling interval incorrect.");
        double attenuation = 10 * Math.Log10(power / Math.Max(1, remaining));
        var fidelity = Fidelity(input, output);
        Console.WriteLine($"NS neural={neural} steady-noise={attenuation:F1}dB voice-gain={fidelity.Gain:F2}dB r={fidelity.Correlation:F3}");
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
    private static void CheckPath(int delayMs, bool reflection = false, int channels = 1, bool changing = false, bool inverted = false)
    {
        using var aec = new RoomEchoCanceller(renderChannels: channels);
        var mixer = new CatRoomAudio.RoomPlayout { Echo = aec };
        mixer.Configure(channels, new RoomMusic(), () => false, () => true);
        var far = new short[Frame * channels];
        var speaker = new byte[Frame * channels * 2];
        var playback = MemoryMarshal.Cast<byte, short>(speaker.AsSpan());
        var mic = new short[Frame];
        int extra = reflection ? 13 * 48 : 0;
        var history = new short[changing ? 160 * 48 : 48 * delayMs + extra];
        double transitionIn = 0, transitionOut = 0;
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
            if (inverted)
                for (int i = 0; i < Frame; ++i) far[2 * i + 1] = (short)-far[2 * i];
            mixer.Push("a", far);
            // WASAPI is allowed to split frames, including into uneven chunks.
            mixer.Read(speaker, 0, 378 * channels);
            mixer.Read(speaker, 378 * channels, speaker.Length - 378 * channels);
            if (!playback.SequenceEqual(far)) throw new InvalidOperationException("AEC altered remote audio");
            for (int i = 0; i < Frame; i++)
            {
                double echo = history[(pos + extra) % history.Length] * 0.42;
                if (reflection) echo += history[pos] * 0.16;
                if (changing)
                {
                    // Move the speaker once during far-only speech and again during double talk.
                    int path = tick < 360 ? delayMs : tick < 710 ? 83 : 47;
                    int direct = pos + history.Length - 48 * path;
                    echo = history[direct % history.Length] * .39
                         + history[(direct - 13 * 48) % history.Length] * .17
                         - history[(direct - 28 * 48) % history.Length] * .11
                         + history[(direct - 61 * 48) % history.Length] * .08;
                    if (tick >= 360 && tick < 400) transitionIn += echo * echo;
                }
                history[pos] = channels == 1 ? playback[i] : inverted ? playback[2 * i] : (short)((playback[i * 2] + playback[i * 2 + 1]) / 2);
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
                if (changing && tick >= 360 && tick < 400) transitionOut += sample * sample;
                if (tick >= 400 && tick < 600) after += sample * sample;
                if (tick >= 700 && tick < 800) mixed[(tick - 700) * Frame + i] = sample;
                if (tick >= 900) speech[(tick - 900) * Frame + i] = sample;
            }
        }
        if (changing)
        {
            double transition = 10 * Math.Log10(transitionIn / Math.Max(1, transitionOut));
            Console.WriteLine($"AEC moving 38/83/47ms, reflections 13/28/61ms, first 400ms ERLE={transition:F1}dB");
            if (!double.IsFinite(transition) || transition < 8) throw new InvalidOperationException("Path switch");
        }
        double erle = 10 * Math.Log10(before / Math.Max(after, 1));
        var solo = Fidelity(near, speech);
        var dual = Fidelity(both, mixed);
        Console.WriteLine($"AEC delay={delayMs}ms channels={channels} reflection={reflection} inverted={inverted} ERLE={erle:F1}dB solo={solo.Gain:F2}dB r={solo.Correlation:F3} double-talk={dual.Gain:F2}dB r={dual.Correlation:F3} latency={solo.Delay/48.0:F2}ms");
        if (!aec.Active || !double.IsFinite(erle) || erle < 15 ||
            Math.Abs(solo.Gain) > 3 || solo.Correlation < 0.8 ||
            Math.Abs(dual.Gain) > 6 || dual.Correlation < 0.6)
            throw new InvalidOperationException("AEC attenuation or voice preservation failed");
    }

    private static void Reference(short[] left, bool inverted, Span<float> mono)
    {
        if (!inverted)
        {
            RoomEchoCanceller.FoldReference(left, 1, mono);
            return;
        }
        Span<short> stereo = stackalloc short[Frame * 2];
        for (int i = 0; i < Frame; ++i)
        {
            stereo[2 * i] = left[i];
            stereo[2 * i + 1] = (short)-left[i];
        }
        RoomEchoCanceller.FoldReference(stereo, 2, mono);
    }

    private static void CheckReferenceFold()
    {
        Span<short> play = stackalloc short[Frame * 2];
        Span<float> mono = stackalloc float[Frame];
        foreach (var (left, right, expected) in new[] {
            (-32768, -32768, -32768f), (32767, -32768, 32767f), (0, 0, 0f),
            (10000, -8800, 10000f), (0, 3001, 1500.5f), (400, 100, 250f) })
        {
            for (int i = 0; i < Frame; ++i)
            {
                play[2 * i] = (short)left;
                play[2 * i + 1] = (short)right;
            }
            RoomEchoCanceller.FoldReference(play, 2, mono);
            foreach (float value in mono)
                if (value != expected) throw new InvalidOperationException("Incorrect echo reference fold");
        }
    }

    // Exercise the post-filter directly to distinguish its effect from the WebRTC AEC.
    private static void CheckResidualGuard(bool inverted = false)
    {
        var guard = new RoomResidualEcho();
        var mono = new float[Frame];
        var rng = new Random(12);
        var render = new short[Frame];
        var mic = new short[Frame];
        var history = new short[Frame * 12];
        double echoIn = 0, echoOut = 0, voiceIn = 0, voiceOut = 0;
        for (int tick = 0; tick < 300; tick++)
        {
            int page = tick % 12;
            int delay = tick < 100 ? 3 : 8;
            for (int i = 0; i < Frame; i++)
            {
                render[i] = history[page * Frame + i] = (short)rng.Next(-4000, 4000);
                mic[i] = (short)(history[(page + 12 - delay) % 12 * Frame + i] * .25 +
                    (tick >= 200 ? rng.Next(-2400, 2400) : 0));
                if (tick is >= 20 and < 200) echoIn += (double)mic[i] * mic[i];
                if (tick >= 200) voiceIn += (double)mic[i] * mic[i];
            }
            Reference(render, inverted, mono);
            guard.Reference(mono);
            guard.Process(mic, true);
            foreach (int value in mic)
            {
                if (tick is >= 20 and < 200) echoOut += value * value;
                if (tick >= 200) voiceOut += value * value;
            }
        }
        double erle = 10 * Math.Log10(echoIn / Math.Max(1, echoOut));
        double loss = 10 * Math.Log10(voiceIn / Math.Max(1, voiceOut));
        Console.WriteLine($"AEC residual inverted={inverted} ERLE={erle:F1}dB double-talk loss={loss:F2}dB");
        if (erle < 8 || Math.Abs(loss) > 1) throw new InvalidOperationException("Residual echo guard");
    }

    // Force a 20 dB double-talk over-suppression in the nonlinear stage, while
    // leaving a path-switching speaker reference and a dry control for comparison.
    private static void CheckDoubleTalkProtection(bool inverted = false)
    {
        var guard = new RoomSpeechGuard();
        var mono = new float[Frame];
        var far = new short[Frame];
        var capture = new short[Frame];
        var output = new short[Frame];
        var delayed = new short[Frame];
        var history = new short[Frame * 18];
        var speech = new short[Frame + Frame / 2];
        var path = new double[speech.Length];
        var delayedPath = new double[Frame];
        var random = new Random(841);
        int head = 0, pos = 0;
        double before = 0, after = 0, reference = 0, product = 0, leaked = 0, farOnly = 0;
        double filtered = 0, phase = 0;
        double outputEcho = 0, nearEcho = 0, echoEnergy = 0;
        for (int tick = 0; tick < 800; ++tick)
        {
            bool speaking = tick is >= 200 and < 600;
            int delay = tick < 250 ? 43 : tick < 450 ? 79 : 54;
            for (int i = 0; i < Frame; i++)
            {
                filtered = .82 * filtered + 4000 * (2 * random.NextDouble() - 1);
                far[i] = tick < 740 ? (short)filtered : (short)0;
                int p = head + history.Length - delay * 48;
                double echo = .44 * history[p % history.Length] + .17 * history[(p - 13 * 48) % history.Length]
                    - .10 * history[(p - 31 * 48) % history.Length];
                history[head] = far[i];
                head = (head + 1) % history.Length;
                phase += Math.Tau * (208 + 45 * Math.Sin(.07 * tick)) / 48000;
                double voice = speaking ? (3600 + 1600 * Math.Sin(.11 * tick)) *
                    (Math.Sin(phase) + .5 * Math.Sin(5 * phase) + .25 * Math.Sin(11 * phase)) : 0;
                capture[i] = (short)(voice + echo);
                delayed[i] = speech[pos];
                delayedPath[i] = path[pos];
                path[pos] = echo;
                output[i] = (short)(speech[pos] * .1);
                if (tick is >= 210 and < 600)
                {
                    reference += (double)speech[pos] * speech[pos];
                    before += (double)output[i] * output[i];
                }
                speech[pos] = (short)voice;
                pos = (pos + 1) % speech.Length;
            }
            Reference(far, inverted, mono);
            guard.Reference(mono);
            guard.Capture(capture, true);
            guard.Protect(output);
            for (int i = 0; i < Frame; ++i)
            {
                if (tick is >= 210 and < 600)
                {
                    after += (double)output[i] * output[i];
                    // The 15 ms dry reference is the voice one and a half blocks before this block.
                    product += (double)output[i] * delayed[i];
                    outputEcho += output[i] * delayedPath[i];
                    nearEcho += delayed[i] * delayedPath[i];
                    echoEnergy += delayedPath[i] * delayedPath[i];
                }
                if (tick is >= 20 and < 200 or >= 603 and < 740)
                {
                    farOnly += (double)capture[i] * capture[i];
                    leaked += (double)output[i] * output[i];
                }
                if (tick >= 780 && output[i] != 0) throw new InvalidOperationException("Silence leak");
            }
        }
        double db(double v) => 10 * Math.Log10(Math.Max(v, 1) / reference);
        double correlation = product / Math.Sqrt(Math.Max(1, reference * after));
        double erle = 10 * Math.Log10(farOnly / Math.Max(1, leaked));
        // Regress the guarded output onto the known echo after removing its projection
        // onto the independent dry speech. This is a double-talk leakage check, not ERLE.
        double projection = (outputEcho - nearEcho * product / reference)
            / Math.Max(1, echoEnergy - nearEcho * nearEcho / reference);
        double echoGain = 20 * Math.Log10(Math.Max(1e-6, Math.Abs(projection)));
        Console.WriteLine($"AEC speech guard inverted={inverted} injected={db(before):F2}dB protected={db(after):F2}dB " +
            $"r={correlation:F3} echo-projection={echoGain:F2}dB far-only residual energy={leaked:F0}");
        if (db(after) < -5 || db(after) > 2 || correlation < .90 || echoGain > -15 || erle < 30)
            throw new InvalidOperationException("Weak double-talk protection or false near speech");
        Array.Clear(output);
        guard.Capture(capture, false);
        guard.Protect(output);
        if (Array.Exists(output, v => v != 0)) throw new InvalidOperationException("Stale speech leak");
    }

    // A near-full-scale render must not erase a quieter, independent speaker.
    // Probe every second: a whole-call average hides several seconds of silence.
    private static void CheckLoudRender(double echoGain, bool speaking)
    {
        using var aec = new RoomEchoCanceller(renderChannels: 2);
        var render = new short[2 * Frame];
        var mic = new short[Frame];
        var echo = new short[6 * Frame];
        // WebRTC APM takes about 15 ms. The optional neural stage adds 10 ms.
        int latency = Frame * 5 / 2;
        var speech = new short[latency];
        var reflected = new double[speech.Length];
        var dry = new short[Frame];
        var path = new double[Frame];
        var random = new Random(360);
        double phase = 0, breath = 0, xx = 0, yy = 0, xy = 0, rr = 0, yr = 0, xr = 0;
        double worst = double.PositiveInfinity, minCorrelation = 1, maxEcho = -120;
        int lag = 0;
        for (int tick = 0; tick < 800; tick++)
        {
            for (int i = 0; i < Frame; ++i)
            {
                int k = tick * Frame + i;
                phase += Math.Tau * (178 + 30 * Math.Sin(tick * .07)) / 48000;
                breath = .75 * breath + 300 * (2 * random.NextDouble() - 1);
                double local = speaking ? (1300 * Math.Sin(phase) + 1400 * Math.Sin(3 * phase) +
                    1050 * Math.Sin(7 * phase) + 600 * Math.Sin(11 * phase) + breath) *
                    (.8 + .2 * Math.Sin(.197 * tick)) : 0;
                double far = 31456 * Math.Sin(Math.Tau * 300 * k / 48000) +
                    1700 * Math.Sin(Math.Tau * (122 * k / 48000.0 + 8 * Math.Sin(k * .0005))) +
                    900 * (random.NextDouble() * 2 - 1);
                var sample = (short)Math.Clamp(far, short.MinValue, short.MaxValue);
                render[2 * i] = render[2 * i + 1] = sample;
                double reflection = echoGain * echo[k % echo.Length];
                echo[k % echo.Length] = sample;
                mic[i] = (short)(local + reflection);
                dry[i] = (short)local;
                path[i] = reflection;
            }
            aec.Render(render);
            aec.ProcessCapture(mic);
            if (tick == 0 && aec.TakeNeuralStatus() != true) latency -= Frame;
            for (int i = 0; i < Frame; ++i)
            {
                double x = speech[lag], y = mic[i], r = reflected[lag];
                speech[lag] = dry[i];
                reflected[lag] = path[i];
                lag = (lag + 1) % latency;
                xx += x * x; yy += y * y; xy += x * y;
                rr += r * r; yr += y * r; xr += x * r;
            }
            if (tick % 100 != 99) continue;
            double floor = Math.Max(1, xx);
            if (speaking)
            {
                worst = Math.Min(worst, 10 * Math.Log10(Math.Max(1, yy) / floor));
                minCorrelation = Math.Min(minCorrelation, xy / Math.Sqrt(floor * Math.Max(1, yy)));
            }
            if (echoGain > 0)
            {
                // During double talk remove the projection of the echo on the known
                // near voice. In far-only windows count all residual output power.
                double leakage = speaking
                    ? Math.Abs(yr - xr * xy / floor) / Math.Max(1, rr - xr * xr / floor)
                    : Math.Sqrt(yy / Math.Max(1, rr));
                maxEcho = Math.Max(maxEcho, 20 * Math.Log10(Math.Max(1e-6, leakage)));
            }
            xx = yy = xy = rr = yr = xr = 0;
        }
        string near = speaking ? $" worst-gain={worst:F2}dB min-r={minCorrelation:F3}" : "";
        string leak = echoGain > 0 ? $" max-echo={maxEcho:F2}dB" : "";
        Console.WriteLine($"AEC loud render near={speaking} reflection={echoGain:F2}{near}{leak}");
        if (!aec.Active || speaking && (worst < (echoGain == 0 ? -6 : -9) || minCorrelation < .5) ||
            echoGain > 0 && maxEcho > -18)
            throw new InvalidOperationException("Loud speaker suppressed near voice or leaked echo.");
    }

    // Account for processing latency before comparing the input and output waveforms.
    private static (double Gain, double Correlation, int Delay) Fidelity(double[] input, double[] output)
    {
        double xx = 0, yy = 0, best = 0;
        // Allow the 10 ms RNNoise lookahead in addition to AEC and spectral suppression.
        int delay = 0;
        for (int lag = 0; lag < Frame * 3; ++lag)
        {
            double xy = 0;
            for (int i = lag; i < input.Length; ++i) xy += input[i - lag] * output[i];
            if (xy > best) { delay = lag; best = xy; }
        }
        // Normalize on the same overlap used for the cross-correlation. Prefix and
        // suffix belong to different windows when the algorithm has non-zero latency.
        for (int i = delay; i < input.Length; ++i)
        {
            xx += input[i - delay] * input[i - delay];
            yy += output[i] * output[i];
        }
        return (10 * Math.Log10(Math.Max(1, yy) / xx), best / Math.Sqrt(Math.Max(1, xx * yy)), delay);
    }
}
