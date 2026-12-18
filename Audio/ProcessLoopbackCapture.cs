// ProcessLoopbackCapture.cs
// 按 kb/05-clients-ios-android-windows.md 第三节第 2 部分实现 Windows 10 (2004+) / Windows 11 指定音乐软件（网易云/QQ音乐）单进程无回声伴奏内录。
// 核心原理：通过 ActivateAudioInterfaceAsync + AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS (PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE)
// 仅捕获目标播放器 PID 进程树的渲染音频，彻底避免把房间其他麦上队友说话声、微信提示音录回房间产生全房回声！

using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Keke.CatRTC.Net.Audio;

public sealed class ProcessLoopbackCapture : IDisposable
{
    private const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";
    private const uint AudclntStreamflagsLoopback = 0x00020000;
    private const uint AudclntStreamflagsEventcallback = 0x00040000;
    private const uint AudclntStreamflagsAutoconvertpcm = 0x80000000;

    private readonly object _gate = new();
    private readonly float[] _ringBuffer = new float[CatDualBusMixer.SampleRate * CatDualBusMixer.Channels]; // 1s 环形无锁缓冲
    private int _writePos;
    private int _readPos;
    private int _availableFloats;

    private CancellationTokenSource? _cts;
    private Thread? _captureThread;
    private IAudioClient? _audioClient;
    private IAudioCaptureClient? _captureClient;
    private AutoResetEvent? _sampleReadyEvent;

    public uint TargetProcessId { get; private set; }
    public bool IsCapturing { get; private set; }

    public bool Start(uint targetProcessId)
    {
        if (targetProcessId == 0 || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            return false;
        }

        Stop();

        try
        {
            var activationParams = new AudioClientActivationParams
            {
                ActivationType = AudioClientActivationType.ProcessLoopback,
                ProcessLoopbackParams = new AudioClientProcessLoopbackParams
                {
                    TargetProcessId = targetProcessId,
                    ProcessLoopbackMode = ProcessLoopbackMode.IncludeTargetProcessTree
                }
            };

            int size = Marshal.SizeOf<AudioClientActivationParams>();
            IntPtr blobPtr = Marshal.AllocCoTaskMem(size);
            try
            {
                Marshal.StructureToPtr(activationParams, blobPtr, false);
                var propVariant = new PropVariantBlob
                {
                    Vt = 65, // VT_BLOB
                    CbSize = (uint)size,
                    PBlobData = blobPtr
                };

                var handler = new ActivateAudioCompletionHandler();
                Guid iidAudioClient = typeof(IAudioClient).GUID;
                int hr = ActivateAudioInterfaceAsync(
                    VirtualAudioDeviceProcessLoopback,
                    ref iidAudioClient,
                    ref propVariant,
                    handler,
                    out _);

                if (hr < 0 || !handler.Wait(TimeSpan.FromSeconds(3)) || handler.ActivatedAudioClient is null)
                {
                    return false;
                }

                _audioClient = handler.ActivatedAudioClient;
            }
            finally
            {
                Marshal.FreeCoTaskMem(blobPtr);
            }

            // 请求 48,000 Hz / 32-bit IEEE Float / 双声道立体声 (与 CatDualBusMixer 零转换直通)
            var format = WaveFormatExtensible.CreateIeeeFloat48kStereo();
            _sampleReadyEvent = new AutoResetEvent(false);

            int initHr = _audioClient.Initialize(
                0, // AUDCLNT_SHAREMODE_SHARED
                AudclntStreamflagsLoopback | AudclntStreamflagsEventcallback | AudclntStreamflagsAutoconvertpcm,
                200_000, // 20ms hnsBufferDuration
                0,
                ref format,
                IntPtr.Zero);

            if (initHr < 0)
            {
                Stop();
                return false;
            }

            _audioClient.SetEventHandle(_sampleReadyEvent.SafeWaitHandle.DangerousGetHandle());
            Guid iidCapture = typeof(IAudioCaptureClient).GUID;
            if (_audioClient.GetService(ref iidCapture, out object captureObj) < 0)
            {
                Stop();
                return false;
            }
            _captureClient = (IAudioCaptureClient)captureObj;

            if (_audioClient.Start() < 0)
            {
                Stop();
                return false;
            }

            TargetProcessId = targetProcessId;
            IsCapturing = true;
            _cts = new CancellationTokenSource();
            _captureThread = new Thread(() => CapturePump(_cts.Token))
            {
                IsBackground = true,
                Priority = ThreadPriority.Highest,
                Name = $"CatRTC-ProcessLoopback-{targetProcessId}"
            };
            _captureThread.Start();
            return true;
        }
        catch
        {
            Stop();
            return false;
        }
    }

