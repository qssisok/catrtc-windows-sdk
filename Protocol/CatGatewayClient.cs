// CatGatewayClient.cs
// Windows C# (.NET 8) 对接 catrtc-gateway 的 token、fallback 和 telemetry 接口、
// JWT 提前 120s 续期定时器及双引擎 (< 1.5s) 无感热降级路由器。权威规范见 kb/01 与 kb/03。

using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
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
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly Uri _baseUri;
    private readonly HttpClient _http;
    private readonly bool _disposeHttp;

    public CatGatewayClient(Uri baseUri, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        if (!baseUri.IsAbsoluteUri || baseUri.Scheme is not ("https" or "http") ||
            baseUri.Query.Length > 0 || baseUri.Fragment.Length > 0 || baseUri.UserInfo.Length > 0)
            throw new ArgumentException("Expected an HTTP(S) gateway base URL.", nameof(baseUri));

        _baseUri = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/");
        _disposeHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(4)
        };
    }

    private HttpRequestMessage Request(string path, string uid, string roomId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, path));
        req.Headers.Add("X-Keke-UID", uid);
        return req;
    }

    /// <summary>Production seat grants belong to the business service. Only an isolated development gateway honors developmentSeat.</summary>
    public async Task<CatRtcConfig> FetchJoinConfigAsync(
        string uid,
        string roomId,
        string scene = "party_voice",
        string? deviceModel = null,
        string? osVersion = null,
        bool preferSoundCard = false,
        bool isHost = false,
        CancellationToken ct = default,
        bool? developmentSeat = null)
    {
        using var req = Request("v2/rtc/token", uid, roomId);
        if (isHost) req.Headers.Add("X-Keke-Is-Host", "true");
        if (developmentSeat.HasValue) req.Headers.Add("X-Keke-On-Mic", developmentSeat.Value ? "true" : "false");
        req.Content = JsonContent.Create(new
        {
            room_id = roomId,
            scene,
            platform = "windows",
            sdk_version = typeof(CatGatewayClient).Assembly.GetName().Version!.ToString(3),
            device_model = deviceModel,
            os_version = osVersion ?? RuntimeInformation.OSDescription,
            prefer_sound_card = preferSoundCard
        }, options: WireOptions);

        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var env = await resp.Content.ReadFromJsonAsync<GatewayEnvelope<TokenDataDto>>(cancellationToken: ct).ConfigureAwait(false);
        if (env?.Code != 0 || env.Data is null)
            throw new InvalidOperationException($"Token request rejected (code {env?.Code}).");
        return env.Data.ToRtcConfig(uid, roomId);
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
        using var req = Request("v2/rtc/fallback", uid, roomId);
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
        if (env?.Code != 0 || env.Data is null)
        {
            return new CatFallbackDecision(false, "catrtc", "empty_response", null);
        }
        return new CatFallbackDecision(
            env.Data.FallbackTriggered,
            env.Data.Provider,
            env.Data.Reason,
            env.Data.Session?.ToRtcConfig(uid, roomId));
    }

    /// <summary>
    /// Report a connected session using its current room token. Supply a snapshot on join
    /// and stats. The caller serializes events and handles upload failures off the audio thread.
    /// </summary>
    public async Task ReportTelemetryAsync(
        CatRtcConfig session, string evt, CatMediaSample? sample, CancellationToken ct = default)
    {
        if (session.Provider != "catrtc" || string.IsNullOrWhiteSpace(session.Token))
            throw new ArgumentException("CatRTC room token required.", nameof(session));
        if (evt is not ("join" or "stats" or "leave"))
            throw new ArgumentOutOfRangeException(nameof(evt));
        if (evt == "leave") sample = null;
        else ArgumentNullException.ThrowIfNull(sample);

        using var req = Request("v2/rtc/telemetry", session.Uid, session.RoomId);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        req.Content = JsonContent.Create(new
        {
            room_id = session.RoomId,
            uid = session.Uid,
            @event = evt,
            role = sample?.Role switch
            {
                CatRole.Broadcaster => "broadcaster",
                CatRole.Audience => "audience",
                null => null,
                _ => throw new ArgumentOutOfRangeException(nameof(sample))
            },
            muted = sample?.Muted,
            audio_level = sample?.AudioLevel,
            bgm_playing = sample?.BgmPlaying,
            rtt_ms = sample?.RttMs,
            jitter_ms = sample?.JitterMs,
            tx_loss_pct = sample?.TxLossPct,
            rx_loss_pct = sample?.RxLossPct,
            tx_bitrate_kbps = sample?.TxKbps,
            rx_bitrate_kbps = sample?.RxKbps,
            audio_session_mode = sample?.AudioMode,
            audio_input = sample?.Input,
            sample_rate_hz = sample?.SampleRateHz,
            audio_route = sample?.Route,
            aec_enabled = sample?.AecEnabled,
            audio_profile = session.AudioProfile switch
            {
                CatAudioProfile.VoiceChat => "voice_chat",
                CatAudioProfile.MusicStereo => "music_stereo",
                CatAudioProfile.StudioDirect => "studio_direct",
                _ => throw new ArgumentOutOfRangeException(nameof(session))
            },
            platform = "windows",
            os_version = RuntimeInformation.OSDescription,
            network_type = sample?.Network
        }, options: WireOptions);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var ack = await resp.Content.ReadFromJsonAsync<GatewayEnvelope<JsonElement>>(cancellationToken: ct).ConfigureAwait(false);
        if (ack?.Code != 0) throw new InvalidOperationException($"Telemetry rejected (code {ack?.Code}).");
    }

    public void Dispose()
    {
        if (_disposeHttp) _http.Dispose();
    }

    private sealed class GatewayEnvelope<T>
    {
        [JsonPropertyName("code")] public int Code { get; set; } = -1;
        [JsonPropertyName("data")] public T? Data { get; set; }
    }

    private sealed class TokenDataDto
    {
        [JsonPropertyName("provider")] public string Provider { get; set; } = "";
        [JsonPropertyName("room_id")] public string RoomId { get; set; } = "";
        [JsonPropertyName("uid")] public string Uid { get; set; } = "";
        [JsonPropertyName("token")] public string Token { get; set; } = "";
        [JsonPropertyName("catrtc_config")] public CatCfgDto? CatConfig { get; set; }
        [JsonPropertyName("encryption")] public EncDto? Encryption { get; set; }

        private static bool IsSignalEndpoint(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme is "ws" or "wss" && uri.Host.Length > 0 && uri.UserInfo.Length == 0;

        public CatRtcConfig ToRtcConfig(string uid, string roomId)
        {
            if (Uid != uid || RoomId != roomId || Provider is not ("catrtc" or "agora") ||
                string.IsNullOrWhiteSpace(Token))
                throw new InvalidOperationException("Invalid session or mismatched room identity.");
            if (Provider == "catrtc")
            {
                if (!IsSignalEndpoint(CatConfig?.WsUrl) ||
                    (CatConfig?.BackupWsUrl is { Length: > 0 } backup && !IsSignalEndpoint(backup)))
                    throw new InvalidOperationException("Invalid CatRTC signaling endpoint.");
                if (!CatTokenExpiryMonitor.IsForSession(Token, uid, roomId))
                    throw new InvalidOperationException("Expired or mismatched room token.");
            }

            CatAudioProfile prof = CatConfig?.AudioProfile switch
            {
                "voice_chat" => CatAudioProfile.VoiceChat,
                "studio_direct" => CatAudioProfile.StudioDirect,
                _ => CatAudioProfile.MusicStereo
            };
            bool encOn = Encryption?.Enabled == true;
            if (encOn && (Encryption!.Mode is not (null or "aes-128-gcm") ||
                string.IsNullOrWhiteSpace(Encryption.Key) || string.IsNullOrWhiteSpace(Encryption.Salt)))
                throw new InvalidOperationException("Missing or unsupported room encryption settings.");

            return new CatRtcConfig(
                Provider: Provider,
                RoomId: RoomId,
                Uid: Uid,
                Token: Token,
                WsUrl: CatConfig?.WsUrl,
                BackupWsUrl: CatConfig?.BackupWsUrl,
                AudioProfile: prof,
                EncryptionKey: encOn ? Encryption?.Key : null,
                EncryptionSalt: encOn ? Encryption?.Salt : null);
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
        [JsonPropertyName("mode")] public string? Mode { get; set; }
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
    private readonly object _sync = new();
    private Timer? _timer;

    // Only read JWT hints locally. Authority to join or publish remains with the gateway and SFU.
    private sealed record Grant(
        [property: JsonPropertyName("room")] string? Room,
        [property: JsonPropertyName("roomJoin")] bool RoomJoin);
    private sealed record Claims(
        [property: JsonPropertyName("exp")] long? Expiration,
        [property: JsonPropertyName("sub")] string? Subject,
        [property: JsonPropertyName("video")] Grant? Video);

    private static Claims? ParseClaims(string jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt)) return null;
        string[] parts = jwt.Split('.');
        if (parts.Length != 3 || parts[0].Length == 0 || parts[2].Length == 0) return null;
        try
        {
            string b64 = parts[1].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            return JsonSerializer.Deserialize<Claims>(Convert.FromBase64String(b64));
        }
        catch (FormatException) { return null; }
        catch (JsonException) { return null; }
    }

    public static long? ParseExpirationUnix(string jwt) => ParseClaims(jwt)?.Expiration;

    internal static bool IsForSession(string jwt, string uid, string roomId) =>
        ParseClaims(jwt) is { Expiration: long exp, Subject: string subject,
            Video: { RoomJoin: true, Room: string room } } &&
        exp > DateTimeOffset.UtcNow.ToUnixTimeSeconds() && uid == subject && roomId == room;

    public void Schedule(string jwt, Action onWillExpire)
    {
        ArgumentNullException.ThrowIfNull(onWillExpire);
        var expiry = ParseExpirationUnix(jwt);
        lock (_sync)
        {
            _timer?.Dispose();
            _timer = null;
            if (expiry is not long exp || exp < 0 || exp > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                return;

            long due = (exp - PreExpiryLeadSeconds) * 1000L;
            long Remaining() => due - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // The timer API cannot accept due times above UInt32.MaxValue - 1 ms.
            long DelayMs() => Math.Clamp(Remaining(), 20L, uint.MaxValue - 1L);

            Timer? timer = null;
            timer = new Timer(_ =>
            {
                lock (_sync)
                {
                    // A callback queued before a refresh must not cancel the replacement timer.
                    if (timer == null || !ReferenceEquals(_timer, timer)) return;
                    if (Remaining() > 0)
                    {
                        timer.Change(DelayMs(), Timeout.Infinite);
                        return;
                    }
                    _timer = null;
                    timer.Dispose();
                }
                onWillExpire();
            }, null, Timeout.Infinite, Timeout.Infinite);
            _timer = timer;
            timer.Change(DelayMs(), Timeout.Infinite);
        }
    }

    public void Cancel()
    {
        lock (_sync)
        {
            _timer?.Dispose();
            _timer = null;
        }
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
