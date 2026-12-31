// CatRtcNetSpecTests.cs
// Offline checks for local audio components, room playout, gateway wire format and failed joins.

using System;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Keke.CatRTC.Net.Audio;
using Keke.CatRTC.Net.Crypto;
using Keke.CatRTC.Net.Protocol;

namespace Keke.CatRTC.Net.Tests;

public static class CatRtcNetSpecTests
{
    private static async Task CheckOutboxAsync()
    {
        int step = 0, errors = 0;
        long clock = 0;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var box = new TelemetryOutbox(() => clock, (ms, _) => { clock += ms; return Task.CompletedTask; });
        long timestamp = 0;
        box.Enqueue(async (delivery, _) =>
        {
            await start.Task;
            if (++step == 1)
            {
                if (delivery.Attempt != 1 || delivery.Replayed) throw new InvalidOperationException();
                timestamp = delivery.SampledAtMs;
                throw new HttpRequestException("Unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);
            }
            if (step != 2 || delivery.Attempt != 2 || !delivery.Replayed || delivery.SampledAtMs != timestamp)
                throw new InvalidOperationException();
            clock += 1200;
        }, () => ++errors);
        box.Enqueue((delivery, _) =>
        {
            if (++step != 3 || delivery.Attempt != 1 || !delivery.Replayed) throw new InvalidOperationException();
            throw new HttpRequestException("Unauthorized", null, System.Net.HttpStatusCode.Unauthorized);
        }, () => ++errors);
        box.Enqueue((delivery, _) =>
        {
            if (++step != 4 || !delivery.Replayed) throw new InvalidOperationException();
            clock += 45000;
            return Task.CompletedTask;
        }, () => ++errors);
        box.Enqueue((_, _) => { ++step; return Task.CompletedTask; }, () => ++errors);
        start.SetResult();
        await box.FinishAsync();
        if (step != 4 || errors != 2 || clock != 46400)
            throw new InvalidOperationException("Telemetry ordering, idempotency, authorization or TTL.");
        Console.WriteLine("PASS ordered telemetry replay, stable capture timestamp, authorization and expiration");
    }

    public static async Task RunAllSelfChecksAsync()
    {
        await CheckOutboxAsync();
        VerifySoftLimiterAndDualBusIsolation();
        VerifyVoice80HzHpfAndStudioDirectBypass();
        VerifyAes128GcmFrameCryptorAndSdpRewriter();
        VerifyRoomPlayout();
        VerifyUserPlayback();
        VerifyChannelPolicy();
        VerifyRecoveryRules();
        MusicTests.Run();
        SoundCardTests.Run();
        EchoCancellationTests.Run();
        AdaptiveTests.Run();
        VerifyRtpCounters();
        await VerifyGatewayAsync().ConfigureAwait(false);
        await VerifyApplicationAsync().ConfigureAwait(false);
        await BusinessTokenTests.RunAsync().ConfigureAwait(false);
        await VerifyRejectedJoinAsync().ConfigureAwait(false);
    }

    private static void VerifySoftLimiterAndDualBusIsolation()
    {
        if (MathF.Abs(CatDualBusMixer.SoftClipSample(0.6f) - 0.6f) > 1e-5f)
            throw new InvalidOperationException("Linear region <= 0.85 must pass unchanged");

        float clipped = CatDualBusMixer.SoftClipSample(3.0f);
        if (clipped <= 0.85f || clipped > 0.99f)
            throw new InvalidOperationException($"Peak must be compressed into (0.85, 0.99], got {clipped}");

        var mixer = new CatDualBusMixer();
        mixer.SetMicMuted(true);
        mixer.SetBgmPublishVolume(50);

        Span<float> mic = stackalloc float[4] { 0.9f, 0.9f, -0.9f, -0.9f };
        Span<float> bgm = stackalloc float[4] { 0.4f, 0.4f, -0.4f, -0.4f };
        Span<float> pub = stackalloc float[4];
        mixer.MixPublishBusZeroGc(mic, bgm, ReadOnlySpan<float>.Empty, pub);

        if (MathF.Abs(pub[0] - 0.2f) > 1e-4f)
            throw new InvalidOperationException("Muted mic must output only BGM * 50% on Publish Bus");
    }

    private static void VerifyVoice80HzHpfAndStudioDirectBypass()
    {
        var dsp = new CatVoiceDspProcessor(48_000, 80.0f);
        float[] studioBuf = { 0.77f, -0.77f, 0.33f, -0.33f };
        dsp.ProcessVoiceInPlace(studioBuf, CatAudioProfile.StudioDirect);
        if (MathF.Abs(studioBuf[0] - 0.77f) > 1e-6f)
            throw new InvalidOperationException("StudioDirect must preserve bit-perfect raw samples");
    }

    private static void VerifyAes128GcmFrameCryptorAndSdpRewriter()
    {
        var cryptor = new CatFrameCryptor("c9f1e2a3b4d5e6f7", "keke_rtc_salt_v1");
        byte[] opus = { 0x78, 0x10, 0x20, 0x30, 0x40 };
        byte[] enc = cryptor.EncryptOpusPayload(opus, keyIndex: 0, unencryptedHeaderBytes: 1);
        byte[] dec = cryptor.DecryptOpusPayload(enc);
        if (!opus.AsSpan().SequenceEqual(dec))
            throw new InvalidOperationException("AES-128-GCM roundtrip mismatch");

        const string sdp = "v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=rtpmap:111 opus/48000/2\r\na=fmtp:111 minptime=10";
        string studioSdp = CatOpusSdpRewriter.RewriteSdp(sdp, CatAudioProfile.StudioDirect);
        if (!studioSdp.Contains("stereo=1;sprop-stereo=1;maxaveragebitrate=192000;cbr=1", StringComparison.Ordinal))
            throw new InvalidOperationException("StudioDirect SDP fmtp rewrite mismatch");
    }

    private static void VerifyRoomPlayout()
    {
        var audio = new CatRoomAudio.RoomPlayout();
        byte[] buffer = new byte[12];
        Array.Fill(buffer, (byte)123);
        var samples = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(2, 8));
        audio.Push("a", new short[] { 16000, -16000, 9000 });
        audio.Push("b", new short[] { 22000, -22000 });
        if (audio.TakeMeters() != (false, (int?)null, 0L))
            throw new InvalidOperationException("Enqueue cannot count as rendering");
        if (audio.Read(buffer, 2, 8) != 8 || buffer[1] != 123 || buffer[10] != 123 ||
            !samples.SequenceEqual(new short[] { short.MaxValue, short.MinValue, 9000, 0 }))
            throw new InvalidOperationException("Mixing, saturation, padding or output bounds failed");
        var stats = audio.TakeMeters();
        if (!stats.Callback || stats.Level is not > 0 || stats.Frames != 3)
            throw new InvalidOperationException("Render counters included underrun padding or counted per track");

        audio.Push("a", new short[480]);
        audio.Remove("a");
        audio.Push("b", new short[] { 1, 2, 3 });
        audio.Mute(true);
        audio.Push("b", new short[] { 9, 8 });
        audio.Mute(false);
        audio.Read(buffer, 2, 8);
        if (audio.TakeMeters() != (true, (int?)null, 0L) || !samples.SequenceEqual(new short[4]))
            throw new InvalidOperationException("A muted queue replayed stale audio");
        audio.Push("a", new short[2]);
        audio.Read(buffer, 2, 8);
        if (audio.TakeMeters() != (true, (int?)0, 2L))
            throw new InvalidOperationException("Measured silence must differ from an empty buffer");

        var block = new short[480];
        for (short i = 1; i <= 14; ++i)
        {
            Array.Fill(block, i);
            audio.Push("a", block);
        }
        var large = new byte[480 * 13 * sizeof(short)];
        audio.Read(large, 0, large.Length);
        var mixed = MemoryMarshal.Cast<byte, short>(large.AsSpan());
        if (audio.TakeMeters().Frames != 12 * 480 || mixed[0] != 3 ||
            mixed[12 * 480 - 1] != 14 || mixed[12 * 480] != 0)
            throw new InvalidOperationException("Slow consumers must retain only the latest 120 ms");
        audio.Push("a", block);
        audio.Push("b", block);
        audio.Remove("a");
        audio.Read(buffer, 2, 8);
        if (samples[0] != 14) throw new InvalidOperationException("Track removal affected a different source");
        audio.Reset();
        audio.Read(buffer, 2, 8);
        if (audio.TakeMeters().Frames != 0) throw new InvalidOperationException("Stale audio after reset");
    }

