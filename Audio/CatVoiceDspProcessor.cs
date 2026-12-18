// CatVoiceDspProcessor.cs
// Windows 端麦克风人声 80Hz 二阶巴特沃斯高通滤波 + 包络自适应增益 (StudioDirect 192kbps 声卡直通档 100% 旁路)。

using System;

namespace Keke.CatRTC.Net.Audio;

public sealed class CatVoiceDspProcessor
{
    private readonly float _b0, _b1, _b2, _a1, _a2;
    private float _x1L, _x2L, _y1L, _y2L;
    private float _x1R, _x2R, _y1R, _y2R;
    private float _agcGain = 1.0f;

    public CatVoiceDspProcessor(int sampleRate = 48_000, float cutoffHz = 80.0f)
    {
        float omega = 2.0f * MathF.PI * cutoffHz / sampleRate;
        float cosW = MathF.Cos(omega);
        float alpha = MathF.Sin(omega) / MathF.Sqrt(2.0f);
        float a0 = 1.0f + alpha;

        _b0 = ((1.0f + cosW) * 0.5f) / a0;
        _b1 = -(1.0f + cosW) / a0;
        _b2 = ((1.0f + cosW) * 0.5f) / a0;
        _a1 = (-2.0f * cosW) / a0;
        _a2 = (1.0f - alpha) / a0;
    }

    public void Reset()
    {
        _x1L = _x2L = _y1L = _y2L = 0f;
        _x1R = _x2R = _y1R = _y2R = 0f;
        _agcGain = 1.0f;
    }

    /// <summary>
    /// 原地零 GC 处理麦克风输入双声道帧。StudioDirect 声卡机架直通档保持 Bit-Perfect 零改动透传。
    /// </summary>
    public void ProcessVoiceInPlace(Span<float> stereoVoice, CatAudioProfile profile)
    {
        if (profile == CatAudioProfile.StudioDirect || stereoVoice.IsEmpty)
        {
            return;
        }

        if (profile == CatAudioProfile.VoiceChat)
        {
            for (int i = 0; i + 1 < stereoVoice.Length; i += 2)
            {
                float xl = stereoVoice[i];
                float yl = _b0 * xl + _b1 * _x1L + _b2 * _x2L - _a1 * _y1L - _a2 * _y2L;
                _x2L = _x1L; _x1L = xl; _y2L = _y1L; _y1L = yl;
                stereoVoice[i] = yl;

                float xr = stereoVoice[i + 1];
                float yr = _b0 * xr + _b1 * _x1R + _b2 * _x2R - _a1 * _y1R - _a2 * _y2R;
                _x2R = _x1R; _x1R = xr; _y2R = _y1R; _y1R = yr;
                stereoVoice[i + 1] = yr;
            }
        }

        float sumSq = 0f;
        for (int i = 0; i < stereoVoice.Length; i++)
        {
            sumSq += stereoVoice[i] * stereoVoice[i];
        }
        float rms = MathF.Sqrt(sumSq / stereoVoice.Length);

        if (rms < 0.0025f)
        {
            for (int i = 0; i < stereoVoice.Length; i++) stereoVoice[i] *= 0.25f;
            return;
        }

        if (rms > 0.005f)
        {
            float desired = Math.Clamp(0.22f / rms, 0.4f, 2.6f);
            float coeff = desired < _agcGain ? 0.25f : 0.04f;
            _agcGain += coeff * (desired - _agcGain);
        }
        for (int i = 0; i < stereoVoice.Length; i++)
        {
            stereoVoice[i] *= _agcGain;
        }
    }

    public static int ComputeVolume0To255(ReadOnlySpan<float> stereoFrame)
    {
        if (stereoFrame.IsEmpty) return 0;
        double sumSq = 0;
        for (int i = 0; i < stereoFrame.Length; i++)
        {
            sumSq += (double)stereoFrame[i] * stereoFrame[i];
        }
        double rms = Math.Sqrt(sumSq / stereoFrame.Length);
        if (rms < 1e-5) return 0;
        double db = Math.Clamp(20.0 * Math.Log10(rms), -60.0, 0.0);
        return Math.Clamp((int)(((db + 60.0) / 60.0) * 255.0), 0, 255);
    }
}
