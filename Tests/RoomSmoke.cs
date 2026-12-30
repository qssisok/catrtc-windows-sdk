using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Keke.CatRTC.Net.Audio;

namespace Keke.CatRTC.Net.Tests;

/// <summary>
/// Two independent SDK instances through a loopback LiveKit --dev server. Only the
/// device boundary is substituted. This check cannot attest Windows hardware routing.
/// </summary>
internal static class RoomSmoke
{
    private static bool StereoSfu => Environment.GetEnvironmentVariable("CATRTC_REQUIRE_STEREO") == "1";

    private static CatRtcConfig Config(string room, string uid)
    {
        static string B64(byte[] data) =>
            Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        static string Segment(object value) => B64(JsonSerializer.SerializeToUtf8Bytes(value));

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Segment(new { alg = "HS256", typ = "JWT" });
        var payload = Segment(new
        {
            iss = "devkey", sub = uid, nbf = now - 5, exp = now + 300,
            video = new { roomJoin = true, room, canPublish = true, canSubscribe = true }
        });
        string body = header + "." + payload;
        // Standard credentials for a disposable server in development mode only.
        var mac = HMACSHA256.HashData("secret"u8, Encoding.ASCII.GetBytes(body));
        return new CatRtcConfig("catrtc", room, uid, body + "." + B64(mac), "ws://127.0.0.1:17880",
            AudioProfile: CatAudioProfile.MusicStereo, EncryptionKey: "room-smoke-test-only",
            EncryptionSalt: "room-smoke-salt") { StereoSupported = StereoSfu };
    }