    private static void VerifyUserPlayback()
    {
        var output = new CatRoomAudio.RoomPlayout();
        int Mix()
        {
            var buffer = new byte[2];
            output.Read(buffer, 0, buffer.Length);
            return BitConverter.ToInt16(buffer);
        }

        if (output.Set("", true) || output.Set("alice", volume: -1) || output.Set("alice", volume: 101))
            throw new InvalidOperationException("Invalid gain or identity accepted");
        output.Push("a1", new short[] { 4000, 1234 }, "alice");
        output.Push("b", new short[] { -500, -501 }, "bob");
        output.Set("alice", volume: 25);
        if (Mix() != 500 || output.TakeUser("alice", 2, 77) is not
            { Muted: false, Volume: 25, RenderedFrames: 1, RenderedLevel: > 0, AudioLevel: 77 })
            throw new InvalidOperationException("Per-user gain must apply before summing");
        output.Set("alice", true);
        output.Set("alice", volume: 50);
        output.Push("a2", new short[] { 15000 }, "alice");
        if (Mix() != -501 || output.TakeUser("alice", 1, 80) is not
            { Muted: true, Volume: 50, RenderedFrames: 0, RenderedLevel: null })
            throw new InvalidOperationException("Muted track leaked or affected a peer");
        output.Mute(true);
        if (!output.TakeUser("bob", 0, null).Muted) throw new InvalidOperationException("Global mute missing");
        output.Mute(false);
        output.Remove("a1");
        output.Reset();
        output.Push("a3", new short[] { 2000 }, "alice");
        if (Mix() != 0) throw new InvalidOperationException("Re-subscription lost UID mute");
        output.Set("alice", false);
        output.Push("a3", new short[] { 1500, 3000 }, "alice");
        if (Mix() != 750) throw new InvalidOperationException("Re-subscription lost UID volume");
        output.Set("alice", volume: 0);
        output.Set("alice", volume: 5);
        if (Mix() != 0) throw new InvalidOperationException("Volume zero replayed queued audio");
        output.Reset(leave: true);
        output.Push("a4", new short[] { 1000 }, "alice");
        if (Mix() != 1000) throw new InvalidOperationException("UID settings leaked into a new room");
        output.Reset(leave: true);
        output.Set("alice", volume: 50);
        output.Push("voice", new short[] { 24000, 24000 }, "alice");
        output.Push("music", new short[] { 2000, 2000 }, "alice");
        output.Push("bob", new short[] { 500, 500 }, "bob");
        if (Mix() != 13500) throw new InvalidOperationException("Multiple publications not mixed");
        output.Remove("voice");
        var track = output.TakeUser("alice", 1, 45);
        if (track is not { Muted: false, Volume: 50, RenderedFrames: 1 } ||
            track.RenderedLevel != CatRoomAudio.Level(new short[] { 1000 }) || Mix() != 1500)
            throw new InvalidOperationException("Muted SID leaked a peak or flushed another SID");
        output.Remove("music");
        if (output.TakeUser("alice", 0, null) is not { Muted: false, Volume: 50, RenderedFrames: 0, RenderedLevel: null } ||
            output.TakeUser("bob", 2, 52) is not { RenderedFrames: 2, RenderedLevel: > 0 })
            throw new InvalidOperationException("Publication mute changed local controls or peer meters");
        output.Set("alice", true);
        output.Remove("voice");
        output.Push("voice", new short[] { 30000 }, "alice");
        if (Mix() != 0) throw new InvalidOperationException("Reopened publication bypassed local mute");
    }

