// CatBgmAndEffectMixer.cs
// 基于 NAudio (AudioFileReader + WdlResamplingSampleProvider) 的真实伴奏流式解码器与多路小游戏本地音效池 (48kHz 2ch Float32)。

using System;
using System.Collections.Generic;
using System.IO;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Keke.CatRTC.Net.Audio;

public sealed class CatBgmAndEffectMixer : IDisposable
{
    private sealed class EffectSlot
    {
        public required float[] Samples48KStereo;
        public int Cursor;
        public int RemainingLoops; // -1 infinite
        public int VolumePercent;
    }

    private readonly object _bgmLock = new();
    private readonly object _sfxLock = new();
    private readonly Dictionary<string, EffectSlot> _effects = new();

    private AudioFileReader? _bgmReader;
    private ISampleProvider? _bgmResampled48KStereo;
    private float[] _bgmReadScratch = new float[CatDualBusMixer.FloatsPer10MsStereo];
    private int _bgmRemainingLoops;
    private volatile bool _bgmPaused;

    public int StartBgm(string filePath, int loopCount)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return CatErrorCode.AudioDeviceBusy;
        }

        lock (_bgmLock)
        {
            DisposeBgmLocked();
            try
            {
                _bgmReader = new AudioFileReader(filePath);
                _bgmResampled48KStereo = To48KStereoProvider(_bgmReader);
                _bgmRemainingLoops = loopCount < 0 ? -1 : Math.Max(0, loopCount - 1);
                _bgmPaused = false;
                return CatErrorCode.Ok;
            }
            catch
            {
                DisposeBgmLocked();
                return CatErrorCode.AudioDeviceBusy;
            }
        }
    }

    public void PauseBgm() => _bgmPaused = true;
    public void ResumeBgm() => _bgmPaused = false;

    public void StopBgm()
    {
        lock (_bgmLock)
        {
            DisposeBgmLocked();
        }
    }

    public int GetBgmPositionMs()
    {
        lock (_bgmLock)
        {
            return _bgmReader is null ? 0 : (int)_bgmReader.CurrentTime.TotalMilliseconds;
        }
    }

    public void SeekBgmPositionMs(int positionMs)
    {
        lock (_bgmLock)
        {
            if (_bgmReader is null) return;
            double clampedMs = Math.Clamp(positionMs, 0.0, Math.Max(0.0, _bgmReader.TotalTime.TotalMilliseconds - 1.0));
            _bgmReader.CurrentTime = TimeSpan.FromMilliseconds(clampedMs);
        }
    }

    public void ReadBgmStereo10Ms(Span<float> destination)
    {
        if (_bgmPaused)
        {
            destination.Clear();
            return;
        }

        lock (_bgmLock)
        {
            if (_bgmReader is null || _bgmResampled48KStereo is null)
            {
                destination.Clear();
                return;
            }

            if (_bgmReadScratch.Length < destination.Length)
            {
                _bgmReadScratch = new float[destination.Length];
            }

            int totalRead = 0;
            while (totalRead < destination.Length)
            {
                int got = _bgmResampled48KStereo.Read(_bgmReadScratch, totalRead, destination.Length - totalRead);
                if (got <= 0)
                {
                    if (_bgmRemainingLoops == -1 || _bgmRemainingLoops > 0)
                    {
                        if (_bgmRemainingLoops > 0) _bgmRemainingLoops--;
                        _bgmReader.Position = 0;
                        continue;
                    }
                    DisposeBgmLocked();
                    break;
                }
                totalRead += got;
            }

            _bgmReadScratch.AsSpan(0, totalRead).CopyTo(destination);
            if (totalRead < destination.Length)
            {
                destination[totalRead..].Clear();
            }
        }
    }

    public bool PlayEffect(string key, string filePath, int loops, int volume)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        float[] decoded;
        try
        {
            using var reader = new AudioFileReader(filePath);
            ISampleProvider provider = To48KStereoProvider(reader);
            var list = new List<float>((int)(reader.TotalTime.TotalSeconds * 48_000 * 2) + 960);
            float[] chunk = new float[4096];
            int n;
            while ((n = provider.Read(chunk, 0, chunk.Length)) > 0)
            {
                for (int i = 0; i < n; i++) list.Add(chunk[i]);
            }
            decoded = list.ToArray();
            if (decoded.Length == 0) return false;
        }
        catch
        {
            return false;
        }

        lock (_sfxLock)
        {
            _effects[key] = new EffectSlot
            {
                Samples48KStereo = decoded,
                Cursor = 0,
                RemainingLoops = loops < 0 ? -1 : Math.Max(0, loops - 1),
                VolumePercent = Math.Clamp(volume, 0, 100)
            };
        }
        return true;
    }

    public void SetEffectVolume(string key, int volume)
    {
        lock (_sfxLock)
        {
            if (_effects.TryGetValue(key, out EffectSlot? slot))
            {
                slot.VolumePercent = Math.Clamp(volume, 0, 100);
            }
        }
    }

    public void StopEffect(string key)
    {
        lock (_sfxLock)
        {
            _effects.Remove(key);
        }
    }

    public void StopAllEffects()
    {
        lock (_sfxLock)
        {
            _effects.Clear();
        }
    }

    public void MixActiveEffectsInto(Span<float> destination)
    {
        destination.Clear();
        lock (_sfxLock)
        {
            if (_effects.Count == 0) return;

            List<string>? completedKeys = null;
            foreach (var kv in _effects)
            {
                EffectSlot slot = kv.Value;
                float gain = slot.VolumePercent / 100f;
                for (int i = 0; i < destination.Length; i++)
                {
                    if (slot.Cursor >= slot.Samples48KStereo.Length)
                    {
                        if (slot.RemainingLoops == -1)
                        {
                            slot.Cursor = 0;
                        }
                        else if (slot.RemainingLoops > 0)
                        {
                            slot.RemainingLoops--;
                            slot.Cursor = 0;
                        }
                        else
                        {
                            completedKeys ??= new List<string>();
                            completedKeys.Add(kv.Key);
                            break;
                        }
                    }
                    destination[i] += slot.Samples48KStereo[slot.Cursor++] * gain;
                }
            }

            if (completedKeys is not null)
            {
                foreach (string k in completedKeys) _effects.Remove(k);
            }
        }
    }

    private static ISampleProvider To48KStereoProvider(ISampleProvider source)
    {
        ISampleProvider current = source;
        if (current.WaveFormat.Channels == 1)
        {
            current = new MonoToStereoSampleProvider(current);
        }
        if (current.WaveFormat.SampleRate != CatDualBusMixer.SampleRate)
        {
            current = new WdlResamplingSampleProvider(current, CatDualBusMixer.SampleRate);
        }
        return current;
    }

    private void DisposeBgmLocked()
    {
        _bgmResampled48KStereo = null;
        _bgmReader?.Dispose();
        _bgmReader = null;
    }

    public void Dispose()
    {
        StopBgm();
        StopAllEffects();
    }
}