    public static async Task RunAsync()
    {
        string room = "windows-test-" + Guid.NewGuid().ToString("N");
        await using var a = new Peer("1001", 500, 1400);
        await using var b = new Peer("1002", 1400, 500);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var ct = deadline.Token;
        Check(await a.Engine.JoinRoomAudioAsync(Config(room, a.Uid)).WaitAsync(ct) == 0, "First join");
        Check(await b.Engine.JoinRoomAudioAsync(Config(room, b.Uid)).WaitAsync(ct) == 0, "Second join");
        await VerifyAsync(a, b, null, null, ct);
        var initial = a.Last!;
        Check(Guid.TryParse(initial.CallId, out _) && Guid.TryParse(b.Last!.CallId, out _) &&
            initial.CallId != b.Last.CallId && initial is { JoinMs: >= 0, FirstAudioMs: null, SampleSeq: >= 2, ReconnectCount: 0 },
            "independent session IDs, connection timing, no premature first audio");
        Check(!a.Engine.SetMusicStereoEnabled(false), "cannot change channel layout in room");
        Check(a.Last is { RequestedChannels: 2, TxChannels: null, PlayoutChannels: null },
            "audience has no uplink or physical output endpoint");
        Check(a.Engine.PlayBackgroundMusic("no-song") == CatErrorCode.PublishUnauthorized,
            "audience cannot start music");
        await a.TakeSeatAsync(ct);
        await VerifyAsync(a, b, true, null, ct);
        if (Environment.GetEnvironmentVariable("CATRTC_REQUIRE_ADAPTIVE") == "1")
            await CheckSenderAsync(a, b, ct);
        await MusicAsync(a, b, ct, listenerOn: null);
        await b.TakeSeatAsync(ct);
        await VerifyAsync(a, b, true, true, ct);
        await MusicAsync(b, a, ct, listenerOn: true);
        if (Environment.GetEnvironmentVariable("CATRTC_REQUIRE_ADAPTIVE") == "1")
            await UntilAsync(() => a.Last is { EmittedSamples: > 0, ConcealedSamples: >= 0 }, ct);
        var first = a.Last!;
        Check(first.FirstAudioMs >= initial.JoinMs && first.CallId == initial.CallId &&
            first.SampleSeq > initial.SampleSeq, "remote PCM arrival and monotonic call sequence");
        Check(!a.Engine.SetMuteRemoteAudioStream(a.Uid, true) && !a.Engine.SetRemoteUserVolume(b.Uid, 101),
            "Own UID or invalid volume");
        Check(a.Engine.SetRemoteUserVolume(b.Uid, 25) && a.Engine.SetMuteRemoteAudioStream(b.Uid, true),
            "Mute one tracked user");
        await UntilAsync(() => a.Last?.RemoteAudio.SingleOrDefault() is
            { Muted: true, Volume: 25, AudioLevel: > 0, DecodedFrames: > 0, RenderedFrames: 0 }, ct);
        // Exercise LiveKit's real signal and media reconnection on a loopback SFU.
        var state = typeof(CatRtcEngine).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(a.Engine)!;
        var live = (LiveKit.Rtc.Room)state.GetType().GetField("Room", BindingFlags.Instance |
            BindingFlags.NonPublic)!.GetValue(state)!;
        Check(!string.IsNullOrWhiteSpace(first.ParticipantSid) && first.ParticipantSid == live.LocalParticipant?.Sid,
            "sample identifies the local participant, not its publication");
        await live.SimulateScenarioAsync(LiveKit.Proto.SimulateScenarioKind.SimulateFullReconnect, ct);
        await UntilAsync(() => a.Reconnected && a.Last is { ReconnectCount: 1 }, ct);
        Check(!string.IsNullOrWhiteSpace(a.Last!.ParticipantSid) && a.Last.ParticipantSid == live.LocalParticipant?.Sid,
            "sample reflects the current participant after native reconnect");
        Check(a.Last!.CallId == first.CallId && a.Last.JoinMs == first.JoinMs &&
            a.Last.FirstAudioMs == first.FirstAudioMs && a.Last.SampleSeq > first.SampleSeq,
            "automatic recovery preserves call sequence and first audio");
        Console.WriteLine("PASS call timing, emitted samples and call continuity on reconnect");
        await UntilAsync(() => a.Last?.RemoteAudio.SingleOrDefault() is
            { Muted: true, Volume: 25, AudioLevel: > 0, DecodedFrames: > 0, RenderedFrames: 0 }, ct);
        Check(a.Engine.SetMuteRemoteAudioStream(b.Uid, false), "Unmute one tracked user");
        await UntilAsync(() => a.Last?.RemoteAudio.SingleOrDefault() is
            { Muted: false, Volume: 25, AudioLevel: > 0, RenderedFrames: > 0, RenderedLevel: > 0 } t &&
            t.AudioLevel - t.RenderedLevel is >= 18 and <= 22, ct);
        Check(a.Engine.SetRemoteUserVolume(b.Uid, 100), "Restore default volume");
        await VerifyAsync(a, b, true, true, ct);
        int remoteMutes = 0;
        b.Engine.OnRemoteAudioMuted += (uid, muted) =>
        {
            if (uid == a.Uid && muted) Interlocked.Increment(ref remoteMutes);
        };
        for (int i = 0; i < 3; ++i)
        {
            a.Restored = false;
            a.Device.StopCapture();
            a.DeviceStopped!(new InvalidOperationException("interrupted endpoint"));
            await UntilAsync(() => a.Restored, ct);
            await VerifyAsync(a, b, true, true, ct);
            Check(Volatile.Read(ref remoteMutes) == 0, "Endpoint repair changed track mute state");
        }
        Console.WriteLine("PASS UID mute, full reconnect, 25% contribution and three capture recoveries");
        a.Restored = false;
        a.Device.StopCapture();
        a.DeviceStopped!(new InvalidOperationException("interrupted before mute"));
        Check(await a.Engine.SetMicrophoneMutedAsync(true).WaitAsync(ct), "Mute during recovery");
        await UntilAsync(() => a.Restored, ct);
        await VerifyAsync(a, b, false, true, ct);
        Check(await a.Engine.SetMicrophoneMutedAsync(false).WaitAsync(ct), "Explicit unmute after recovery");
        await VerifyAsync(a, b, true, true, ct);
        Console.WriteLine("PASS explicit mute during capture recovery persists");
        // No device-stopped event. The clock claims to be running but PCM callbacks freeze.
        string? beforeStall = a.Engine.CurrentAudioPublication;
        a.Restored = false;
        a.Device.FreezeCapture = true;
        await UntilAsync(() => a.Restored && !a.Device.FreezeCapture, ct);
        await VerifyAsync(a, b, true, true, ct);
        a.Restored = false;
        a.Device.FreezePlayout = true;
        await UntilAsync(() => a.Restored && !a.Device.FreezePlayout, ct);
        await VerifyAsync(a, b, true, true, ct);
        Check(beforeStall != null && beforeStall == a.Engine.CurrentAudioPublication, "watchdog changed publication");
        Console.WriteLine("PASS frozen capture and playout callbacks recovered without republishing");
        a.Restored = false;
        a.Device.StopCapture();
        a.DeviceStopped!(new InvalidOperationException("interrupted before voice-only mute"));
        Check(a.Engine.SetMuteLocalMicIgnoreMusic(true) == 0, "voice mute during suspension");
        Check(a.Engine.SetMuteLocalMicIgnoreMusic(false) == CatErrorCode.PublishUnauthorized,
            "reject voice unmute while suspended");
        await UntilAsync(() => a.Restored && a.Last is { Muted: true, TxKbps: > 0 }, ct);
        long heard = b.Device.Recognized;
        await Task.Delay(1000, ct);
        Check(heard == b.Device.Recognized, "suspended voice mute leaked");
        Check(a.Engine.SetMuteLocalMicIgnoreMusic(false) == 0, "explicit voice unmute");
        await VerifyAsync(a, b, true, true, ct);
        Console.WriteLine("PASS voice-only mute during suspended capture retained after recovery");
        foreach (var (sender, listener) in new[] { (a, b), (b, a) })
        {
            var firstMuted = new TaskCompletionSource<CatMediaSample>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool muted = false;
            void MuteChanged(string uid, bool value)
            {
                if (uid == sender.Uid) muted = value;
            }
            void ReadFirst(CatMediaSample sample)
            {
                if (muted) firstMuted.TrySetResult(sample);
            }
            listener.Engine.OnRemoteAudioMuted += MuteChanged;
            listener.Engine.OnMediaSample += ReadFirst;
            Check(await sender.Engine.SetMicrophoneMutedAsync(true).WaitAsync(ct), "Mute");
            var silent = await firstMuted.Task.WaitAsync(TimeSpan.FromSeconds(8), ct);
            listener.Engine.OnRemoteAudioMuted -= MuteChanged;
            listener.Engine.OnMediaSample -= ReadFirst;
            Check(silent is { DecodedFrames: 0, DecodedLevel: null } &&
                silent.RemoteAudio.SingleOrDefault() is { Muted: false, DecodedFrames: 0, AudioLevel: null,
                    RxChannels: null, RenderedFrames: 0, RenderedLevel: null },
                "First sample after publication mute must drop old peaks without changing listener mute");
            Console.WriteLine($"PASS {listener.Uid} first sample after remote mute, no stale levels or frames");
            await VerifyAsync(sender, listener, false, true, ct);
            Check(await sender.Engine.SetMicrophoneMutedAsync(false).WaitAsync(ct), "Unmute");
            await VerifyAsync(sender, listener, true, true, ct);
            Check(await sender.Engine.SetRoleTypeAsync(CatRole.Audience).WaitAsync(ct), "Leave seat");
            await VerifyAsync(sender, listener, null, true, ct);
            await sender.TakeSeatAsync(ct);
            await VerifyAsync(sender, listener, true, true, ct);
        }
        await Task.WhenAll(a.Engine.LeaveChannelAsync(), b.Engine.LeaveChannelAsync()).WaitAsync(ct);
        Check(!a.Device.Playing && !b.Device.Playing && !a.Device.Capturing && !b.Device.Capturing, "Leave");
        Console.WriteLine("PASS encrypted room, RTP, two distinct decoded tones, mute, seat, leave (test devices)");
    }