    private static void VerifyChannelPolicy()
    {
        var legacy = new CatRtcConfig("catrtc", "room", "test", "abc", "wss://example.test");
        var current = legacy with { StereoSupported = true };
        foreach (var config in new[] { legacy, current })
        {
            if (RoomChannels.Select(config with { AudioProfile = CatAudioProfile.VoiceChat }, true) !=
                new RoomChannels(1, 1, 1, null))
                throw new InvalidOperationException("Voice always requests mono.");
            foreach (var profile in new[] { CatAudioProfile.MusicStereo, CatAudioProfile.StudioDirect })
            {
                var cfg = config with { AudioProfile = profile };
                if (RoomChannels.Select(cfg, false) != new RoomChannels(1, 1, 2, null) ||
                    RoomChannels.Select(cfg, true) != (cfg.StereoSupported
                        ? new RoomChannels(2, 2, 2, null) : new RoomChannels(2, 1, 2, "server")))
                    throw new InvalidOperationException("Uplink preference must not change listener layout.");
            }
        }

        var music = new RoomMusic();
        music.Gain(publish: 100);
        music.Start(new short[] { 6000, -2000 }, -1, music.BeginLoad());
        music.Render(new int[960], 2, false, true);
        var mono = new short[480];
        if (!music.Mix(new short[480], music.VoiceEpoch, mono) || mono.Any(x => x != 2000))
            throw new InvalidOperationException("Expected an equal-weight arithmetic mean of L/R.");
    }

    private static void VerifyRecoveryRules()
    {
        var before = new CatRtcConfig("catrtc", "room", "alice", "abc", "wss://example.test",
            EncryptionKey: "key", EncryptionSalt: "salt") { RouteVersion = 12 };
        if (!CatRtcEngine.Matches(before, before with { RouteVersion = 13 }) ||
            CatRtcEngine.Matches(before, before with { RouteVersion = 11 }) ||
            CatRtcEngine.Matches(before, before with { Provider = "agora" }) ||
            CatRtcEngine.Matches(before, before with { EncryptionKey = null }) ||
            CatRtcEngine.Matches(before, before with { Uid = "bob" }) ||
            CatRtcEngine.Matches(before, before with { RoomId = "other" }))
            throw new InvalidOperationException("Wrong grant accepted on recovery");
        var source = before with { NodeId = "node-a" };
        var target = source with { NodeId = "node-b", RouteVersion = 13 };
        if (!CatRtcEngine.AcceptGrant(source, target, true, 13) ||
            !CatRtcEngine.AcceptGrant(source, source, false, 0) ||
            CatRtcEngine.AcceptGrant(source, source, true, 0) ||
            CatRtcEngine.AcceptGrant(source, target, true, 14) ||
            CatRtcEngine.AcceptGrant(source, target with { RouteVersion = 12 }, false, 0) ||
            CatRtcEngine.AcceptGrant(source, target with { Uid = "bob" }, true, 0))
            throw new InvalidOperationException("Stale lease or unrelated migration accepted");
        var change = before with { RouteVersion = 13, Provider = "agora" };
        if (!CatRtcDualEngineRouter.Accepts(before, change, true) ||
            !CatRtcDualEngineRouter.Accepts(change, change, true) ||
            CatRtcDualEngineRouter.Accepts(change, before, true) ||
            CatRtcDualEngineRouter.Accepts(before, change with { RouteVersion = 12 }, true) ||
            CatRtcDualEngineRouter.Accepts(before, change with { RoomId = "other" }, true) ||
            CatRtcDualEngineRouter.Accepts(null, change, true))
            throw new InvalidOperationException("Stale or unrelated route accepted");
        if (!CatRtcEngine.MayRejoin(LiveKit.Proto.DisconnectReason.SignalClose) ||
            CatRtcEngine.MayRejoin(LiveKit.Proto.DisconnectReason.DuplicateIdentity) ||
            CatRtcEngine.MayRejoin(LiveKit.Proto.DisconnectReason.ParticipantRemoved) ||
            CatRtcEngine.MayRejoin(LiveKit.Proto.DisconnectReason.ClientInitiated) ||
            CatRtcEngine.MayRejoin(LiveKit.Proto.DisconnectReason.RoomDeleted))
            throw new InvalidOperationException("Unsafe recovery policy");
    }

