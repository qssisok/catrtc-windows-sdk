// CatAudioDeviceManager.cs
// 按 kb/05-clients-ios-android-windows.md 第三节实现 Windows WASAPI (Shared/Exclusive) 与专业外置声卡 ASIO 双驱动采集渲染泵。

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Keke.CatRTC.Net.Audio;

public delegate void RealtimeAudioDuplexCallback(ReadOnlySpan<float> capturedMic48KStereo, Span<float> playout48KStereo);

public sealed class CatAudioDeviceManager : IDisposable
{
    private readonly object _gate = new();
    private readonly float[] _micRing = new float[CatDualBusMixer.SampleRate * CatDualBusMixer.Channels];
    private int _micWritePos;
    private int _micReadPos;
    private int _micAvail;

    private WasapiCapture? _wasapiCapture;
    private WasapiOut? _wasapiOut;
    private AsioOut? _asioOut;

    public IReadOnlyList<CatAudioDeviceInfo> EnumerateInputDevices()
    {
        var list = new List<CatAudioDeviceInfo>();

        // 1. 枚举专业机架声卡 ASIO 驱动 (< 8ms 内核直通)
        try
        {
            foreach (string asioName in AsioOut.GetDriverNames())
            {
                list.Add(new CatAudioDeviceInfo(
                    DeviceId: $"asio:{asioName}",
                    FriendlyName: $"[ASIO 专业声卡] {asioName}",
                    DriverType: WindowsAudioDriverType.Asio,
                    Channels: 2,
                    SampleRate: 48_000));
            }
        }
        catch { /* 无 ASIO 驱动时安全忽略 */ }

        // 2. 枚举标准 USB 声卡 / 虚拟声卡内录口 / 耳机麦克风 WASAPI 端点
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (MMDevice dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                int ch = dev.AudioClient?.MixFormat?.Channels ?? 2;
                int rate = dev.AudioClient?.MixFormat?.SampleRate ?? 48_000;
                list.Add(new CatAudioDeviceInfo(
                    DeviceId: dev.ID,
                    FriendlyName: dev.FriendlyName,
                    DriverType: WindowsAudioDriverType.WasapiShared,
                    Channels: ch,
                    SampleRate: rate));
            }
        }
        catch { /* ignore headless CI */ }