    private static async Task CheckSenderAsync(Peer a, Peer b, CancellationToken ct)
    {
        // Check genuine RTCP before injecting policy inputs into an isolated controller.
        // All writes/readbacks use the real native sender of this encrypted publication.
        await UntilAsync(() => a.Last is { TxTargetKbps: 128, NetworkState: "good", TxKbps: > 0 }, ct);
        string sid = a.Engine.CurrentAudioPublication ?? throw new InvalidOperationException("No publication");
        await UntilAsync(() => b.Last is { JitterBufferMs: > 0, JitterTargetMs: > 0, RxNackCount: >= 0 }, ct);
        var previous = b.Last!;
        Console.WriteLine($"NetEq initial={previous.JitterBufferMs}/{previous.JitterTargetMs}ms sender retries={a.Last?.TxRetransmitKbps}kbps");
        Check(RoomNativeAudio.SetJitterMinimum(sid, 120), "set receiver delay");
        await UntilAsync(() => b.Last is { JitterTargetMs: >= 100, JitterBufferMs: >= 70 }, ct);
        var raised = b.Last!;
        Check(RoomNativeAudio.SetJitterMinimum(sid, 0), "release receiver delay");
        await UntilAsync(() => b.Last is { JitterTargetMs: < 100 }, ct);
        Console.WriteLine($"PASS native NetEq requested 120ms, actual/target={raised.JitterBufferMs}/{raised.JitterTargetMs}ms, released target={b.Last?.JitterTargetMs}ms");
        var uplink = new RoomUplink(CatAudioProfile.MusicStereo);
        var sample = new CatMediaSample(CatRole.Broadcaster, false, TxLossPct: 14);
        Check(uplink.Apply(sample, sid) is { TxTargetKbps: 64, NetworkState: "poor" }, "downshift");
        for (int i = 1; i <= 12; ++i)
        {
            var state = uplink.Apply(sample with { TxLossPct = 0 }, sid);
            Check(state.TxTargetKbps == (i < 6 ? 64 : i < 12 ? 96 : 128), "sender recovery");
        }
        var pressure = sample with { TxLossPct = null, TxKbps = 100, TxRetransmitKbps = 20 };
        Check(uplink.Apply(pressure, sid).TxTargetKbps == 128 && uplink.Apply(pressure, sid).TxTargetKbps == 96,
            "native sender pressure protection");
        pressure = pressure with { TxRetransmitKbps = 30 };
        Check(uplink.Apply(pressure, sid).TxTargetKbps == 96 && uplink.Apply(pressure, sid).TxTargetKbps == 64,
            "native sender sustained high overhead");
        for (int i = 1; i <= 12; ++i)
        {
            var state = uplink.Apply(pressure with { TxRetransmitKbps = 0, TxLossPct = 0 }, sid);
            Check(state.TxTargetKbps == (i < 6 ? 64 : i < 12 ? 96 : 128), "native sender pressure recovery");
        }
        Console.WriteLine("PASS simulated sender repair costs and native readback 128/96/64/96/128");
        Check(sid == a.Engine.CurrentAudioPublication && RoomNativeAudio.Bitrate(sid) == 128,
            "rate changes must keep the original audio publication");
        await VerifyAsync(a, b, true, null, ct);
        Console.WriteLine("PASS real RTCP, simulated loss feedback and native sender readback 128/64/96/128");
    }