    private static void VerifyRtpCounters()
    {
        var stats = new CatRtpStatistics();
        var baseline = new CatMediaSample(CatRole.Audience, true);
        CatMediaSample Observe(int tick, ulong bytes, ulong received, long lost)
        {
            var report = new LiveKit.Proto.RtcStats
            {
                InboundRtp = new()
                {
                    Rtc = new() { Id = "a", Timestamp = tick * 1_000_000L },
                    Stream = new() { Kind = "audio", Ssrc = 1 },
                    Received = new() { PacketsReceived = received, PacketsLost = lost, Jitter = 0.006 },
                    Inbound = new() { BytesReceived = bytes }
                }
            };
            return stats.Measure(baseline, new[] {
                new CatRtpStatistics.Report("a", false, Stopwatch.Frequency * tick, new[] { report })
            });
        }
        var first = Observe(1, 1000, 10, 0);
        var next = Observe(2, 17000, 109, 1);
        var reset = Observe(3, 0, 0, 0);
        if (first.RxKbps != null || first.RxLossPct != null || next.RxKbps != 128 ||
            next.RxLossPct != 1 || next.JitterMs != 6 || next.TxKbps != null ||
            reset.RxKbps != null || reset.RxLossPct != null)
            throw new InvalidOperationException("RTP deltas, units or reset handling mismatch");
    }

