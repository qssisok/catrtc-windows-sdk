// CatGatewayClient.cs
// Windows C# (.NET 8) 对接 catrtc-gateway HTTP 契约 (POST /v2/rtc/token & POST /v2/rtc/fallback)、
// JWT 提前 120s 续期定时器及双引擎 (< 1.5s) 无感热降级路由器。权威规范见 kb/01 与 kb/03。

using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Keke.CatRTC.Net.Protocol;

public sealed record CatFallbackDecision(
    bool Triggered,
    string Provider,
    string Reason,
    CatRtcConfig? NewSession);

public sealed class CatGatewayClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _disposeHttp;

    public CatGatewayClient(Uri baseUri, HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _http.BaseAddress ??= baseUri;
            _disposeHttp = false;
        }
        else
        {
            _http = new HttpClient { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(4) };
            _disposeHttp = true;
        }
    }

    public async Task<CatRtcConfig> FetchJoinConfigAsync(
        string uid,
        string roomId,
        string scene = "party_voice",
        string deviceModel = "Windows-PC",
        string osVersion = "Win11",
        bool preferSoundCard = true,
        bool isHost = false,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v2/rtc/token");
        req.Headers.Add("X-Keke-UID", uid);
        if (isHost) req.Headers.Add("X-Keke-Is-Host", "true");
        req.Content = JsonContent.Create(new
        {
            room_id = roomId,
            scene,
            platform = "windows",
            sdk_version = "1.0.0",
            device_model = deviceModel,
            os_version = osVersion,
            prefer_sound_card = preferSoundCard
        });

        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var env = await resp.Content.ReadFromJsonAsync<GatewayEnvelope<TokenDataDto>>(cancellationToken: ct).ConfigureAwait(false);
        if (env is null || env.Code != 0 || env.Data is null)
        {
            throw new InvalidOperationException($"catrtc-gateway /v2/rtc/token error: code={env?.Code} msg={env?.Message}");
        }
        return env.Data.ToRtcConfig();
    }

    public async Task<CatFallbackDecision> ReportFallbackAsync(
        string uid,
        string roomId,
        int errorCode,
        string detail,
        int rttMs = -1,
        bool isHost = false,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v2/rtc/fallback");
        req.Headers.Add("X-Keke-UID", uid);
        if (isHost) req.Headers.Add("X-Keke-Is-Host", "true");
        req.Content = JsonContent.Create(new
        {
            room_id = roomId,
            error_code = errorCode,
            detail,
            rtt_ms = rttMs
        });

        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var env = await resp.Content.ReadFromJsonAsync<GatewayEnvelope<FallbackDataDto>>(cancellationToken: ct).ConfigureAwait(false);
        if (env?.Data is null)
        {
            return new CatFallbackDecision(false, "catrtc", "empty_response", null);
        }
        return new CatFallbackDecision(
            env.Data.FallbackTriggered,
            env.Data.Provider,
            env.Data.Reason,
            env.Data.Session?.ToRtcConfig());
    }

    public async Task ReportTelemetryAsync(
        string uid,
        string roomId,
        string evt = "stats",
        string role = "broadcaster",
        bool muted = false,
        int audioLevel = 0,
        bool bgmPlaying = false,
        int rttMs = 18,
        int jitterMs = 2,
        double txLossPct = 0.0,
        double rxLossPct = 0.0,
        double txBitrateKbps = 192.0,
        double rxBitrateKbps = 128.0,
        string audioRoute = "usb_soundcard",
        bool aecEnabled = false,
        string audioProfile = "studio_direct",
        string deviceModel = "Windows-PC",
        string osVersion = "Win11",
        string networkType = "ethernet",
        CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "v2/rtc/telemetry");
            req.Headers.Add("X-Keke-UID", uid);
            req.Content = JsonContent.Create(new
            {
                room_id = roomId,
                uid,
                @event = evt,
                role,
                muted,
                audio_level = audioLevel,
                bgm_playing = bgmPlaying,
                rtt_ms = rttMs,
                jitter_ms = jitterMs,
                tx_loss_pct = txLossPct,
                rx_loss_pct = rxLossPct,
                tx_bitrate_kbps = txBitrateKbps,
                rx_bitrate_kbps = rxBitrateKbps,
                audio_route = audioRoute,
                aec_enabled = aecEnabled,
                audio_profile = audioProfile,
                platform = "windows",
                device_model = deviceModel,
                os_version = osVersion,
                network_type = networkType
            });
            using HttpResponseMessage _ = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch
        {
            // Telemetry is best-effort and must never interrupt real-time audio.
        }
    }

    public void Dispose()
    {
        if (_disposeHttp) _http.Dispose();
    }

    private sealed class GatewayEnvelope<T>
    {
        [JsonPropertyName("code")] public int Code { get; set; }
        [JsonPropertyName("message")] public string Message { get; set; } = "";
        [JsonPropertyName("data")] public T? Data { get; set; }
    }

    private sealed class TokenDataDto
    {
        [JsonPropertyName("provider")] public string Provider { get; set; } = "catrtc";
        [JsonPropertyName("room_id")] public string RoomId { get; set; } = "";
        [JsonPropertyName("uid")] public string Uid { get; set; } = "";
        [JsonPropertyName("token")] public string Token { get; set; } = "";
        [JsonPropertyName("catrtc_config")] public CatCfgDto? CatConfig { get; set; }
        [JsonPropertyName("encryption")] public EncDto? Encryption { get; set; }

        public CatRtcConfig ToRtcConfig()
        {
            CatAudioProfile prof = CatConfig?.AudioProfile switch
            {
                "voice_chat" => CatAudioProfile.VoiceChat,
                "music_stereo" => CatAudioProfile.MusicStereo,
                _ => CatAudioProfile.StudioDirect
            };
            bool encOn = Encryption?.Enabled == true;
            return new CatRtcConfig(
                Provider: Provider,
                RoomId: RoomId,
                Uid: Uid,
                Token: Token,
                WsUrl: CatConfig?.WsUrl,
                BackupWsUrl: CatConfig?.BackupWsUrl,
                AudioProfile: prof,
                EncryptionKey: encOn ? Encryption?.Key : null,
                EncryptionSalt: encOn ? (Encryption?.Salt ?? "keke_rtc_salt_v1") : null);
        }
    }

    private sealed class CatCfgDto
    {
        [JsonPropertyName("ws_url")] public string? WsUrl { get; set; }
        [JsonPropertyName("backup_ws_url")] public string? BackupWsUrl { get; set; }
        [JsonPropertyName("audio_profile")] public string? AudioProfile { get; set; }
    }

    private sealed class EncDto
    {
        [JsonPropertyName("enabled")] public bool Enabled { get; set; }
        [JsonPropertyName("key")] public string? Key { get; set; }
        [JsonPropertyName("salt")] public string? Salt { get; set; }
    }

    private sealed class FallbackDataDto
    {
        [JsonPropertyName("fallback_triggered")] public bool FallbackTriggered { get; set; }
        [JsonPropertyName("provider")] public string Provider { get; set; } = "catrtc";
        [JsonPropertyName("reason")] public string Reason { get; set; } = "";
        [JsonPropertyName("session")] public TokenDataDto? Session { get; set; }
    }
}