    private static async Task MusicAsync(Peer a, Peer b, CancellationToken ct, bool? listenerOn)
    {
        string path = MusicTests.TestSong();
        try
        {
            Check(!a.Engine.EnableInEarMonitoring(true), "unknown route blocks ear monitor");
            Check(a.Engine.SetVoiceEffect(CatVoiceEffect.Deep) && a.Engine.SetReverb(CatReverb.Room), "presets");
            a.Engine.AdjustAudioMixingPlayoutVolume(0);
            a.Engine.AdjustAudioMixingPublishVolume(80);
            var before = b.Device.SongSnapshot();
            Check(a.Engine.PlayBackgroundMusic(path, -1) == 0, "start music");
            Check(a.Engine.SetMuteLocalMicIgnoreMusic(true) == 0, "voice mute");
            await UntilAsync(() => a.Last is { BgmPlaying: true, BgmPublishing: true, Muted: true,
                VoiceEffect: "deep", Reverb: "room", TxKbps: > 0, AudioLevel: null, RequestedChannels: 2,
                PlayoutChannels: null } sample && sample.TxChannels == (StereoSfu ? 2 : 1) &&
                sample.ChannelFallback == (StereoSfu ? null : "server"), ct);
            await UntilAsync(() => b.Last?.RemoteAudio.SingleOrDefault() is
                { RxChannels: 2, DecodedFrames: > 0, RenderedFrames: > 0 }, ct);
            await Task.Delay(1500, ct);
            var after = b.Device.SongSnapshot();
            long received = after.Total - before.Total, separated = after.Separated - before.Separated;
            Console.WriteLine($"{a.Uid} to {b.Uid} remote song blocks={received}, " +
                $"separated L/R blocks={separated}, last L/R separation={after.SeparationDb:F1}dB");
            Check(received >= 30, "song received while microphone muted");
            Check(separated >= 0 && separated <= received, "inconsistent stereo counters");
            if (StereoSfu)
            {
                Check(separated >= 30, "song channel isolation over encrypted room");
                Console.WriteLine("PASS encrypted stereo channel isolation");
            }
            else
            {
                Check(separated == 0, "legacy gateway must use mono");
                Console.WriteLine("PASS server fallback to mono, both frequencies present, decoded callback has 2 channels");
            }
            a.Engine.PauseAudioMixing();
            a.Engine.SetAudioMixingPositionMs(250);
            await UntilAsync(() => a.Last is { BgmState: "paused", BgmPublishing: false,
                BgmPositionMs: 250, Muted: true }, ct);
            long songs = b.Device.SongBlocks, voices = b.Device.Recognized;
            Check(a.Engine.SetSoundCardMode("processed") && a.Engine.SetAudio3A(true, true, false),
                "in-room processing preference");
            Check(a.Engine.PlayEffect("gift", path, -1, 40), "local effect during voice mute");
            a.Engine.SetEffectVolume("gift", 70);
            await Task.Delay(1000, ct);
            a.Engine.StopEffect("gift");
            Check(songs == b.Device.SongBlocks && voices == b.Device.Recognized, "pause, vocal mute or effect leaked");
            Check(a.Engine.SetSoundCardMode("auto"), "return to auto");
            Console.WriteLine("PASS local-only sound effects and in-room mode changes during voice mute");
            a.Engine.ResumeAudioMixing();
            await UntilAsync(() => b.Device.SongBlocks > songs + 25, ct);
            a.Engine.AdjustAudioMixingPublishVolume(0);
            await UntilAsync(() => a.Last is { BgmPlaying: true, BgmPublishing: false, BgmPublishVolume: 0 }, ct);
            Check(await a.Engine.SetRoleTypeAsync(CatRole.Audience).WaitAsync(ct), "release seat");
            await UntilAsync(() => a.Last is { BgmState: "stopped", Muted: true, TxChannels: null }, ct);
            Check(a.Engine.SetVoiceEffect(CatVoiceEffect.Original) && a.Engine.SetReverb(CatReverb.Off), "reset");
            await a.TakeSeatAsync(ct);
            await VerifyAsync(a, b, true, listenerOn, ct);
            Console.WriteLine("PASS room accompaniment, mute, pause, seek, resume, gain and seat release");
        }
        finally { System.IO.File.Delete(path); }
    }

