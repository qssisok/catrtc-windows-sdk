using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Keke.CatRTC.Net.Audio;

/// <summary>One 48 kHz mono RNNoise v0.1 state per capture. Only the capture thread processes frames.</summary>
internal sealed class RoomNeuralSuppressor : SafeHandleZeroOrMinusOneIsInvalid
{
    private const int Frame = RoomEchoCanceller.FrameLength;
    private const string Library = "catrtc_rnnoise";
    private static readonly object Initialization = new();
    private readonly float[] _input = new float[Frame], _output = new float[Frame];
    private readonly short[] _aligned = new short[Frame];
    private float _protection, _dry = .9f;

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rnnoise_create();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void rnnoise_destroy(IntPtr state);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern float rnnoise_process_frame(RoomNeuralSuppressor state, [Out] float[] output, [In] float[] input);

    private RoomNeuralSuppressor() : base(true) => SetHandle(rnnoise_create());

    internal static RoomNeuralSuppressor? TryCreate()
    {
        try
        {
            // v0.1 initializes process-wide FFT tables on the first frame, not at creation.
            lock (Initialization)
            {
                var state = new RoomNeuralSuppressor();
                if (!state.IsInvalid && float.IsFinite(rnnoise_process_frame(state, state._output, state._input)))
                    return state;
                state.Dispose();
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // Keep WebRTC APM active on an unsupported architecture.
        }
        return null;
    }

    internal bool Process(Span<short> samples, bool music = false)
    {
        // RNNoise expects PCM-scale floats and has one frame of overlap-add latency.
        double energy = 0;
        for (int i = 0; i < Frame; ++i)
        {
            _input[i] = samples[i];
            energy += (double)_aligned[i] * _aligned[i];
        }
        float vad = rnnoise_process_frame(this, _output, _input);
        bool valid = float.IsFinite(vad);
        for (int i = 0; valid && i < Frame; ++i) valid = float.IsFinite(_output[i]);
        // Protect voiced onsets and the short gaps between syllables, including double-talk.
        // Strong near-end samples after APM retain most of their original spectrum even if
        // the speech model classifies singing as non-speech.
        float level = Math.Clamp(((float)Math.Sqrt(energy / Frame) - 100) / 450, 0, 1);
        _protection = valid ? Math.Max(_protection * .93f, Math.Max(level, Math.Clamp(vad * 1.6f, 0, 1))) : 1;
        // Continue warming the model and preserve its one-frame latency in music passages.
        float target = music ? 1f : .22f + .68f * _protection;
        for (int i = 0; i < Frame; ++i)
        {
            float dry = _dry + (target - _dry) * (i + 1) / Frame;
            float value = valid ? _aligned[i] * dry + _output[i] * (1 - dry) : _aligned[i];
            _aligned[i] = samples[i];
            samples[i] = (short)Math.Clamp(MathF.Round(value), short.MinValue, short.MaxValue);
        }
        _dry = target;
        return valid;
    }

    protected override bool ReleaseHandle()
    {
        rnnoise_destroy(handle);
        return true;
    }
}