    internal sealed class StubGateway : HttpMessageHandler
    {
        public required object Response { get; set; }
        public JsonElement Body { get; private set; }
        public string? Path { get; private set; }
        public string? Auth { get; private set; }
        public string? Seat { get; private set; }
        public string? App { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.GetValues("X-Keke-UID").Single() != "1001")
                throw new InvalidOperationException("Missing authenticated user context");
            Path = request.RequestUri?.AbsolutePath;
            Auth = request.Headers.Authorization?.ToString();
            App = request.Headers.TryGetValues("X-CatRTC-App-ID", out var ids) ? ids.Single() : null;
            Seat = request.Headers.TryGetValues("X-Keke-On-Mic", out var seats) ? seats.Single() : null;
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri?.Query != "?room_id=880192" || Path is not ("/client/v2/rtc/route" or "/v2/rtc/route"))
                    throw new InvalidOperationException("Invalid route request");
            }
            else Body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            return new HttpResponseMessage { Content = JsonContent.Create(Response) };
        }
    }

    private static async Task VerifyApplicationAsync()
    {
        const string app = "app10001", user = "1001", room = "880192", media = "app10001:880192";
        var claims = new { sub = user, app_id = app, room_id = room, exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 900,
            video = new { room = media, roomJoin = true } };
        var jwt = "e30." + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(claims))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".test";
        var session = new { provider = "catrtc", route_version = 9, uid = user, app_id = app, room_id = room,
            media_room_id = media, token = jwt, catrtc_config = new { ws_url = "wss://media.example.test" } };
        var handler = new StubGateway { Response = new { code = 0, data = session } };
        using var http = new HttpClient(handler);
        int issued = 0;
        Task<string> Ticket(string uid, string id, CancellationToken ct)
        {
            if (uid != user || id != room) throw new Exception("Provider identity");
            return Task.FromResult("ticket" + ++issued);
        }
        using var gateway = new CatGatewayClient(new Uri("https://gateway.example.test/client"), app, user, Ticket, httpClient: http);
        var cfg = await gateway.FetchJoinConfigAsync(room);
        if (cfg.AppId != app || cfg.RoomId != room || cfg.MediaRoomId != media || handler.App != app ||
            handler.Auth != "Bearer ticket1" || handler.Seat != null) throw new Exception("Invalid app session");
        var sdk = typeof(CatGatewayClient).Assembly;
        var sdkVersion = ((System.Reflection.AssemblyInformationalVersionAttribute?)
            Attribute.GetCustomAttribute(sdk, typeof(System.Reflection.AssemblyInformationalVersionAttribute)))?
            .InformationalVersion.Split('+')[0];
        if (string.IsNullOrEmpty(sdkVersion) || handler.Body.GetProperty("sdk_version").GetString() != sdkVersion ||
            handler.Body.GetProperty("platform").GetString() != "windows")
            throw new InvalidOperationException("SDK identification mismatch at join");
        Console.WriteLine($"PASS Windows join reports SDK {sdkVersion}");
        await gateway.FetchRouteAsync(user, room);
        if (handler.App != app || handler.Auth != "Bearer ticket2") throw new Exception("Route credentials");
        await gateway.ReportFallbackAsync(cfg, 2001, "fixture");
        if (handler.App != app || handler.Auth != "Bearer ticket3") throw new Exception("Fallback credentials");
        await gateway.ReportTelemetryAsync(cfg, "leave", null);
        if (handler.App != app || handler.Auth != "Bearer " + jwt || issued != 3 ||
            handler.Body.GetProperty("room_id").GetString() != room) throw new Exception("Telemetry credentials");
        foreach (var bad in new[] { session with { app_id = "app10002" }, session with { media_room_id = room },
            session with { token = "bad" }, session with { catrtc_config = new { ws_url = "ws://media.example.test" } } })
        {
            handler.Response = new { code = 0, data = bad };
            try { await gateway.FetchJoinConfigAsync(room); throw new Exception("Accepted invalid session"); }
            catch (InvalidOperationException) { }
        }
        try { await gateway.FetchRouteAsync("1002", room); throw new Exception("Wrong user"); }
        catch (ArgumentException) { }
        if (issued != 7 || CatRtcEngine.Matches(cfg, cfg with { AppId = "app10002" }) ||
            CatTokenExpiryMonitor.IsForSession(jwt, user, room, "app10002", media))
            throw new Exception("App session binding");
        try
        {
            using var bad = new CatGatewayClient(new Uri("http://gateway.example.test"), app, user, Ticket, httpClient: http);
            throw new Exception("Accepted cleartext");
        }
        catch (ArgumentException) { }
    }

    private static async Task VerifyGatewayAsync()
    {
        var claims = new
        {
            sub = "1001", exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600,
            video = new { room = "880192", roomJoin = true }
        };
        string token = "e30." + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(claims))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".test";
        var room = new
        {
            provider = "catrtc", route_version = 8, uid = claims.sub, room_id = claims.video.room, token,
            catrtc_config = new { ws_url = "wss://media.example.test", audio_profile = "music_stereo" },
            encryption = new { enabled = true, mode = "aes-128-gcm", key = "fixture-key", salt = "fixture-salt" }
        };
        var handler = new StubGateway { Response = new { code = 0, data = room } };
        using var http = new HttpClient(handler);
        using var gateway = new CatGatewayClient(new Uri("https://gateway.example.test/client"), http);
        var session = await gateway.FetchJoinConfigAsync(room.uid, room.room_id);
        if (handler.Path != "/client/v2/rtc/token" || handler.Seat != null || handler.Auth != null ||
            handler.Body.GetProperty("platform").GetString() != "windows" ||
            session.StereoSupported || session.AudioProfile != CatAudioProfile.MusicStereo || session.EncryptionSalt != room.encryption.salt ||
            session.EncryptionKey != room.encryption.key || session.WsUrl != room.catrtc_config.ws_url)
            throw new InvalidOperationException("Gateway token request or parsed room settings mismatch");

        if (handler.Body.TryGetProperty("preferred_region", out _) || session.NodeId != null || session.Region != null)
            throw new InvalidOperationException("Unexpected legacy gateway placement");
        using var regional = new CatGatewayClient(new Uri("https://gateway.example.test/client"), http)
            { PreferredRegion = "east", Carrier = new string('运', 16) };
        handler.Response = new { code = 0, data = new { room.provider, room.route_version, room.uid, room.room_id, room.token,
            catrtc_config = new { room.catrtc_config.ws_url, room.catrtc_config.audio_profile,
                region = "west", node_id = "node-b" }, room.encryption } };
        var located = await regional.FetchJoinConfigAsync(room.uid, room.room_id);
        if (handler.Body.GetProperty("preferred_region").GetString() != "east" ||
            handler.Body.TryGetProperty("carrier", out _) || located.Region != "west" || located.NodeId != "node-b")
            throw new InvalidOperationException("Placement must respect the gateway decision.");
        try
        {
            using var invalid = new CatGatewayClient(new Uri("https://gateway.example.test"), http) { Carrier = new string('运', 17) };
            throw new InvalidOperationException("Carrier byte length exceeded.");
        }
        catch (ArgumentException) { }

        foreach (bool value in new[] { true, false })
        {
            var grant = new { room.provider, room.route_version, room.uid, room.room_id, room.token,
                catrtc_config = new { room.catrtc_config.ws_url, room.catrtc_config.audio_profile,
                    stereo_supported = value }, room.encryption };
            handler.Response = new { code = 0, data = grant };
            if ((await gateway.FetchJoinConfigAsync(room.uid, room.room_id)).StereoSupported != value)
                throw new InvalidOperationException("Stereo grant was not refreshed.");
        }

        bool refused = false;
        handler.Response = new { code = 0, data = room with { uid = "1002" } };
        try { await gateway.FetchJoinConfigAsync(room.uid, room.room_id, developmentSeat: false); }
        catch (InvalidOperationException) { refused = true; }
        if (!refused || handler.Seat != "false")
            throw new InvalidOperationException("Gateway did not reject mismatched user or lost seat state");

        handler.Response = new { code = 0 };
        int renewals = 0;
        using var business = new CatGatewayClient(new Uri("https://gateway.example.test/client"), http)
        {
            BusinessTicketProvider = _ => Task.FromResult("business-" + ++renewals)
        };
        handler.Response = new { code = 0, data = room };
        var auth = await business.FetchJoinConfigAsync(room.uid, room.room_id, developmentSeat: true);
        if (handler.Seat != null || auth.RouteVersion != 8 || handler.Auth != "Bearer business-1")
            throw new InvalidOperationException("A business request used development controls");
        var route = await business.FetchRouteAsync(room.uid, room.room_id);
        if (route.RouteVersion != 8 || handler.Auth != "Bearer business-2")
            throw new InvalidOperationException("Fresh business ticket required for route");
        var decision = await business.ReportFallbackAsync(auth, 2002, "timeout");
        if (decision.Triggered || handler.Body.GetProperty("route_version").GetInt64() != 8 ||
            handler.Auth != "Bearer business-3")
            throw new InvalidOperationException("Fallback did not send current route and ticket");
        handler.Response = new { code = 0 };
        var sample = new CatMediaSample(CatRole.Broadcaster, false, AudioLevel: 0,
            TxKbps: 133.25, RxLossPct: 0, Route: "speaker", SampleRateHz: 48000,
            DecodedFrames: 48000, RenderedLevel: 42, RenderedFrames: 47040)
        {
            CaptureLevel = 64, BgmState = "playing", BgmPlaying = true,
            BgmPositionMs = 760, BgmLocalVolume = 25, BgmPublishVolume = 50, BgmPublishing = true,
            VoiceEffect = "deep", Reverb = "hall", EarMonitoring = false, TxChannels = 2,
            RequestedChannels = 2, PlayoutChannels = 1,
            SoundCardMode = "direct", SoundCardDirect = false, ExternalInput = true,
            AgcEnabled = false, MusicDetected = true, FeedbackSuppressed = false,
            TxTargetKbps = 96, NetworkState = "strained", NsEnabled = true, ConcealedSamples = 480,
            NeuralNsEnabled = true, JitterBufferMs = 38, JitterTargetMs = 40, RxNackCount = 3, TxRetransmitKbps = 4.5,
            RemoteAudio = new[] { new CatRemoteAudioSample("bob", 48000, 42, true, 75, 0, null) { RxChannels = 2 } }
        };
        await business.ReportTelemetryAsync(session, "stats", sample);
        var body = handler.Body;
        if (body.GetProperty("bgm_state").GetString() != "playing" || !body.GetProperty("bgm_playing").GetBoolean() ||
            body.GetProperty("bgm_position_ms").GetInt32() != 760 || body.GetProperty("bgm_local_volume").GetInt32() != 25 ||
            body.GetProperty("bgm_publish_volume").GetInt32() != 50 || !body.GetProperty("bgm_publishing").GetBoolean() ||
            body.GetProperty("voice_effect").GetString() != "deep" || body.GetProperty("reverb").GetString() != "hall" ||
            body.GetProperty("ear_monitoring").GetBoolean() || body.GetProperty("tx_channels").GetInt32() != 2)
            throw new InvalidOperationException("Music telemetry wire mismatch");
        if (body.GetProperty("sound_card_mode").GetString() != "direct" ||
            body.GetProperty("sound_card_direct").GetBoolean() || !body.GetProperty("external_input").GetBoolean() ||
            body.GetProperty("agc_enabled").GetBoolean() || !body.GetProperty("music_detected").GetBoolean() ||
            body.GetProperty("feedback_suppressed").GetBoolean())
            throw new InvalidOperationException("Sound card wire mismatch");
        if (body.GetProperty("tx_target_kbps").GetInt32() != 96 ||
            body.GetProperty("network_state").GetString() != "strained" ||
            !body.GetProperty("neural_ns_enabled").GetBoolean() || body.GetProperty("rx_nack_count").GetInt64() != 3 ||
            body.GetProperty("jitter_target_ms").GetInt32() != 40 || body.GetProperty("jitter_buffer_ms").GetInt32() != 38 ||
            body.GetProperty("tx_retransmit_kbps").GetDouble() != 4.5 ||
            !body.GetProperty("ns_enabled").GetBoolean() || body.GetProperty("concealed_samples").GetInt64() != 480)
            throw new InvalidOperationException("Adaptive telemetry mismatch");
        var remote = body.GetProperty("remote_audio")[0];
        if (body.GetProperty("requested_channels").GetInt32() != 2 ||
            body.GetProperty("playout_channels").GetInt32() != 1 ||
            remote.GetProperty("rx_channels").GetInt32() != 2 || body.TryGetProperty("channel_fallback", out _))
            throw new InvalidOperationException("Channel telemetry wire mismatch");
        if (renewals != 3 || remote.GetProperty("uid").GetString() != "bob" ||
            remote.GetProperty("decoded_frames").GetInt32() != 48000 ||
            remote.GetProperty("audio_level").GetInt32() != 42 ||
            !remote.GetProperty("muted").GetBoolean() || remote.GetProperty("volume").GetInt32() != 75 ||
            body.GetProperty("capture_level").GetInt32() != 64 ||
            remote.TryGetProperty("rendered_frames", out _))
            throw new InvalidOperationException("Remote audio wire mismatch");
        if (handler.Path != "/client/v2/rtc/telemetry" || handler.Auth != "Bearer " + token ||
            handler.Seat != null || body.GetProperty("event").GetString() != "stats" ||
            body.GetProperty("room_id").GetString() != room.room_id || body.GetProperty("uid").GetString() != room.uid ||
            body.GetProperty("role").GetString() != "broadcaster" || body.GetProperty("muted").GetBoolean() ||
            body.GetProperty("tx_bitrate_kbps").GetDouble() != 133.25 || body.GetProperty("audio_level").GetInt32() != 0 ||
            body.GetProperty("rx_loss_pct").GetDouble() != 0 || body.GetProperty("sample_rate_hz").GetInt32() != 48000 ||
            body.TryGetProperty("rtt_ms", out _) || body.TryGetProperty("rx_bitrate_kbps", out _) ||
            body.TryGetProperty("decoded_frames", out _) || body.TryGetProperty("rendered_level", out _) ||
            body.TryGetProperty("rendered_frames", out _) || body.TryGetProperty("token", out _))
            throw new InvalidOperationException("Telemetry must preserve zero, omit unknowns and keep diagnostics local");

        await gateway.ReportTelemetryAsync(session, "stats", sample with
        {
            SoundCardDirect = true, NsEnabled = false, NeuralNsEnabled = false, AgcEnabled = false,
            MusicDetected = null, FeedbackSuppressed = null
        });
        var direct = handler.Body;
        if (!direct.GetProperty("sound_card_direct").GetBoolean() || direct.GetProperty("agc_enabled").GetBoolean() ||
            direct.TryGetProperty("music_detected", out _) || direct.TryGetProperty("feedback_suppressed", out _))
            throw new InvalidOperationException("Direct capture must omit unobserved detector fields.");

        await gateway.ReportTelemetryAsync(session, "stats", sample with
        {
            PlayoutChannels = null, TxChannels = 1, ChannelFallback = "server",
            SoundCardMode = null, SoundCardDirect = null, ExternalInput = null,
            AgcEnabled = null, MusicDetected = null, FeedbackSuppressed = null,
            TxTargetKbps = null, NetworkState = null, NsEnabled = null, ConcealedSamples = null,
            NeuralNsEnabled = null, JitterBufferMs = null, JitterTargetMs = null, RxNackCount = null, TxRetransmitKbps = null,
            RemoteAudio = new[] { sample.RemoteAudio[0] with { DecodedFrames = 0 } }
        });
        var mono = handler.Body;
        if (mono.GetProperty("channel_fallback").GetString() != "server" ||
            mono.TryGetProperty("playout_channels", out _) ||
            mono.TryGetProperty("sound_card_direct", out _) || mono.TryGetProperty("agc_enabled", out _) ||
            mono.TryGetProperty("music_detected", out _) || mono.TryGetProperty("feedback_suppressed", out _) ||
            mono.TryGetProperty("tx_target_kbps", out _) || mono.TryGetProperty("network_state", out _) ||
            mono.TryGetProperty("neural_ns_enabled", out _) || mono.TryGetProperty("rx_nack_count", out _) ||
            mono.TryGetProperty("jitter_target_ms", out _) || mono.TryGetProperty("jitter_buffer_ms", out _) ||
            mono.TryGetProperty("tx_retransmit_kbps", out _) ||
            mono.TryGetProperty("ns_enabled", out _) || mono.TryGetProperty("concealed_samples", out _) ||
            mono.GetProperty("remote_audio")[0].TryGetProperty("rx_channels", out _))
            throw new InvalidOperationException("Unobserved channels should be absent.");

        await gateway.ReportTelemetryAsync(session, "leave", null);
        if (handler.Body.GetProperty("event").GetString() != "leave" ||
            handler.Body.TryGetProperty("participant_sid", out _) ||
            handler.Body.TryGetProperty("tx_bitrate_kbps", out _) || handler.Body.TryGetProperty("audio_level", out _))
            throw new InvalidOperationException("Leave contained stale metrics");
        if (handler.Body.TryGetProperty("carrier", out _)) throw new InvalidOperationException("Carrier inferred.");
        var call = new CallMeasurements();
        call.Connected();
        var join = call.Stamp(new CatMediaSample(CatRole.Audience, true) { ParticipantSid = "PA_first" });
        if (join is not { SampleSeq: 1, JoinMs: >= 0, FirstAudioMs: null, ReconnectCount: 0 } ||
            !Guid.TryParse(join.CallId, out _) || new CallMeasurements().Stamp(sample).CallId == join.CallId)
            throw new InvalidOperationException("Invalid call identity or initial timing");
        handler.Response = new { code = 0, data = new { rejoin_required = "true" } };
        if (await regional.ReportAndCheckRouteAsync(located, "join", join, default) ||
            handler.Body.GetProperty("participant_sid").GetString() != "PA_first" ||
            handler.Body.GetProperty("sample_seq").GetInt64() != 1 ||
            handler.Body.GetProperty("carrier").GetString() != regional.Carrier ||
            handler.Body.TryGetProperty("first_audio_ms", out _) ||
            handler.Body.TryGetProperty("node_id", out _) || handler.Body.TryGetProperty("region", out _))
            throw new InvalidOperationException("Invalid telemetry join or malformed migration flag accepted.");
        call.Decoded();
        var stats = call.Stamp(sample with { EmittedSamples = 48000, ParticipantSid = join.ParticipantSid });
        handler.Response = new { code = 0, data = new { rejoin_required = true } };
        var delivery = new TelemetryOutbox.Delivery(1760000000000, 2, true);
        if (!await regional.ReportAndCheckRouteAsync(located, "stats", stats, default, delivery) ||
            handler.Body.GetProperty("participant_sid").GetString() != "PA_first" ||
            handler.Body.GetProperty("sampled_at_ms").GetInt64() != delivery.SampledAtMs ||
            handler.Body.GetProperty("upload_attempt").GetInt32() != 2 ||
            !handler.Body.GetProperty("replayed").GetBoolean() ||
            handler.Body.GetProperty("sample_seq").GetInt64() != 2 ||
            handler.Body.GetProperty("emitted_samples").GetInt64() != 48000 ||
            handler.Body.GetProperty("first_audio_ms").GetInt64() < join.JoinMs ||
            handler.Body.GetProperty("reconnect_count").GetInt32() != 0)
            throw new InvalidOperationException("Stats timing or migration acknowledgement missing.");
        call.Recovered();
        call.Connected();
        call.Decoded();
        handler.Response = new { code = 0 };
        var recovered = call.Stamp(stats with { ParticipantSid = "PA_rejoined" });
        if (await regional.ReportAndCheckRouteAsync(located, "stats", recovered, default) ||
            handler.Body.GetProperty("participant_sid").GetString() != "PA_rejoined" ||
            handler.Body.GetProperty("sample_seq").GetInt64() != 3 ||
            handler.Body.GetProperty("call_id").GetString() != join.CallId)
            throw new InvalidOperationException("Reconnect changed logical call or retained old transport.");
        // A backlog predating the reconnect must keep the connection identity at sampling time.
        await regional.ReportAndCheckRouteAsync(located, "stats", stats, default, delivery);
        if (handler.Body.GetProperty("participant_sid").GetString() != "PA_first" ||
            handler.Body.GetProperty("sample_seq").GetInt64() != 2 ||
            !handler.Body.GetProperty("replayed").GetBoolean())
            throw new InvalidOperationException("Replay incorrectly migrated to the new participant.");
        if (await regional.ReportAndCheckRouteAsync(located, "leave", call.Stamp(recovered), default) ||
            handler.Body.GetProperty("participant_sid").GetString() != "PA_rejoined" ||
            handler.Body.GetProperty("sample_seq").GetInt64() != 4 ||
            handler.Body.GetProperty("call_id").GetString() != join.CallId ||
            handler.Body.GetProperty("join_ms").GetInt64() != join.JoinMs ||
            handler.Body.GetProperty("first_audio_ms").GetInt64() != stats.FirstAudioMs ||
            handler.Body.GetProperty("reconnect_count").GetInt32() != 1 ||
            handler.Body.TryGetProperty("emitted_samples", out _) || handler.Body.TryGetProperty("audio_level", out _))
            throw new InvalidOperationException("Leave metadata incorrectly reset or stale media retained.");
        await regional.ReportTelemetryAsync(located, "stats", stats with { ParticipantSid = " " });
        if (handler.Body.TryGetProperty("participant_sid", out _))
            throw new InvalidOperationException("Unknown participant identifier was not omitted.");
        Console.WriteLine("PASS participant SID on join, stats, reconnect, replay and leave");
    }

    private static async Task VerifyRejectedJoinAsync()
    {
        string hdr = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\"}")).TrimEnd('=');
        string body = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"sub\":\"1001\",\"exp\":1797498000}")).TrimEnd('=');
        long? exp = CatTokenExpiryMonitor.ParseExpirationUnix($"{hdr}.{body}.sig");
        if (exp != 1797498000L)
            throw new InvalidOperationException($"Expected exp 1797498000, got {exp}");

        await using var engine = new CatRtcEngine();
        bool joined = false;
        engine.OnJoinedRoom += (_, _, _) => joined = true;
        var config = new CatRtcConfig("catrtc", "880192", "1001", "invalid", null);
        if (await engine.JoinRoomAudioAsync(config) == CatErrorCode.Ok || joined ||
            await engine.SetRoleTypeAsync(CatRole.Broadcaster))
            throw new InvalidOperationException("Invalid offline sessions must not join or acquire a seat");
    }
}
