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
            EncryptionSalt: "room-smoke-salt");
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
        await a.TakeSeatAsync(ct);
        await b.TakeSeatAsync(ct);
        await VerifyAsync(a, b, true, true, ct);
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
        await live.SimulateScenarioAsync(LiveKit.Proto.SimulateScenarioKind.SimulateFullReconnect, ct);
        await UntilAsync(() => a.Reconnected, ct);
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
        foreach (var (sender, listener) in new[] { (a, b), (b, a) })
        {
            Check(await sender.Engine.SetMicrophoneMutedAsync(true).WaitAsync(ct), "Mute");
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
        private long _recognized;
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

        public void StartPlayback(string? deviceId = null) => _pump ??= Task.Run(PumpAsync);
        public void StartCapture(Action<short[]> sendFrame, CatAudioProfile profile, string? deviceId = null)
        {
            lock (_captureGate)
            {
                if (echoCancellation && RoomEchoCanceller.ShouldEnable(profile, "speaker"))
                    _output.Echo = new RoomEchoCanceller();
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
            var output = new byte[960];
            // Optional acoustic fixture: feed the delayed speaker mix back to
            // the microphone only, without claiming any physical audio route.
            var delay = new short[6 * 480];
            int head = 0, sample = 0;
            var watch = Stopwatch.StartNew();
            long due = 0;
            while (!_stop.IsCancellationRequested)
            {
                _output.Read(output, 0, output.Length);
                lock (_captureGate)
                {
                    if (_send is { } push)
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
                Buffer.BlockCopy(output, 0, delay, head * sizeof(short), output.Length);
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
            double re = 0, im = 0, energy = 0;
            for (int i = 0; i < pcm.Length; i++)
            {
                double angle = Math.Tau * expectedFrequency * i / 48000;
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
