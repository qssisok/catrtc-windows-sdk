// CatGatewayClient.cs
// Windows C# (.NET 8) 对接 catrtc-gateway 的 token、fallback 和 telemetry 接口、
// JWT 提前 120s 续期定时器及双引擎房间路由器。权威规范见 kb/01 与 kb/03。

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
    CatRtcConfig? NewSession)
{
    public long RouteVersion { get; init; }
}

public sealed record CatRoomRoute(string RoomId, string Provider, long RouteVersion);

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
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            RequestHeaderEncodingSelector = (header, _) =>
                header.Equals("X-Keke-UID", StringComparison.OrdinalIgnoreCase) ? System.Text.Encoding.UTF8 : null
        })
        {
            Timeout = TimeSpan.FromSeconds(4)
        };
    }

    public string? AppId { get; }
    public string? UserId { get; }
    private readonly Func<string, string, CancellationToken, Task<string>>? _appProvider;
    private readonly bool _development;

    /// <summary>Bind a gateway to one application and one user. The host supplies short-lived
    /// room tickets issued by its server. Never include an AppSecret in the client.</summary>
    public CatGatewayClient(Uri baseUri, string appId, string uid,
        Func<string, string, CancellationToken, Task<string>> tokenProvider,
        bool allowInsecureDevelopment = false, HttpClient? httpClient = null) : this(baseUri, httpClient)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        ArgumentNullException.ThrowIfNull(tokenProvider);
        if (appId.Length is < 8 or > 32 || !appId.All(char.IsAsciiLetterOrDigit) ||
            uid.Any(char.IsControl) || uid.Trim() != uid)
            throw new ArgumentException("Invalid CatRTC app or user identity.");
        if (!allowInsecureDevelopment && baseUri.Scheme != "https")
            throw new ArgumentException("Use HTTPS for the application gateway.", nameof(baseUri));
        (AppId, UserId, _appProvider, _development) = (appId, uid, tokenProvider, allowInsecureDevelopment);
    }

    private readonly BusinessRoomTicket? _businessTicket;

    /// <summary>Business room bound by FromBusinessToken, or null for the existing provider-based clients.</summary>
    public string? BusinessRoomId => _businessTicket?.Room;

    /// <summary>Use an HTTPS origin, public AppID and raw short-lived business JWT from the host server.
    /// The gateway verifies credentials and grants access. Plain HTTP is for isolated development only.</summary>
    public static CatGatewayClient FromBusinessToken(Uri baseUri, string appId, string businessToken,
        bool allowInsecureDevelopment = false)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        // Check the original path too. Uri may already have reduced /prefix/.. to /.
        var url = baseUri.OriginalString;
        var authority = url.EndsWith('/') ? url[..^1] : url;
        if (!baseUri.IsAbsoluteUri || (baseUri.Scheme != "https" && !(allowInsecureDevelopment && baseUri.Scheme == "http")) ||
            !url.StartsWith(baseUri.Scheme + "://", StringComparison.OrdinalIgnoreCase) ||
            url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '@' or '\\' or '?' or '#') ||
            baseUri.Host.Length == 0 || baseUri.Port == 0 || baseUri.AbsolutePath != "/" ||
            authority.AsSpan(baseUri.Scheme.Length + 3).Contains('/') || authority.EndsWith(':'))
            throw new ArgumentException("Expected a gateway origin without a path or credentials.", nameof(baseUri));
        if (appId is not { Length: >= 8 and <= 32 } || !appId.All(char.IsAsciiLetterOrDigit))
            throw new ArgumentException("Invalid CatRTC AppID.", nameof(appId));
        var ticket = BusinessRoomTicket.Read(appId, businessToken)
            ?? throw new ArgumentException("Invalid or expired business ticket.", nameof(businessToken));
        return new CatGatewayClient(baseUri, appId, ticket, allowInsecureDevelopment);
    }

    internal CatGatewayClient(Uri baseUri, string appId, BusinessRoomTicket ticket, bool development,
        HttpClient? httpClient = null)
        : this(baseUri, appId, ticket.Uid, ticket.ProvideAsync, development, httpClient) => _businessTicket = ticket;

    /// <summary>Replace the business ticket for the same app, user, room and scene.
    /// On success call CatRtcEngine.RenewTokenAsync to exchange the new ticket for media credentials.</summary>
    public bool UpdateBusinessToken(string businessToken) => _businessTicket?.Update(AppId!, businessToken) == true;

    internal bool Owns(CatRtcConfig session) => session.AppId == AppId &&
        (BusinessRoomId == null || BusinessRoomId == session.RoomId) &&
        (AppId == null || UserId == session.Uid && !string.IsNullOrWhiteSpace(session.MediaRoomId));

    /// <summary>Exchange the current business ticket for this room. Repeat before expiry.</summary>
    public Task<CatRtcConfig> FetchJoinConfigAsync(string roomId, CancellationToken ct = default) =>
        FetchJoinConfigAsync(UserId ?? throw new InvalidOperationException("Bind an app and user first."), roomId, ct: ct);

    /// <summary>Request a fresh business ticket for each token, fallback and route query.
    /// The room JWT is used exclusively for media and telemetry.</summary>
    public Func<CancellationToken, Task<string>>? BusinessTicketProvider { get; init; }

    /// <summary>Optional new-room placement hint. Existing rooms follow the server lease.</summary>
    public string? PreferredRegion { get; init; }

    private readonly string? _carrier;

    /// <summary>Optional, consented carrier brand from the host. Never inferred from IP, device or route.</summary>
    public string? Carrier
    {
        get => _carrier;
        init
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            string label = value.Trim();
            if (label.Any(char.IsControl) || System.Text.Encoding.UTF8.GetByteCount(label) > 48)
                throw new ArgumentException("Carrier must be a single label of at most 48 UTF-8 bytes.", nameof(Carrier));
            _carrier = label;
        }
    }

    private async Task AuthorizeAsync(HttpRequestMessage req, string roomId, CancellationToken ct)
    {
        if (_appProvider == null && BusinessTicketProvider == null) return;
        if (!_development && _baseUri.Scheme != "https" && !_baseUri.IsLoopback)
            throw new InvalidOperationException("Business tickets require an HTTPS endpoint.");
        string ticket = _appProvider == null
            ? await BusinessTicketProvider!(ct).ConfigureAwait(false)
            : await _appProvider(UserId!, roomId, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(ticket) || ticket.Any(c => c is < '!' or > '~'))
            throw new InvalidOperationException("Business ticket unavailable.");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ticket);
    }

    public async Task<CatRoomRoute> FetchRouteAsync(string uid, string roomId, CancellationToken ct = default)
    {
        using var req = Request($"v2/rtc/route?room_id={Uri.EscapeDataString(roomId)}", uid, roomId);
        req.Method = HttpMethod.Get;
        await AuthorizeAsync(req, roomId, ct).ConfigureAwait(false);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var result = await resp.Content.ReadFromJsonAsync<GatewayEnvelope<RouteDto>>(cancellationToken: ct).ConfigureAwait(false);
        if (result?.Code != 0 || result.Data is not { } route || route.RoomId != roomId || route.AppId != AppId ||
            route.RouteVersion < 0 || route.Provider is not ("catrtc" or "agora"))
            throw new InvalidOperationException("Invalid room route.");
        return new CatRoomRoute(roomId, route.Provider, route.RouteVersion);
    }

    private HttpRequestMessage Request(string path, string uid, string roomId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        if (AppId != null && UserId != uid) throw new ArgumentException("User does not match this application client.");
        if (BusinessRoomId != null && BusinessRoomId != roomId)
            throw new ArgumentException("Room does not match this business ticket.", nameof(roomId));
        var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, path));
        if (AppId != null) req.Headers.Add("X-CatRTC-App-ID", AppId);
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
        await AuthorizeAsync(req, roomId, ct).ConfigureAwait(false);
        if (AppId == null && BusinessTicketProvider == null && isHost) req.Headers.Add("X-Keke-Is-Host", "true");
        if (AppId == null && BusinessTicketProvider == null && developmentSeat.HasValue) req.Headers.Add("X-Keke-On-Mic", developmentSeat.Value ? "true" : "false");
        req.Content = JsonContent.Create(new
        {
            room_id = roomId,
            scene = _businessTicket?.Scene ?? scene,
            platform = "windows",
            sdk_version = (Attribute.GetCustomAttribute(typeof(CatGatewayClient).Assembly,
                typeof(System.Reflection.AssemblyInformationalVersionAttribute)) as System.Reflection.AssemblyInformationalVersionAttribute)?
                .InformationalVersion.Split('+')[0] ?? typeof(CatGatewayClient).Assembly.GetName().Version!.ToString(3),
            device_model = deviceModel,
            os_version = osVersion ?? RuntimeInformation.OSDescription,
            preferred_region = string.IsNullOrWhiteSpace(PreferredRegion) ? null : PreferredRegion.Trim(),
            prefer_sound_card = preferSoundCard
        }, options: WireOptions);

        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var env = await resp.Content.ReadFromJsonAsync<GatewayEnvelope<TokenDataDto>>(cancellationToken: ct).ConfigureAwait(false);
        if (env?.Code != 0 || env.Data is null)
            throw new InvalidOperationException($"Token request rejected (code {env?.Code}).");
        return env.Data.ToRtcConfig(uid, roomId, AppId, _development);
    }

    public Task<CatFallbackDecision> ReportFallbackAsync(CatRtcConfig config, int errorCode, string detail,
        int rttMs = -1, CancellationToken ct = default)
    {
        if (_businessTicket != null && !Owns(config))
            throw new ArgumentException("Session does not match this business ticket.", nameof(config));
        return ReportFallbackCoreAsync(config.Uid, config.RoomId, config.RouteVersion, errorCode, detail, rttMs, false, ct);
    }

    public Task<CatFallbackDecision> ReportFallbackAsync(
        string uid,
        string roomId,
        int errorCode,
        string detail,
        int rttMs = -1,
        bool isHost = false,
        CancellationToken ct = default)
        => ReportFallbackCoreAsync(uid, roomId, null, errorCode, detail, rttMs, isHost, ct);

    private async Task<CatFallbackDecision> ReportFallbackCoreAsync(string uid, string roomId, long? version,
        int errorCode, string detail, int rttMs, bool isHost, CancellationToken ct)
    {
        version ??= (await FetchRouteAsync(uid, roomId, ct).ConfigureAwait(false)).RouteVersion;
        using var req = Request("v2/rtc/fallback", uid, roomId);
        await AuthorizeAsync(req, roomId, ct).ConfigureAwait(false);
        if (AppId == null && BusinessTicketProvider == null && isHost) req.Headers.Add("X-Keke-Is-Host", "true");
        req.Content = JsonContent.Create(new
        {
            room_id = roomId,
            route_version = version,
            error_code = errorCode,
            detail,
            rtt_ms = rttMs
        });

        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var env = await resp.Content.ReadFromJsonAsync<GatewayEnvelope<FallbackDataDto>>(cancellationToken: ct).ConfigureAwait(false);
        if (env?.Code != 0 || env.Data is not { } data || data.Provider is not ("catrtc" or "agora") ||
            data.AppId != AppId || data.RouteVersion < version.Value)
            throw new InvalidOperationException("Missing or stale fallback decision.");
        var next = data.Session?.ToRtcConfig(uid, roomId, AppId, _development);
        if (next != null && next.Provider != data.Provider)
            throw new InvalidOperationException("Inconsistent fallback session.");
        return new CatFallbackDecision(data.FallbackTriggered, data.Provider, data.Reason,
            next == null ? null : next with { RouteVersion = data.RouteVersion }) { RouteVersion = data.RouteVersion };
    }

    /// <summary>
    /// Report a connected session using its current room token. Supply a snapshot on join
    /// and stats. The caller serializes events and handles upload failures off the audio thread.
    /// </summary>
    public Task ReportTelemetryAsync(
        CatRtcConfig session, string evt, CatMediaSample? sample, CancellationToken ct = default)
        => ReportAndCheckRouteAsync(session, evt, sample, ct);

    internal async Task<bool> ReportAndCheckRouteAsync(
        CatRtcConfig session, string evt, CatMediaSample? sample, CancellationToken ct = default,
        TelemetryOutbox.Delivery? delivery = null)
    {
        if (!Owns(session) || session.Provider != "catrtc" || string.IsNullOrWhiteSpace(session.Token))
            throw new ArgumentException("CatRTC room token required.", nameof(session));
        if (evt is not ("join" or "stats" or "leave"))
            throw new ArgumentOutOfRangeException(nameof(evt));
        var call = sample;
        if (evt == "leave") sample = null;
        else ArgumentNullException.ThrowIfNull(sample);

        using var req = Request("v2/rtc/telemetry", session.Uid, session.RoomId);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        req.Content = JsonContent.Create(new
        {
            room_id = session.RoomId,
            uid = session.Uid,
            @event = evt,
            carrier = Carrier,
            call_id = call?.CallId,
            participant_sid = string.IsNullOrWhiteSpace(call?.ParticipantSid) ? null : call.ParticipantSid,
            sample_seq = call?.SampleSeq,
            sampled_at_ms = delivery?.SampledAtMs,
            upload_attempt = delivery?.Attempt,
            replayed = delivery?.Replayed,
            join_ms = call?.JoinMs,
            first_audio_ms = call?.FirstAudioMs,
            reconnect_count = call?.ReconnectCount,
            emitted_samples = sample?.EmittedSamples,
            role = sample?.Role switch
            {
                CatRole.Broadcaster => "broadcaster",
                CatRole.Audience => "audience",
                null => null,
                _ => throw new ArgumentOutOfRangeException(nameof(sample))
            },
            muted = sample?.Muted,
            audio_level = sample?.AudioLevel,
            capture_level = sample?.CaptureLevel,
            remote_audio = sample == null || evt != "stats" ? null :
                sample.RemoteAudio.Take(64).Select(track => new
                {
                    uid = track.Uid,
                    decoded_frames = track.DecodedFrames,
                    rx_channels = track.DecodedFrames > 0 ? track.RxChannels : null,
                    audio_level = track.AudioLevel,
                    muted = track.Muted,
                    volume = track.Volume
                }),
            bgm_playing = sample?.BgmPlaying,
            bgm_state = sample?.BgmState,
            bgm_position_ms = sample?.BgmPositionMs,
            bgm_local_volume = sample?.BgmLocalVolume,
            bgm_publish_volume = sample?.BgmPublishVolume,
            bgm_publishing = sample?.BgmPublishing,
            ear_monitoring = sample?.EarMonitoring,
            voice_effect = sample?.VoiceEffect,
            reverb = sample?.Reverb,
            requested_channels = sample?.RequestedChannels,
            tx_channels = sample?.TxChannels,
            playout_channels = sample?.PlayoutChannels,
            channel_fallback = sample?.ChannelFallback,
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
            sound_card_mode = sample?.SoundCardMode,
            sound_card_direct = sample?.SoundCardDirect,
            external_input = sample?.ExternalInput,
            agc_enabled = sample?.AgcEnabled,
            music_detected = sample?.MusicDetected,
            feedback_suppressed = sample?.FeedbackSuppressed,
            aec_enabled = sample?.AecEnabled,
            ns_enabled = sample?.NsEnabled,
            neural_ns_enabled = sample?.NeuralNsEnabled,
            jitter_buffer_ms = sample?.JitterBufferMs,
            jitter_target_ms = sample?.JitterTargetMs,
            rx_nack_count = sample?.RxNackCount,
            tx_retransmit_kbps = sample?.TxRetransmitKbps,
            tx_target_kbps = sample?.TxTargetKbps,
            network_state = sample?.NetworkState,
            concealed_samples = sample?.ConcealedSamples,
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
        return evt != "leave" && ack.Data.ValueKind == JsonValueKind.Object &&
            ack.Data.TryGetProperty("rejoin_required", out var flag) && flag.ValueKind == JsonValueKind.True;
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

    private class RouteDto
    {
        [JsonPropertyName("app_id")] public string? AppId { get; set; }
        [JsonPropertyName("media_room_id")] public string? MediaRoomId { get; set; }
        [JsonPropertyName("route_version")] public long RouteVersion { get; set; }
        [JsonPropertyName("provider")] public string Provider { get; set; } = "";
        [JsonPropertyName("room_id")] public string RoomId { get; set; } = "";
    }

    private sealed class TokenDataDto : RouteDto
    {
        [JsonPropertyName("uid")] public string Uid { get; set; } = "";
        [JsonPropertyName("token")] public string Token { get; set; } = "";
        [JsonPropertyName("catrtc_config")] public CatCfgDto? CatConfig { get; set; }
        [JsonPropertyName("encryption")] public EncDto? Encryption { get; set; }

        private static bool IsSignalEndpoint(string? url, bool allowPlain) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == "wss" || allowPlain && uri.Scheme == "ws") && uri.Host.Length > 0 && uri.UserInfo.Length == 0;

        public CatRtcConfig ToRtcConfig(string uid, string roomId, string? expectedApp, bool development)
        {
            if (AppId != expectedApp || (AppId == null ? MediaRoomId != null : string.IsNullOrWhiteSpace(MediaRoomId)))
                throw new InvalidOperationException("Invalid session application.");
            if (Uid != uid || RoomId != roomId || RouteVersion < 0 || Provider is not ("catrtc" or "agora") ||
                string.IsNullOrWhiteSpace(Token))
                throw new InvalidOperationException("Invalid session or mismatched room identity.");
            if (Provider == "catrtc")
            {
                if (!IsSignalEndpoint(CatConfig?.WsUrl, AppId == null || development) ||
                    (CatConfig?.BackupWsUrl is { Length: > 0 } backup && !IsSignalEndpoint(backup, AppId == null || development)))
                    throw new InvalidOperationException("Invalid CatRTC signaling endpoint.");
                if (!CatTokenExpiryMonitor.IsForSession(Token, uid, roomId, AppId, MediaRoomId))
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
                EncryptionSalt: encOn ? Encryption?.Salt : null)
            {
                AppId = AppId,
                MediaRoomId = MediaRoomId,
                RouteVersion = RouteVersion,
                Region = CatConfig?.Region,
                NodeId = CatConfig?.NodeId,
                StereoSupported = CatConfig?.StereoSupported == true
            };
        }
    }

    private sealed class CatCfgDto
    {
        [JsonPropertyName("ws_url")] public string? WsUrl { get; set; }
        [JsonPropertyName("backup_ws_url")] public string? BackupWsUrl { get; set; }
        [JsonPropertyName("audio_profile")] public string? AudioProfile { get; set; }
        [JsonPropertyName("region")] public string? Region { get; set; }
        [JsonPropertyName("node_id")] public string? NodeId { get; set; }
        [JsonPropertyName("stereo_supported")] public bool? StereoSupported { get; set; }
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
        [JsonPropertyName("app_id")] public string? AppId { get; set; }
        [JsonPropertyName("route_version")] public long RouteVersion { get; set; }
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
        [property: JsonPropertyName("app_id")] string? AppId,
        [property: JsonPropertyName("room_id")] string? RoomId,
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

    internal static bool IsForSession(string jwt, string uid, string roomId,
        string? appId = null, string? mediaRoomId = null) =>
        ParseClaims(jwt) is { Expiration: long exp, Subject: string subject,
            Video: { RoomJoin: true, Room: string room } } claims &&
        claims.AppId == appId && (appId == null ? mediaRoomId == null : claims.RoomId == roomId && mediaRoomId != null) &&
        exp > DateTimeOffset.UtcNow.ToUnixTimeSeconds() && uid == subject && (mediaRoomId ?? roomId) == room;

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
/// Serializes engine transitions using a server-issued session and its room route version.
/// A push notification tells the host to refresh the route. No timeout chooses a provider.
/// </summary>
public sealed class CatRtcDualEngineRouter : IAsyncDisposable
{
    private readonly ICatRtcEngine _catEngine, _agoraEngine;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CatRtcConfig? _current;
    private bool _joined, _disposed;
    private volatile string _active = "catrtc";

    public string ActiveProvider => _active;
    public ICatRtcEngine CurrentEngine => _active == "catrtc" ? _catEngine : _agoraEngine;

    public CatRtcDualEngineRouter(ICatRtcEngine catEngine, ICatRtcEngine agoraEngine)
    {
        _catEngine = catEngine;
        _agoraEngine = agoraEngine;
    }

    internal static bool Accepts(CatRtcConfig? current, CatRtcConfig next, bool hotSwitch)
    {
        if (next.Provider is not ("catrtc" or "agora") || next.RouteVersion < 0 ||
            string.IsNullOrWhiteSpace(next.Uid) || string.IsNullOrWhiteSpace(next.RoomId) ||
            string.IsNullOrWhiteSpace(next.Token)) return false;
        if (current == null || current.AppId != next.AppId || current.MediaRoomId != next.MediaRoomId || current.RoomId != next.RoomId || current.Uid != next.Uid) return !hotSwitch;
        return next.RouteVersion > current.RouteVersion ||
            next.RouteVersion == current.RouteVersion && next.Provider == current.Provider;
    }

    public Task<int> JoinRoomAsync(CatRtcConfig config) =>
        ApplyAsync(config, false, CatRole.Audience, true);

    public Task<int> HotSwitchProviderAsync(CatRtcConfig newSession, CatRole role, bool isMicMuted) =>
        ApplyAsync(newSession, true, role, isMicMuted);

    private async Task<int> ApplyAsync(CatRtcConfig next, bool hotSwitch, CatRole role, bool muted)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || !Accepts(_current, next, hotSwitch)) return CatErrorCode.EngineUninitialized;
            if (_joined && _current is { } previous && previous.Provider == next.Provider &&
                previous.Uid == next.Uid && previous.RoomId == next.RoomId && hotSwitch)
            {
                if (next.RouteVersion > previous.RouteVersion)
                {
                    CurrentEngine.RefreshAuthInfo(next.Token);
                    _current = next;
                }
                return CatErrorCode.Ok;
            }
            if (_joined) await CurrentEngine.LeaveChannelAsync().ConfigureAwait(false);
            _joined = false;
            _active = next.Provider;
            _current = next; // Keep the route even when joining fails. Never revive an older binding.
            var engine = CurrentEngine;
            int code = await engine.JoinRoomAudioAsync(next).ConfigureAwait(false);
            if (code != CatErrorCode.Ok) return code;
            _joined = true;
            if (role != CatRole.Broadcaster) return code;
            if (!await engine.SetRoleTypeAsync(role).ConfigureAwait(false)) return CatErrorCode.PublishUnauthorized;
            if (engine is CatRtcEngine cat)
                return await cat.SetMicrophoneMutedAsync(muted).ConfigureAwait(false)
                    ? CatErrorCode.Ok : CatErrorCode.PublishUnauthorized;
            engine.SetMuteLocalAudioStream(muted);
            return code;
        }
        finally { _gate.Release(); }
    }

    public async Task LeaveRoomAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_joined) await CurrentEngine.LeaveChannelAsync().ConfigureAwait(false);
            _joined = false;
            _current = null;
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            _joined = false;
            _current = null;
            try { await _catEngine.DisposeAsync().ConfigureAwait(false); }
            finally { await _agoraEngine.DisposeAsync().ConfigureAwait(false); }
        }
        finally { _gate.Release(); }
    }
}
