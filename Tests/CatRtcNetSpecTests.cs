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
    public static async Task RunAllSelfChecksAsync()
    {
        VerifySoftLimiterAndDualBusIsolation();
        VerifyVoice80HzHpfAndStudioDirectBypass();
        VerifyAes128GcmFrameCryptorAndSdpRewriter();
        VerifyRoomPlayout();
        EchoCancellationTests.Run();
        VerifyRtpCounters();
        await VerifyGatewayAsync().ConfigureAwait(false);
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

    private sealed class StubGateway : HttpMessageHandler
    {
        public required object Response { get; set; }
        public JsonElement Body { get; private set; }
        public string? Path { get; private set; }
        public string? Auth { get; private set; }
        public string? Seat { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post || request.Headers.GetValues("X-Keke-UID").Single() != "1001")
                throw new InvalidOperationException("Missing authenticated user context");
            Path = request.RequestUri?.AbsolutePath;
            Auth = request.Headers.Authorization?.ToString();
            Seat = request.Headers.TryGetValues("X-Keke-On-Mic", out var seats) ? seats.Single() : null;
            Body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            return new HttpResponseMessage { Content = JsonContent.Create(Response) };
        }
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
            provider = "catrtc", uid = claims.sub, room_id = claims.video.room, token,
            catrtc_config = new { ws_url = "wss://media.example.test", audio_profile = "music_stereo" },
            encryption = new { enabled = true, mode = "aes-128-gcm", key = "fixture-key", salt = "fixture-salt" }
        };
        var handler = new StubGateway { Response = new { code = 0, data = room } };
        using var http = new HttpClient(handler);
        using var gateway = new CatGatewayClient(new Uri("https://gateway.example.test/client"), http);
        var session = await gateway.FetchJoinConfigAsync(room.uid, room.room_id);
        if (handler.Path != "/client/v2/rtc/token" || handler.Seat != null || handler.Auth != null ||
            handler.Body.GetProperty("platform").GetString() != "windows" ||
            session.AudioProfile != CatAudioProfile.MusicStereo || session.EncryptionSalt != room.encryption.salt ||
            session.EncryptionKey != room.encryption.key || session.WsUrl != room.catrtc_config.ws_url)
            throw new InvalidOperationException("Gateway token request or parsed room settings mismatch");

        bool refused = false;
        handler.Response = new { code = 0, data = room with { uid = "1002" } };
        try { await gateway.FetchJoinConfigAsync(room.uid, room.room_id, developmentSeat: false); }
        catch (InvalidOperationException) { refused = true; }
        if (!refused || handler.Seat != "false")
            throw new InvalidOperationException("Gateway did not reject mismatched user or lost seat state");

        handler.Response = new { code = 0 };
        var sample = new CatMediaSample(CatRole.Broadcaster, false, AudioLevel: 0,
            TxKbps: 133.25, RxLossPct: 0, Route: "speaker", SampleRateHz: 48000,
            DecodedFrames: 48000, RenderedLevel: 42, RenderedFrames: 47040);
        await gateway.ReportTelemetryAsync(session, "stats", sample);
        var body = handler.Body;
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

        await gateway.ReportTelemetryAsync(session, "leave", null);
        if (handler.Body.GetProperty("event").GetString() != "leave" ||
            handler.Body.TryGetProperty("tx_bitrate_kbps", out _) || handler.Body.TryGetProperty("audio_level", out _))
            throw new InvalidOperationException("Leave contained stale metrics");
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