    /// <summary>
    /// 从环形缓冲零拷贝弹出 10ms (960 floats) 立体声伴奏样本供实时混音线程消费。若不足则补静音 0。
    /// </summary>
    public void ReadStereo10Ms(Span<float> destination960)
    {
        lock (_gate)
        {
            int toRead = Math.Min(destination960.Length, _availableFloats);
            for (int i = 0; i < toRead; i++)
            {
                destination960[i] = _ringBuffer[_readPos];
                _readPos = (_readPos + 1) % _ringBuffer.Length;
            }
            _availableFloats -= toRead;
            if (toRead < destination960.Length)
            {
                destination960[toRead..].Clear();
            }
        }
    }

    private unsafe void CapturePump(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _sampleReadyEvent is not null && _captureClient is not null)
        {
            if (!_sampleReadyEvent.WaitOne(20))
            {
                continue;
            }

            while (_captureClient.GetNextPacketSize(out uint packetFrames) >= 0 && packetFrames > 0)
            {
                if (_captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _) < 0)
                {
                    break;
                }

                try
                {
                    int floatCount = (int)(numFrames * CatDualBusMixer.Channels);
                    bool isSilent = (flags & 0x2) != 0; // AUDCLNT_BUFFERFLAGS_SILENT
                    var src = new ReadOnlySpan<float>((void*)dataPtr, floatCount);

                    lock (_gate)
                    {
                        for (int i = 0; i < floatCount; i++)
                        {
                            _ringBuffer[_writePos] = isSilent ? 0f : src[i];
                            _writePos = (_writePos + 1) % _ringBuffer.Length;
                            if (_availableFloats < _ringBuffer.Length)
                            {
                                _availableFloats++;
                            }
                            else
                            {
                                _readPos = (_readPos + 1) % _ringBuffer.Length;
                            }
                        }
                    }
                }
                finally
                {
                    _captureClient.ReleaseBuffer(numFrames);
                }
            }
        }
    }

    public void Stop()
    {
        IsCapturing = false;
        _cts?.Cancel();
        _captureThread?.Join(TimeSpan.FromMilliseconds(300));
        _captureThread = null;
        _cts?.Dispose();
        _cts = null;

        try { _audioClient?.Stop(); } catch { /* ignore */ }
        _captureClient = null;
        _audioClient = null;
        _sampleReadyEvent?.Dispose();
        _sampleReadyEvent = null;

        lock (_gate)
        {
            _writePos = 0;
            _readPos = 0;
            _availableFloats = 0;
        }
    }

    public void Dispose() => Stop();

    #region Win32 WASAPI Process Loopback COM Interop

    private enum AudioClientActivationType : int
    {
        Default = 0,
        ProcessLoopback = 1
    }

    private enum ProcessLoopbackMode : int
    {
        IncludeTargetProcessTree = 0,
        ExcludeTargetProcessTree = 1
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public ProcessLoopbackMode ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public AudioClientActivationType ActivationType;
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariantBlob
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public uint CbSize;
        public IntPtr PBlobData;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatExtensible
    {
        public ushort WFormatTag;
        public ushort NChannels;
        public uint NSamplesPerSec;
        public uint NAvgBytesPerSec;
        public ushort NBlockAlign;
        public ushort WBitsPerSample;
        public ushort CbSize;
        public ushort WValidBitsPerSample;
        public uint DwChannelMask;
        public Guid SubFormat;

        public static WaveFormatExtensible CreateIeeeFloat48kStereo() => new()
        {
            WFormatTag = 0xFFFE, // WAVE_FORMAT_EXTENSIBLE
            NChannels = 2,
            NSamplesPerSec = 48_000,
            WBitsPerSample = 32,
            NBlockAlign = 8,
            NAvgBytesPerSec = 48_000 * 8,
            CbSize = 22,
            WValidBitsPerSample = 32,
            DwChannelMask = 0x3, // SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT
            SubFormat = new Guid("00000003-0000-0010-8000-00aa00389b71") // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
        };
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        ref PropVariantBlob activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IntPtr activationOperation);

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, ref WaveFormatExtensible pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, ref WaveFormatExtensible pFormat, IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    private sealed class ActivateAudioCompletionHandler : IActivateAudioInterfaceCompletionHandler
    {
        private readonly ManualResetEventSlim _done = new(false);
        public IAudioClient? ActivatedAudioClient { get; private set; }

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                activateOperation.GetActivateResult(out int hr, out object unk);
                if (hr >= 0 && unk is IAudioClient client)
                {
                    ActivatedAudioClient = client;
                }
            }
            finally
            {
                _done.Set();
            }
        }

        public bool Wait(TimeSpan timeout) => _done.Wait(timeout);
    }

    #endregion
}