        return list;
    }

    public IReadOnlyList<CatAudioDeviceInfo> EnumerateOutputDevices()
    {
        var list = new List<CatAudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (MMDevice dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                int ch = dev.AudioClient?.MixFormat?.Channels ?? 2;
                int rate = dev.AudioClient?.MixFormat?.SampleRate ?? 48_000;
                list.Add(new CatAudioDeviceInfo(
                    DeviceId: dev.ID,
                    FriendlyName: dev.FriendlyName,
                    DriverType: WindowsAudioDriverType.WasapiShared,
                    Channels: ch,
                    SampleRate: rate));
            }
        }
        catch { /* ignore */ }
        return list;
    }

    /// <summary>
    /// 启动真实 WASAPI (共享/独占 10ms) 或 ASIO 专业声卡全双工采集渲染流。
    /// </summary>
    public bool StartDuplexHardwareStream(
        string? inputDeviceId,
        WindowsAudioDriverType driverType,
        string? outputDeviceId,
        RealtimeAudioDuplexCallback duplexCallback)
    {
        StopDuplexHardwareStream();

        try
        {
            if (driverType == WindowsAudioDriverType.Asio &&
                !string.IsNullOrEmpty(inputDeviceId) &&
                inputDeviceId.StartsWith("asio:", StringComparison.OrdinalIgnoreCase))
            {
                string asioDriverName = inputDeviceId["asio:".Length..];
                _asioOut = new AsioOut(asioDriverName);
                var playProvider = new CallbackSampleProvider(this, duplexCallback);
                _asioOut.InitRecordAndPlayback(new SampleToWaveProvider(playProvider), 2, CatDualBusMixer.SampleRate);
                _asioOut.AudioAvailable += OnAsioAudioAvailable;
                _asioOut.Play();
                return true;
            }

            using var enumerator = new MMDeviceEnumerator();
            MMDevice captureDev = !string.IsNullOrEmpty(inputDeviceId)
                ? enumerator.GetDevice(inputDeviceId)
                : enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            MMDevice renderDev = !string.IsNullOrEmpty(outputDeviceId)
                ? enumerator.GetDevice(outputDeviceId)
                : enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            bool exclusive = driverType == WindowsAudioDriverType.WasapiExclusive;
            var shareMode = exclusive ? AudioClientShareMode.Exclusive : AudioClientShareMode.Shared;

            _wasapiCapture = new WasapiCapture(captureDev, true, 10)
            {
                ShareMode = shareMode,
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(CatDualBusMixer.SampleRate, CatDualBusMixer.Channels)
            };
            _wasapiCapture.DataAvailable += OnWasapiCaptureData;

            _wasapiOut = new WasapiOut(renderDev, shareMode, true, 10);
            _wasapiOut.Init(new CallbackSampleProvider(this, duplexCallback));

            _wasapiCapture.StartRecording();
            _wasapiOut.Play();
            return true;
        }
        catch
        {
            StopDuplexHardwareStream();
            return false;
        }
    }

    public void StopDuplexHardwareStream()
    {
        try { _asioOut?.Stop(); } catch { }
        if (_asioOut is not null)
        {
            _asioOut.AudioAvailable -= OnAsioAudioAvailable;
            _asioOut.Dispose();
            _asioOut = null;
        }

        try { _wasapiCapture?.StopRecording(); } catch { }
        if (_wasapiCapture is not null)
        {
            _wasapiCapture.DataAvailable -= OnWasapiCaptureData;
            _wasapiCapture.Dispose();
            _wasapiCapture = null;
        }

        try { _wasapiOut?.Stop(); } catch { }
        _wasapiOut?.Dispose();
        _wasapiOut = null;

        lock (_gate)
        {
            _micWritePos = _micReadPos = _micAvail = 0;
        }
    }

    private void OnWasapiCaptureData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;
        ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded));
        PushCapturedFloats(floats);
    }

    private void OnAsioAudioAvailable(object? sender, AsioAudioAvailableEventArgs e)
    {
        int samples = e.SamplesPerBuffer * 2;
        float[] interleaved = new float[samples];
        e.GetAsInterleavedSamples(interleaved);
        PushCapturedFloats(interleaved);
    }

    private void PushCapturedFloats(ReadOnlySpan<float> src)
    {
        lock (_gate)
        {
            for (int i = 0; i < src.Length; i++)
            {
                _micRing[_micWritePos] = src[i];
                _micWritePos = (_micWritePos + 1) % _micRing.Length;
                if (_micAvail < _micRing.Length) _micAvail++;
                else _micReadPos = (_micReadPos + 1) % _micRing.Length;
            }
        }
    }

    internal void PopCapturedFloats(Span<float> dst)
    {
        lock (_gate)
        {
            int n = Math.Min(dst.Length, _micAvail);
            for (int i = 0; i < n; i++)
            {
                dst[i] = _micRing[_micReadPos];
                _micReadPos = (_micReadPos + 1) % _micRing.Length;
            }
            _micAvail -= n;
            if (n < dst.Length) dst[n..].Clear();
        }
    }

    public void Dispose() => StopDuplexHardwareStream();

    private sealed class CallbackSampleProvider : ISampleProvider
    {
        private readonly CatAudioDeviceManager _owner;
        private readonly RealtimeAudioDuplexCallback _cb;
        private readonly float[] _cap10Ms = new float[CatDualBusMixer.FloatsPer10MsStereo];
        private readonly float[] _play10Ms = new float[CatDualBusMixer.FloatsPer10MsStereo];
        private int _playOffset = CatDualBusMixer.FloatsPer10MsStereo;

        public WaveFormat WaveFormat { get; } =
            WaveFormat.CreateIeeeFloatWaveFormat(CatDualBusMixer.SampleRate, CatDualBusMixer.Channels);

        public CallbackSampleProvider(CatAudioDeviceManager owner, RealtimeAudioDuplexCallback cb)
        {
            _owner = owner;
            _cb = cb;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int written = 0;
            while (written < count)
            {
                if (_playOffset >= _play10Ms.Length)
                {
                    _owner.PopCapturedFloats(_cap10Ms);
                    _cb(_cap10Ms, _play10Ms);
                    _playOffset = 0;
                }
                int chunk = Math.Min(count - written, _play10Ms.Length - _playOffset);
                Array.Copy(_play10Ms, _playOffset, buffer, offset + written, chunk);
                _playOffset += chunk;
                written += chunk;
            }
            return written;
        }
    }
}
