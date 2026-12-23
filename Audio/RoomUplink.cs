using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LiveKit.Rtc;

namespace Keke.CatRTC.Net.Audio;

/// <summary>One hysteresis controller per publication. No media thread waits on a rate update.</summary>
internal sealed class RoomUplink(CatAudioProfile profile)
{
    private int _tier, _warnings, _healthy, _lastPressure;
    private bool _protecting;
    public static int Ceiling(CatAudioProfile value) => value switch
    {
        CatAudioProfile.VoiceChat => 48,
        CatAudioProfile.StudioDirect => 192,
        _ => 128
    };

    internal int Target => Ceiling(profile) * (4 - _tier) / 4;
    internal string? Observe(double? loss, int? rtt, double? sent = null, double? retried = null, int? senderIceRtt = null)
    {
        if (loss is not (>= 0 and <= 100)) loss = null;
        if (rtt is not (>= 0 and < 3600000)) rtt = null;
        bool feedback = loss.HasValue || rtt.HasValue;
        // BytesSent includes retransmissions. The local sender sees the cost of
        // successful repairs even if the receiver reports zero residual loss.
        double? share = sent is >= 16 and < double.PositiveInfinity && retried >= 0 && retried <= sent
            ? retried / sent : null;
        int pressure = share >= 0.25 ? 2 : share >= 0.18 ? 1 : 0;
        bool emergency = share >= .40 || (sent is > 0 and < double.PositiveInfinity && senderIceRtt is >= 500 and < 3600000);
        int limit = emergency ? 2 : Math.Min(pressure, _lastPressure);
        _lastPressure = pressure;
        if (!emergency && !feedback && !share.HasValue) return null;
        if (limit != 0) _protecting = true;

        // Moderate repair pressure requires two fresh windows, extreme pressure acts immediately.
        // RTCP has its own cadence and can still request an immediate downshift.
        if (loss >= 10 || rtt >= 500)
        {
            limit = 2;
            _warnings = 0;
        }
        else if (loss >= 3 || rtt >= 250)
        {
            if (++_warnings >= 2)
            {
                limit = Math.Max(1, limit);
                _warnings = 0;
            }
        }
        else if (feedback) _warnings = 0;

        if (limit != 0 || loss >= 3 || rtt >= 250 || (_protecting && share >= 0.08))
        {
            _tier = Math.Max(_tier, limit);
            _healthy = 0;
        }
        else if (loss.HasValue && ++_healthy >= 6)
        {
            _tier = Math.Max(0, _tier - 1);
            if (_tier == 0) _protecting = false;
            _healthy = 0;
        }
        return _tier switch { 2 => "poor", 1 => "strained", _ => "good" };
    }

    public CatMediaSample Apply(CatMediaSample sample, string sid)
    {
        string? state = Observe(sample.TxLossPct, sample.UplinkRttMs, sample.TxKbps, sample.TxRetransmitKbps, sample.UplinkIceRttMs);
        // Never report a recommendation as applied. A reconnect can create a new native sender.
        int? actual = RoomNativeAudio.Bitrate(sid);
        if (state != null && actual.HasValue && actual != Target)
            actual = RoomNativeAudio.Bitrate(sid, Target) ?? RoomNativeAudio.Bitrate(sid);
        return sample with { NetworkState = state, TxTargetKbps = actual };
    }
}

internal static class RoomNativeAudio
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint AudioRate(byte[] sid, nuint length, uint limitBps);
    private static AudioRate? _rate, _jitter;
    internal static bool HasExtendedStats => _jitter != null;
    internal static bool SetJitterMinimum(string sid, int milliseconds)
    {
        if (_jitter is not { } update || string.IsNullOrEmpty(sid) || milliseconds is < 0 or > 200) return false;
        byte[] key = Encoding.UTF8.GetBytes(sid);
        return update(key, (nuint)key.Length, (uint)milliseconds) == 1;
    }

    internal static bool Available => _rate != null;

    // The extended runtime has a distinct name. Route all calls from the pinned LiveKit binding
    // to the same handle table, leaving its standard runtime alone on unsupported targets.
    // Must run before any LiveKit native method on a supported RID.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255")]
    [ModuleInitializer]
    internal static void Initialize()
    {
        if (!(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64 ||
              OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)) return;
        if (!NativeLibrary.TryLoad("catrtc_livekit_ffi", typeof(RoomNativeAudio).Assembly,
            DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories, out var handle)) return;
        if (!NativeLibrary.TryGetExport(handle, "catrtc_audio_bitrate", out var symbol))
        {
            NativeLibrary.Free(handle);
            return;
        }
        try
        {
            var rate = Marshal.GetDelegateForFunctionPointer<AudioRate>(symbol);
            NativeLibrary.SetDllImportResolver(typeof(Room).Assembly,
                (name, _, _) => name == "livekit_ffi" ? handle : IntPtr.Zero);
            _rate = rate;
            if (NativeLibrary.TryGetExport(handle, "catrtc_audio_jitter", out var receiver))
                _jitter = Marshal.GetDelegateForFunctionPointer<AudioRate>(receiver);
        }
        catch (InvalidOperationException)
        {
            // Another host has already registered a resolver for the LiveKit binding.
            NativeLibrary.Free(handle);
        }
    }

    internal static int? Bitrate(string sid, int kbps = 0)
    {
        if (_rate is not { } update || string.IsNullOrEmpty(sid)) return null;
        byte[] key = Encoding.UTF8.GetBytes(sid);
        uint applied = update(key, (nuint)key.Length, checked((uint)kbps * 1000));
        return applied is >= 6000 and <= 510000 && applied % 1000 == 0 ? (int)applied / 1000 : null;
    }
}