public sealed class CatTokenExpiryMonitor : IDisposable
{
    public const int PreExpiryLeadSeconds = 120;
    private Timer? _timer;

    public static long? ParseExpirationUnix(string jwt)
    {
        string[] parts = jwt.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            string b64 = parts[1].Replace('-', '+').Replace('_', '/');
            int pad = (4 - (b64.Length % 4)) % 4;
            if (pad > 0) b64 += new string('=', pad);
            byte[] jsonBytes = Convert.FromBase64String(b64);
            using var doc = JsonDocument.Parse(jsonBytes);
            if (doc.RootElement.TryGetProperty("exp", out JsonElement expEl) && expEl.TryGetInt64(out long exp))
            {
                return exp;
            }
        }
        catch { /* non-JWT token (e.g. Agora 007 token) */ }
        return null;
    }

    public void Schedule(string jwt, Action onWillExpire)
    {
        Cancel();
        long? expUnix = ParseExpirationUnix(jwt);
        if (expUnix is null) return;

        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long delayMs = Math.Max(20L, ((expUnix.Value - PreExpiryLeadSeconds) - nowUnix) * 1000L);
        _timer = new Timer(_ =>
        {
            Cancel();
            onWillExpire();
        }, null, delayMs, Timeout.Infinite);
    }

    public void Cancel()
    {
        _timer?.Dispose();
        _timer = null;
    }

    public void Dispose() => Cancel();
}

/// <summary>
/// Windows 双引擎透明路由器：支持根据房间 provider 自动选择 CatRTC 或声网引擎，并在收到 IM CMD_RTC_SWITCH_PROVIDER 时 &lt;1.5s 无感热切。
/// </summary>
public sealed class CatRtcDualEngineRouter : IAsyncDisposable
{
    private readonly ICatRtcEngine _catEngine;
    private readonly ICatRtcEngine _agoraEngine;

    public string ActiveProvider { get; private set; } = "catrtc";
    public ICatRtcEngine CurrentEngine => ActiveProvider == "catrtc" ? _catEngine : _agoraEngine;

    public CatRtcDualEngineRouter(ICatRtcEngine catEngine, ICatRtcEngine agoraEngine)
    {
        _catEngine = catEngine;
        _agoraEngine = agoraEngine;
    }

    public async Task<int> JoinRoomAsync(CatRtcConfig config)
    {
        if (!string.Equals(ActiveProvider, config.Provider, StringComparison.OrdinalIgnoreCase))
        {
            ICatRtcEngine prev = CurrentEngine;
            ActiveProvider = config.Provider.ToLowerInvariant();
            await prev.LeaveChannelAsync().ConfigureAwait(false);
        }
        return await CurrentEngine.JoinRoomAudioAsync(config).ConfigureAwait(false);
    }

    public async Task<int> HotSwitchProviderAsync(CatRtcConfig newSession, CatRole role, bool isMicMuted)
    {
        ICatRtcEngine oldEngine = CurrentEngine;
        ActiveProvider = newSession.Provider.ToLowerInvariant();
        await oldEngine.LeaveChannelAsync().ConfigureAwait(false);

        int code = await CurrentEngine.JoinRoomAudioAsync(newSession).ConfigureAwait(false);
        if (code == CatErrorCode.Ok && role == CatRole.Broadcaster)
        {
            if (await CurrentEngine.SetRoleTypeAsync(CatRole.Broadcaster).ConfigureAwait(false))
            {
                CurrentEngine.SetMuteLocalAudioStream(isMicMuted);
            }
        }
        return code;
    }

    public async ValueTask DisposeAsync()
    {
        await _catEngine.DisposeAsync().ConfigureAwait(false);
        await _agoraEngine.DisposeAsync().ConfigureAwait(false);
    }
}