    // null = audience, false = muted broadcaster, true = transmitting broadcaster.
    private static async Task VerifyAsync(Peer a, Peer b, bool? aOn, bool? bOn, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            var aBefore = a.Last;
            var bBefore = b.Last;
            long aTones = a.Device.Recognized, bTones = b.Device.Recognized;
            await Task.Delay(1200, ct);
            var x = a.Last;
            var y = b.Last;
            if (!ReferenceEquals(x, aBefore) && !ReferenceEquals(y, bBefore) &&
                a.Matches(x, aOn, bOn == true, aTones) && b.Matches(y, bOn, aOn == true, bTones))
            {
                Console.WriteLine($"{a.Uid} {x!.Role} muted={x.Muted} tx={x.TxKbps:F1} rx={x.RxKbps:F1} " +
                    $"{b.Uid} {y!.Role} muted={y.Muted} tx={y.TxKbps:F1} rx={y.RxKbps:F1}");
                return;
            }
        }
        throw new TimeoutException($"Room state mismatch. {a.Uid} expected {aOn}, got {a.Last}, " +
            $"tones={a.Device.Recognized}. {b.Uid} expected {bOn}, got {b.Last}, tones={b.Device.Recognized}");
    }

    private static async Task UntilAsync(Func<bool> ready, CancellationToken ct,
        [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        for (int i = 0; i < 100 && !ready(); ++i) await Task.Delay(200, ct);
        Check(ready(), $"Timed out at line {line}");
    }

    private static void Check(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException("Room smoke failed: " + step);
    }

    private sealed class Peer : IAsyncDisposable
    {
        public readonly string Uid;
        public readonly CatRtcEngine Engine;
        public readonly TestAudio Device;
        public volatile CatMediaSample? Last;
        public Action<Exception>? DeviceStopped;
        public volatile bool Reconnected, Restored;
        private volatile int _fatal;

        public Peer(string uid, int hz, int expected)
        {
            Uid = uid;
            Device = new TestAudio(hz, expected);
            Engine = new CatRtcEngine(null, handler => { DeviceStopped = handler; return Device; });
            Engine.OnRecoveryStateChanged += state =>
            {
                Console.WriteLine($"{Uid} {state}");
                if (state == CatRecoveryState.Reconnected) Reconnected = true;
                if (state == CatRecoveryState.DeviceRestored) Restored = true;
            };
            Engine.OnMediaSample += sample => Last = sample;
            Engine.OnConnectionFatalError += (code, reason) =>
            {
                _fatal = code;
                Console.WriteLine($"{Uid} fatal error {code} {reason}");
            };
        }

        public async Task TakeSeatAsync(CancellationToken ct)
        {
            Check(await Engine.SetRoleTypeAsync(CatRole.Broadcaster).WaitAsync(ct), "Take seat");
            Check(await Engine.SetMicrophoneMutedAsync(false).WaitAsync(ct), "Open microphone");
        }

        public bool Matches(CatMediaSample? sample, bool? on, bool hearing, long previousTones)
        {
            Check(_fatal == 0, $"{Uid} fatal error {_fatal}");
            Device.CheckPump();
            bool sending = on == true;
            if (sample == null || sample.Role != (on.HasValue ? CatRole.Broadcaster : CatRole.Audience) ||
                sample.Muted == sending || sending != Device.Capturing || !Device.Playing) return false;
            if (sending ? sample.TxKbps is not > 0 || sample.AudioLevel is not > 0 : sample.TxKbps is > 0)
                return false;
            long recognized = Device.Recognized - previousTones;
            return hearing
                ? recognized >= 25 && sample.RxKbps > 0 && sample.DecodedFrames > 0 &&
                    sample.RenderedFrames > 0 && sample.DecodedLevel > 0 && sample.RenderedLevel > 0
                : recognized == 0 && sample.RenderedLevel is null or 0;
        }

        public ValueTask DisposeAsync() => Engine.DisposeAsync();
    }

    internal sealed class TestAudio(int frequency, int expectedFrequency, bool echoCancellation = false,
        short[]? voice = null) : IRoomAudio
    {
        private readonly CatRoomAudio.RoomPlayout _output = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly object _captureGate = new();
        private Action<short[]>? _send;
        private Task? _pump;
        private long _recognized, _song, _stereo;
        private readonly object _songGate = new();
        private double _separationDb;
        public long SongBlocks => SongSnapshot().Total;
        public (long Total, long Separated, double SeparationDb) SongSnapshot()
        {
            lock (_songGate) return (_song, _stereo, _separationDb);
        }
        private int _level = -1;
        private int _disposed;
        public long Recognized => Interlocked.Read(ref _recognized);
        private volatile bool _started;
        public bool Capturing => _started;
        public bool AecEnabled => _started && _output.Echo is { Active: true };
        public bool Playing => _pump is { IsCompleted: false };
        public string? Input => null;
        public string? Route => null;
        public string? Mode => null;
        public int? SampleRateHz => null;

        internal volatile bool FreezeCapture, FreezePlayout;
        public void StartPlayback(string? deviceId = null)
        {
            FreezePlayout = false;
            _pump ??= Task.Run(PumpAsync);
        }
        public void StartCapture(Action<short[]> sendFrame, CatAudioProfile profile, string? deviceId = null)
        {
            lock (_captureGate)
            {
                if (echoCancellation && RoomEchoCanceller.ShouldEnable(profile, "speaker"))
                    _output.Echo = new RoomEchoCanceller();
                FreezeCapture = false;
                _send = sendFrame;
            }
        }
        public void StopCapture()
        {
            lock (_captureGate)
            {
                _send = null;
                _started = false;
                _output.Echo?.Dispose();
                _output.Echo = null;
                Interlocked.Exchange(ref _level, -1);
            }
        }
        public CatRoomAudio.RoomPlayout Output => _output;
        public void CheckPump() { if (_pump?.IsFaulted == true) _pump.GetAwaiter().GetResult(); }

        public (int? AudioLevel, int? RenderedLevel, long RenderedFrames) TakeMeters()
        {
            var output = _output.TakeMeters();
            int level = Interlocked.Exchange(ref _level, -1);
            return (level < 0 ? null : level, output.Level, output.Frames);
        }

        private async Task PumpAsync()
        {
            // Both tones have whole cycles in 10 ms. Retransmit the same continuous PCM block.
            var signal = new short[480];
            for (int i = 0; i < signal.Length; ++i)
                signal[i] = (short)(7200 * Math.Sin(Math.Tau * frequency * i / 48000));
            var capture = new short[480];
            int channels = _output.WaveFormat.Channels;
            var output = new byte[960 * channels];
            // Optional acoustic fixture: feed the delayed speaker mix back to
            // the microphone only, without claiming any physical audio route.
            var delay = new short[6 * 480];
            int head = 0, sample = 0;
            var watch = Stopwatch.StartNew();
            long due = 0;
            while (!_stop.IsCancellationRequested)
            {
                if (!FreezePlayout) _output.Read(output, 0, output.Length);
                else Array.Clear(output);
                lock (_captureGate)
                {
                    if (!FreezeCapture && _send is { } push)
                    {
                        for (int i = 0; i < capture.Length; ++i)
                        {
                            double near = voice is { Length: > 0 } ? voice[sample++ % voice.Length] : signal[i];
                            double echo = echoCancellation ? delay[head + i] * 0.35 : 0;
                            capture[i] = (short)Math.Clamp(near + echo, short.MinValue, short.MaxValue);
                        }
                        _output.Echo?.ProcessCapture(capture);
                        _started = true;
                        push(capture);
                        int level = CatRoomAudio.Level(capture);
                        int old = Volatile.Read(ref _level);
                        while (level > old && Interlocked.CompareExchange(ref _level, level, old) != old)
                            old = Volatile.Read(ref _level);
                    }
                }
                for (int i = 0; i < 480; ++i)
                    delay[head + i] = BitConverter.ToInt16(output, i * 2 * channels);
                head = (head + capture.Length) % delay.Length;
                if (IsRemoteTone(output)) Interlocked.Increment(ref _recognized);
                // Compensate for coarse Windows timer resolution without accumulating audio latency.
                due = Math.Max(due + 10, watch.ElapsedMilliseconds - 20);
                long wait = due - watch.ElapsedMilliseconds;
                if (wait > 0) await Task.Delay((int)wait);
            }
        }

        private bool IsRemoteTone(byte[] output)
        {
            var pcm = MemoryMarshal.Cast<byte, short>(output.AsSpan());
            if (pcm.Length == 960)
            {
                static double Amplitude(ReadOnlySpan<short> pcm, int hz, int ch)
                {
                    double x = 0, y = 0;
                    for (int i = 0; i < 480; ++i)
                    {
                        double radians = Math.Tau * hz * i / 48000;
                        x += pcm[2 * i + ch] * Math.Sin(radians);
                        y += pcm[2 * i + ch] * Math.Cos(radians);
                    }
                    return Math.Sqrt(x * x + y * y) / 240;
                }
                double ll = Amplitude(pcm, 700, 0), rr = Amplitude(pcm, 1900, 1);
                if (ll > 500 && rr > 500)
                {
                    double ratio = Math.Min(ll / Math.Max(1, Amplitude(pcm, 700, 1)),
                        rr / Math.Max(1, Amplitude(pcm, 1900, 0)));
                    lock (_songGate)
                    {
                        ++_song;
                        _separationDb = 20 * Math.Log10(ratio);
                        if (ratio > 3) ++_stereo;
                    }
                }
            }
            double re = 0, im = 0, energy = 0;
            for (int i = 0; i < pcm.Length; i++)
            {
                double angle = Math.Tau * expectedFrequency * i / (48000 * _output.WaveFormat.Channels);
                re += pcm[i] * Math.Cos(angle);
                im += pcm[i] * Math.Sin(angle);
                energy += pcm[i] * pcm[i];
            }
            // A phase-independent match rejects own-track loopback and non-tonal comfort noise.
            return energy > 100.0 * 100 * pcm.Length && 2 * (re * re + im * im) > 0.6 * energy * pcm.Length;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            StopCapture();
            _stop.Cancel();
            _pump?.GetAwaiter().GetResult();
            _stop.Dispose();
            _output.Reset();
        }
    }
}
