using System.Text;
using LiveKit.Rtc;
using Keke.CatRTC.Net.Audio;
using Keke.CatRTC.Net.Protocol;
using Source = LiveKit.Proto.TrackSource;

namespace Keke.CatRTC.Net;

public static class CatErrorCode
{
    public const int Ok = 0, EngineUninitialized = -1, InvalidArgument = -2, Unsupported = -4, PublishUnauthorized = -5;
    public const int MicPermissionDenied = 1001, AudioDeviceBusy = 1002;
    public const int WsSignalTimeout = 2001, IceMediaFailed = 2002, TokenExpired = 2003;
}

/// <summary>Windows media room. Events are dispatched on worker threads. Marshal UI changes to your dispatcher.</summary>
public sealed partial class CatRtcEngine : ICatRtcEngine
{
    private readonly SemaphoreSlim _control = new(1, 1);
    private readonly CatGatewayClient? _gateway;
    private readonly Func<Action<Exception>, IRoomAudio> _devices;
    private readonly CatAudioDeviceManager _catalog = new();
    private volatile Session? _session;
    internal string? CurrentAudioPublication => _session?.Published?.Sid;
    private volatile bool _disposed;
    private long _leaves;
    private string? _inputId, _outputId;
    private CatAudioProfile? _profile;
    private readonly object _preferenceGate = new();
    private volatile CapturePreferences _preferences = new();
    private bool _preferStereo = true;

    public event Action<string, string, int>? OnJoinedRoom;
    public event Action<string>? OnRemoteUserJoined;
    public event Action<string, int>? OnRemoteUserLeft;
    public event Action<string, bool>? OnRemoteAudioMuted;
    public event Action<IReadOnlyList<(string Uid, int Volume)>>? OnActiveSpeakersVolume;
    public event Action? OnTokenPrivilegeWillExpire;
    public event Action<int, string>? OnConnectionFatalError;
    public event Action<CatMediaSample>? OnMediaSample;
    public event Action<string, long, int?>? OnRemoteAudioSample;
    public event Action<string>? OnTelemetryError;
    public event Action<CatRecoveryState>? OnRecoveryStateChanged;
    public event Action<CatRoomRoute>? OnRoomRouteChanged;

    public CatRtcEngine(CatGatewayClient? gatewayClient = null)
        : this(gatewayClient, error => new CatRoomAudio(error)) { }

    internal CatRtcEngine(CatGatewayClient? gateway, Func<Action<Exception>, IRoomAudio> devices)
        => (_gateway, _devices) = (gateway, devices);

    private sealed class Session(CatRtcConfig config, Room room, bool preferStereo, CallMeasurements call)
    {
        internal volatile CatRtcConfig Config = config;
        internal volatile Room Room = room;
        internal int RepairingDevice, Rejoining;
        internal long RetryAfter;
        internal readonly CallMeasurements Call = call;
        internal int NativeRetry;
        internal bool NativeReconnect => Volatile.Read(ref NativeRetry) != 0;
        internal readonly CancellationTokenSource Life = new();
        internal readonly CatTokenExpiryMonitor Expiry = new();
        internal CatRtpStatistics Rtp = new();
        internal RoomUplink? Uplink;
        // Subscription changes are serialized by _control. Mute events must also be able
        // to look up one live receiver without blocking the native dispatcher on _control.
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, RoomReceiver> Remote = new();
        internal readonly HashSet<string> Peers = new();
        internal readonly RoomMusic Music = new();
        internal IRoomAudio Audio = null!;
        internal RoomChannels Channels => RoomChannels.Select(Config, preferStereo);
        internal bool VoiceMuted => !Sending || Music.VoiceMuted;
        internal volatile CatRole Role = CatRole.Audience;
        internal volatile bool Ready;
        internal long Intent, Subscriptions;
        // A recovery ticket is committed only after a successful explicit open.
        // Advancing Intent invalidates it before any asynchronous shutdown work.
        internal long OpenIntent = -1;
        internal bool WantsCapture(long ticket) => ticket == Interlocked.Read(ref OpenIntent) &&
            ticket == Interlocked.Read(ref Intent) && Role == CatRole.Broadcaster;
        internal bool Migrating => Volatile.Read(ref Rejoining) != 0;
        internal Task WatchingAudio = Task.CompletedTask;
        internal readonly object CallbackGate = new();
        internal Task Callbacks = Task.CompletedTask;
        internal volatile CapturePump? Pump;
        internal LocalAudioTrack? Mic;
        internal AudioSource? Input;
        internal LocalTrackPublication? Published;
        internal TelemetryOutbox? Reports;
        internal Task Reporting = Task.CompletedTask, WatchingRoute = Task.CompletedTask;
        internal bool Sending => Pump is { Active: true } && Mic is { IsMuted: false } &&
            Audio.Capturing && Published is { } pub &&
            ReferenceEquals(Room.LocalParticipant?.GetTrackPublication(pub.Sid), pub);
        internal void Block()
        {
            Interlocked.Increment(ref Intent);
            Pump?.Block();
            Music.Detach(true);
        }
    }

    /// <summary>Use the application-bound gateway and its host ticket provider.</summary>
    public async Task<int> JoinRoomAsync(string roomId, CancellationToken ct = default)
    {
        if (_gateway?.AppId == null) return CatErrorCode.EngineUninitialized;
        var generation = Interlocked.Read(ref _leaves);
        var config = await _gateway.FetchJoinConfigAsync(roomId, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return await JoinAsync(config, false, generation).ConfigureAwait(false);
    }

    /// <summary>Request a fresh bearer without changing the room, route or user's microphone state.</summary>
    public async Task<bool> RenewTokenAsync(CancellationToken ct = default)
    {
        var s = _session;
        if (_gateway?.AppId == null || s?.Ready != true || s.Migrating) return false;
        var previous = s.Config;
        var next = await _gateway.FetchJoinConfigAsync(previous.RoomId, ct).ConfigureAwait(false);
        lock (s.Expiry)
        {
            if (s != _session || !s.Ready || s.Migrating || previous != s.Config ||
                !Matches(previous, next) || previous.RouteVersion != next.RouteVersion) return false;
            s.Config = previous with { Token = next.Token };
            Schedule(s);
            return true;
        }
    }

    public Task<int> JoinRoomAudioAsync(CatRtcConfig config) => JoinAsync(config, false);
    public Task<int> JoinAudioAsync(CatRtcConfig config) => JoinAsync(config, true);

    private async Task<int> JoinAsync(CatRtcConfig cfg, bool speak, long? startedGeneration = null)
    {
        var generation = startedGeneration ?? Interlocked.Read(ref _leaves);
        if (_gateway != null && !_gateway.Owns(cfg)) return CatErrorCode.TokenExpired;
        if (cfg.Provider != "catrtc" || string.IsNullOrWhiteSpace(cfg.Uid) ||
            string.IsNullOrWhiteSpace(cfg.RoomId) || string.IsNullOrWhiteSpace(cfg.WsUrl) ||
            (cfg.EncryptionKey != null || cfg.EncryptionSalt != null) &&
            (string.IsNullOrWhiteSpace(cfg.EncryptionKey) || string.IsNullOrWhiteSpace(cfg.EncryptionSalt)))
            return CatErrorCode.EngineUninitialized;
        if (!CatTokenExpiryMonitor.IsForSession(cfg.Token, cfg.Uid, cfg.RoomId, cfg.AppId, cfg.MediaRoomId)) return CatErrorCode.TokenExpired;
        await _control.WaitAsync().ConfigureAwait(false);
        long started = Environment.TickCount64;
        Session? joined = null;
        int error = CatErrorCode.WsSignalTimeout;
        try
        {
            if (_disposed || _session != null) return CatErrorCode.EngineUninitialized;
            if (_profile.HasValue) cfg = cfg with { AudioProfile = _profile.Value };
            var opts = MakeOptions(cfg);
            var call = new CallMeasurements();
            foreach (var url in new[] { cfg.WsUrl, cfg.BackupWsUrl }.Distinct())
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    uri.Scheme is not ("ws" or "wss") || uri.UserInfo.Length != 0) continue;
                if (_disposed || generation != Interlocked.Read(ref _leaves)) break;
                var s = new Session(cfg, new Room(), _preferStereo, call);
                _session = s;
                try
                {
                    if (_disposed || generation != Interlocked.Read(ref _leaves)) s.Life.Cancel();
                    s.Life.Token.ThrowIfCancellationRequested();
                    s.Audio = _devices(_ => RepairDevice(s));
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(s.Life.Token);
                    timeout.CancelAfter(18000);
                    await s.Room.ConnectAsync(url!, cfg.Token, opts, timeout.Token).ConfigureAwait(false);
                    if (!s.Room.IsConnected || s.Room.Name != cfg.SignalRoom || s.Room.LocalParticipant?.Identity != cfg.Uid)
                        throw new InvalidOperationException("Room identity mismatch");
                    call.Connected();
                    error = CatErrorCode.AudioDeviceBusy;
                    s.Audio.Output.Configure(s.Channels.Output, s.Music, () => s.Audio.Route == "headphones",
                        () => s.Pump is { Active: true });
                    s.Audio.StartPlayback(_outputId);
                    if (!s.Audio.Playing) throw new InvalidOperationException("No audio output");
                    BindRoom(s);
                    s.Life.Token.ThrowIfCancellationRequested();
                    if (!s.Room.IsConnected) throw new InvalidOperationException("Disconnected while joining");
                    s.Ready = true;
                    joined = s;
                    Schedule(s);
                    if (_gateway != null) s.Reports = new TelemetryOutbox();
                    // Capture this connection before the reporting task can race a reconnect.
                    var joinedSid = s.Room.LocalParticipant?.Sid;
                    s.Reporting = Task.Run(() => ReportAsync(s, joinedSid));
                    s.WatchingAudio = Task.Run(() => WatchAudioAsync(s));
                    if (_gateway != null) s.WatchingRoute = Task.Run(() => WatchRouteAsync(s));
                    break;
                }
                catch (Exception)
                {
                    bool leaving = s.Life.IsCancellationRequested;
                    await CloseAsync(s).ConfigureAwait(false);
                    if (leaving || error == CatErrorCode.AudioDeviceBusy) break;
                }
            }
        }
        finally { _control.Release(); }
        if (joined == null)
        {
            OnConnectionFatalError?.Invoke(error, error == CatErrorCode.AudioDeviceBusy ? "playback_start_failed" : "connect_failed");
            return error;
        }
        if (!Current(joined)) return CatErrorCode.WsSignalTimeout;
        OnJoinedRoom?.Invoke(cfg.RoomId, cfg.Uid, (int)(Environment.TickCount64 - started));
        if (speak && Current(joined) && await SetRoleAsync(joined, CatRole.Broadcaster).ConfigureAwait(false) && Current(joined))
            await SetMutedAsync(joined, false).ConfigureAwait(false);
        return CatErrorCode.Ok;
    }

    // Room callbacks can run on the native dispatcher. Never wait on it from a callback.
    private void BindRoom(Session s)
    {
        var room = s.Room;
        bool Active() => Current(s) && ReferenceEquals(room, s.Room);
        void Sync() => _ = Task.Run(async () =>
        {
            await _control.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!Active()) return;
                var peers = room.RemoteParticipants.Values.ToArray();
                var live = new HashSet<string>();
                foreach (var peer in peers)
                {
                    if (s.Peers.Add(peer.Identity)) Notify(s, () => OnRemoteUserJoined?.Invoke(peer.Identity));
                    foreach (var p in peer.TrackPublications.Values.OfType<RemoteTrackPublication>())
                    {
                        if (p.Track is not RemoteAudioTrack track) continue;
                        live.Add(p.Sid);
                        if (s.Remote.TryGetValue(p.Sid, out var old))
                        {
                            if (old.Track == track && ReferenceEquals(old.Publication, p))
                            {
                                if (old.SetPublicationMuted()) Interlocked.Increment(ref s.Subscriptions);
                                continue;
                            }
                            old.Dispose();
                        }
                        Interlocked.Increment(ref s.Subscriptions);
                        s.Remote[p.Sid] = new RoomReceiver(track, p, peer.Identity, s.Audio,
                            _ => { if (Active() && !s.NativeReconnect && Volatile.Read(ref s.Rejoining) == 0)
                                Fail(s, CatErrorCode.IceMediaFailed, "remote_audio_failed"); },
                            () => { if (Active()) s.Call.Decoded(); });
                        // Reconcile a transition between opening the stream and registering it.
                        s.Remote[p.Sid].SetPublicationMuted();
                    }
                }
                foreach (var sid in s.Remote.Keys.Except(live).ToArray())
                {
                    if (s.Remote.TryRemove(sid, out var receiver)) receiver.Dispose();
                    Interlocked.Increment(ref s.Subscriptions);
                }
                foreach (var uid in s.Peers.Except(peers.Select(p => p.Identity)).ToArray())
                {
                    s.Peers.Remove(uid);
                    Notify(s, () => OnRemoteUserLeft?.Invoke(uid, 0));
                }
            }
            catch (Exception) { if (Active() && !s.NativeReconnect) Fail(s, CatErrorCode.IceMediaFailed, "subscription_failed"); }
            finally { _control.Release(); }
        });

        room.ParticipantConnected += (_, _) => Sync();
        room.ParticipantDisconnected += (_, _) => Sync();
        room.TrackSubscribed += (_, _) => Sync();
        room.TrackUnsubscribed += (_, _) => Sync();
        room.TrackUnpublished += (_, _) => Sync();
        void RemoteMute(string uid, RemoteTrackPublication publication, bool muted)
        {
            // A delayed event for a replaced publication must not flush its replacement.
            if (s.Remote.TryGetValue(publication.Sid, out var receiver))
            {
                if (uid != receiver.Uid || !ReferenceEquals(publication, receiver.Publication)) return;
                if (receiver.SetPublicationMuted(muted))
                    Interlocked.Increment(ref s.Subscriptions); // invalidate stats awaiting RTP
            }
            if (publication.Source == Source.SourceMicrophone)
                Notify(s, () => OnRemoteAudioMuted?.Invoke(uid, muted));
        }
        room.TrackMuted += (_, e) =>
        {
            if (!Active()) return;
            if (e.Participant is RemoteParticipant && e.Publication is RemoteTrackPublication p)
                RemoteMute(e.Participant.Identity, p, true);
            else if (e.Participant == room.LocalParticipant && s.Pump is { Active: true } && e.Publication.IsMuted &&
                ReferenceEquals(s.Published, e.Publication))
                Revoke(s, false);
        };
        room.TrackUnmuted += (_, e) =>
        {
            if (!Active()) return;
            if (e.Participant is RemoteParticipant && e.Publication is RemoteTrackPublication p)
                RemoteMute(e.Participant.Identity, p, false);
        };
        room.LocalTrackUnpublished += (_, e) =>
        {
            if (Active() && !s.NativeReconnect && Volatile.Read(ref s.Rejoining) == 0 && s.Pump != null && ReferenceEquals(s.Published, e.Publication)) Revoke(s, true);
        };
        room.ParticipantPermissionsChanged += (_, e) =>
        {
            if (Active() && e.Participant == room.LocalParticipant && !Allowed(e.Permissions)) Revoke(s, true);
        };
        room.Disconnected += (_, reason) =>
        {
            if (Active()) Disconnected(s, room, reason);
        };
        room.Reconnecting += (_, _) =>
        {
            if (!Active()) return;
            if (s.Migrating || Interlocked.Exchange(ref s.NativeRetry, 1) == 1) return;
            s.Pump?.Block();
            _ = Task.Run(() => SuspendAudioAsync(s, room));
            Notify(s, () => OnRecoveryStateChanged?.Invoke(CatRecoveryState.Reconnecting));
        };
        room.Reconnected += (_, _) =>
        {
            if (!Active()) return;
            if (s.Migrating || Interlocked.CompareExchange(ref s.NativeRetry, 2, 1) != 1) return;
            Sync();
            _ = Task.Run(() => ResumeRoomAsync(s, room));
        };
        Sync();
    }

    private bool Current(Session s) => s == _session && s.Ready && !s.Life.IsCancellationRequested;

    private void Notify(Session s, Action action)
    {
        lock (s.CallbackGate)
        {
            s.Callbacks = s.Callbacks.ContinueWith(_ =>
            {
                if (!Current(s)) return;
                try { action(); }
                catch (Exception) { System.Diagnostics.Trace.TraceWarning("CatRTC: event handler failed."); }
            }, TaskScheduler.Default);
        }
    }

    private void Fail(Session s, int code, string reason)
    {
        s.Block();
        _ = Task.Run(async () =>
        {
            await _control.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_session != s) return;
                await CloseAsync(s).ConfigureAwait(false);
            }
            finally { _control.Release(); }
            OnConnectionFatalError?.Invoke(code, reason);
        });
    }

    private static bool Allowed(LiveKit.Proto.ParticipantPermission? p) => p is { CanPublish: true } &&
        (p.CanPublishSources.Count == 0 || p.CanPublishSources.Contains(Source.SourceMicrophone));

    private void Revoke(Session s, bool drop)
    {
        var publication = s.Published;
        var ticket = Interlocked.Increment(ref s.Intent);
        s.Pump?.Block();
        s.Music.Detach(true);
        if (drop) s.Role = CatRole.Audience;
        _ = Task.Run(async () =>
        {
            await _control.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_session != s || !s.Ready || !ReferenceEquals(publication, s.Published)) return;
                if (ticket != Interlocked.Read(ref s.Intent) && s.Pump is { Active: true }) return;
                await StopAsync(s, drop).ConfigureAwait(false);
            }
            catch (Exception) { Fail(s, CatErrorCode.AudioDeviceBusy, "revoke_failed"); }
            finally { _control.Release(); }
        });
    }

    public Task<bool> SetRoleTypeAsync(CatRole role) => SetRoleAsync(_session, role);

    private async Task<bool> SetRoleAsync(Session? s, CatRole role)
    {
        if (s == null || !Current(s) || role is not (CatRole.Audience or CatRole.Broadcaster)) return false;
        if (role == CatRole.Audience) s.Block();
        await _control.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Current(s)) return false;
            s.Role = role;
            if (role == CatRole.Audience) await StopAsync(s, true).ConfigureAwait(false);
            return true;
        }
        catch (Exception) { Fail(s, CatErrorCode.AudioDeviceBusy, "seat_release_failed"); return false; }
        finally { _control.Release(); }
    }

    public void SetMuteLocalAudioStream(bool mute) => _ = SetMicrophoneMutedAsync(mute);

    public Task<bool> SetMicrophoneMutedAsync(bool muted) => SetMutedAsync(_session, muted);

    private async Task<bool> SetMutedAsync(Session? s, bool muted, long? recoveryIntent = null)
    {
        if (s == null || !Current(s)) return false;
        if (!muted && !recoveryIntent.HasValue && (s.Migrating || s.NativeReconnect)) return false;
        // Restoration must never supersede a newer explicit mute or seat release.
        var ticket = recoveryIntent ?? Interlocked.Increment(ref s.Intent);
        if (muted) s.Pump?.Block();
        bool Valid() => _session == s && ticket == Interlocked.Read(ref s.Intent) &&
            s.Ready && !s.Life.IsCancellationRequested && s.Role == CatRole.Broadcaster &&
            !s.NativeReconnect && (recoveryIntent.HasValue || !s.Migrating) && s.Room.IsConnected;
        await _control.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Current(s)) return false;
            if (muted)
            {
                s.Music.MuteVoice(false);
                await StopAsync(s, false).ConfigureAwait(false);
                return true;
            }
            if (!Valid()) return false;
            var local = s.Room.LocalParticipant!;
            for (int i = 0; i < 40 && Valid() && !Allowed(local.Permissions); i++)
                await Task.Delay(75, s.Life.Token).ConfigureAwait(false);
            if (!Valid()) return false;
            if (!Allowed(local.Permissions))
            {
                Notify(s, () => OnConnectionFatalError?.Invoke(CatErrorCode.PublishUnauthorized, "seat_not_granted"));
                return false;
            }
            if (!recoveryIntent.HasValue) s.Music.MuteVoice(false);
            if (s.Sending)
            {
                Interlocked.Exchange(ref s.OpenIntent, ticket);
                return true;
            }
            if (s.Pump != null) await StopAsync(s, true).ConfigureAwait(false);
            if (s.Published == null || !local.TrackPublications.ContainsKey(s.Published.Sid))
            {
                await StopAsync(s, true).ConfigureAwait(false);
                s.Input = new AudioSource(48000, s.Channels.Publish, 60);
                s.Mic = s.Input.CreateTrack(s.Channels.Publish == 2 ? "catrtc-music-stereo" : "microphone");
                var voice = s.Config.AudioProfile == CatAudioProfile.VoiceChat;
                var options = new TrackPublishOptions
                {
                    Source = Source.SourceMicrophone, Dtx = voice, Red = true,
                    AudioEncoding = new AudioEncodingOptions
                    {
                        MaxBitrate = (uint)RoomUplink.Ceiling(s.Config.AudioProfile) * 1000
                    }
                };
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(s.Life.Token);
                deadline.CancelAfter(10000);
                s.Published = await local.PublishTrackAsync(s.Mic, options, deadline.Token).ConfigureAwait(false);
                s.Uplink = new RoomUplink(s.Config.AudioProfile);
            }
            if (!Valid() || !Allowed(local.Permissions))
            {
                await StopAsync(s, true).ConfigureAwait(false);
                return false;
            }
            s.Mic!.Unmute();
            bool started = await StartInputAsync(s, () => Valid() && Allowed(local.Permissions)).ConfigureAwait(false);
            if (!started || !Valid() || !Allowed(local.Permissions) || !s.Sending)
            {
                await StopAsync(s, true).ConfigureAwait(false);
                return false;
            }
            Interlocked.Exchange(ref s.OpenIntent, ticket);
            return true;
        }
        catch (Exception ex)
        {
            try { await StopAsync(s, true).ConfigureAwait(false); }
            catch (Exception) { Fail(s, CatErrorCode.AudioDeviceBusy, "stop_failed"); }
            if (!s.Life.IsCancellationRequested)
                Notify(s, () => OnConnectionFatalError?.Invoke(ex is UnauthorizedAccessException
                    ? CatErrorCode.MicPermissionDenied : CatErrorCode.AudioDeviceBusy, "microphone_failed"));
            return false;
        }
        finally { _control.Release(); }
    }

    private async Task<bool> StartInputAsync(Session s, Func<bool> canStart)
    {
        s.Pump = new CapturePump(s.Input!, s.Music, _ => Fail(s, CatErrorCode.AudioDeviceBusy, "send_failed"));
        // Publish the pump first so a concurrent mute either blocks this pump or invalidates the intent.
        if (!canStart()) return false;
        lock (_preferenceGate)
        {
            if (!s.Audio.ConfigureProcessing(_preferences)) return false;
            s.Audio.StartCapture(s.Pump.Enqueue, s.Config.AudioProfile, _inputId);
        }
        // WASAPI starts asynchronously. Wait for actual PCM, including legitimate digital silence.
        return await s.Pump.FirstFrame.WaitAsync(TimeSpan.FromSeconds(3), s.Life.Token).ConfigureAwait(false);
    }

    private static async Task StopInputAsync(Session s)
    {
        var pump = s.Pump;
        pump?.Block();
        s.Pump = null;
        try { s.Audio?.StopCapture(); }
        finally
        {
            if (pump != null) await pump.StopAsync().ConfigureAwait(false);
            s.Music.Detach(false);
        }
    }

    private static async Task StopAsync(Session s, bool drop)
    {
        s.Pump?.Block();
        try
        {
            if (s.Mic is { IsMuted: false } && s.Published != null &&
                s.Room.LocalParticipant?.GetTrackPublication(s.Published.Sid) != null) s.Mic.Mute();
        }
        finally { await StopInputAsync(s).ConfigureAwait(false); }
        if (s.Mic == null && s.Input == null) return;
        if (s.Published != null && s.Room.LocalParticipant is { } local &&
            local.TrackPublications.ContainsKey(s.Published.Sid))
        {
            s.Input?.ClearQueue();
            if (drop)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await local.UnpublishTrackAsync(s.Published.Sid, timeout.Token).ConfigureAwait(false);
            }
        }
        if (drop) ReleaseMic(s);
    }

    private static void ReleaseMic(Session s)
    {
        s.Published = null;
        s.Uplink = null;
        var mic = s.Mic;
        var source = s.Input;
        s.Mic = null;
        s.Input = null;
        try { mic?.Dispose(); }
        finally { source?.Dispose(); }
    }

    private void Schedule(Session s)
    {
        var token = s.Config.Token;
        s.Expiry.Schedule(token, () => Notify(s, () =>
        {
            if (token == s.Config.Token) OnTokenPrivilegeWillExpire?.Invoke();
        }));
    }

    public void RefreshAuthInfo(string token)
    {
        var s = _session;
        if (s?.Ready != true) return;
        if (!CatTokenExpiryMonitor.IsForSession(token, s.Config.Uid, s.Config.RoomId, s.Config.AppId, s.Config.MediaRoomId))
            throw new ArgumentException("Expected a current token for this room and identity.", nameof(token));
        lock (s.Expiry)
        {
            if (s != _session || !s.Ready) return;
            // LiveKit maintains its own reconnect token. This bearer authenticates gateway traffic.
            s.Config = s.Config with { Token = token };
            Schedule(s);
        }
    }

    private void QueueReport(Session s, string kind, CatMediaSample sample, Room? sampledRoom = null)
    {
        if (_gateway == null || s.Reports == null) return;
        var cfg = s.Config;
        var room = s.Room;
        if (sampledRoom != null && (!ReferenceEquals(sampledRoom, room) || Volatile.Read(ref s.Rejoining) != 0)) return;
        s.Reports.Enqueue(async (delivery, ct) =>
        {
            bool migrate = await _gateway.ReportAndCheckRouteAsync(cfg, kind, sample, ct, delivery).ConfigureAwait(false);
            if (migrate && !ct.IsCancellationRequested && ReferenceEquals(room, s.Room) && Current(s) &&
                cfg.RouteVersion == s.Config.RouteVersion)
                Recover(s, room, cfg.RouteVersion, requireNewer: true);
        }, () => Notify(s, () => OnTelemetryError?.Invoke(kind)));
    }

    private async Task WatchRouteAsync(Session s)
    {
        var ct = s.Life.Token;
        long lastVersion = s.Config.RouteVersion;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        int ticks = 0;
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (!Current(s)) return;
            if (Volatile.Read(ref s.Rejoining) != 0) continue;
            // While native ICE is retrying there may be no stats acknowledgements.
            // Query the trusted gateway for a newer lease, never infer it from packet loss.
            if (!s.NativeReconnect && (++ticks % 5 != 0 || OnRoomRouteChanged == null)) continue;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                var cfg = s.Config;
                var watched = s.Room;
                var route = await _gateway!.FetchRouteAsync(cfg.Uid, cfg.RoomId, deadline.Token).ConfigureAwait(false);
                if (!Current(s) || !ReferenceEquals(watched, s.Room) ||
                    route.RouteVersion <= Math.Max(lastVersion, s.Config.RouteVersion)) continue;
                if (route.Provider == "catrtc" && (s.NativeReconnect || cfg.NodeId != null))
                {
                    Recover(s, watched, cfg.RouteVersion, requireNewer: true, route.RouteVersion);
                    continue;
                }
                lastVersion = route.RouteVersion;
                Notify(s, () =>
                {
                    if (route.RouteVersion > s.Config.RouteVersion) OnRoomRouteChanged?.Invoke(route);
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            // A route timeout never selects another provider or stops healthy media.
            catch (Exception) { Notify(s, () => OnTelemetryError?.Invoke("route_unavailable")); }
        }
    }

    private async Task ReportAsync(Session s, string? joinedSid)
    {
        var ct = s.Life.Token;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        QueueReport(s, "join", s.Call.Stamp(new CatMediaSample(CatRole.Audience, true, AudioMode: s.Audio.Mode,
            Route: s.Audio.Route, SampleRateHz: s.Audio.SampleRateHz)
        {
            ParticipantSid = joinedSid,
            RequestedChannels = s.Channels.Requested,
            ChannelFallback = s.Channels.Fallback
        }));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            CatMediaSample sample;
            Room sampledRoom;
            CatRtpStatistics rtp;
            RemoteAudioTrack[] remote;
            LocalAudioTrack? published;
            RoomUplink? uplink;
            string? publicationSid;
            var levels = new List<(string Uid, long Frames, int? Level, int? Channels)>();
            long intent, subscriptions;
            await _control.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (s != _session || !s.Ready) return;
                if (s.Migrating || s.NativeReconnect ||
                    s.Room.ConnectionState != LiveKit.Proto.ConnectionState.ConnConnected) continue;
                sampledRoom = s.Room;
                var participantSid = sampledRoom.LocalParticipant?.Sid;
                rtp = s.Rtp;
                subscriptions = Interlocked.Read(ref s.Subscriptions);
                intent = Interlocked.Read(ref s.Intent);
                published = s.Sending ? s.Mic : null;
                uplink = published == null ? null : s.Uplink;
                publicationSid = published == null ? null : s.Published?.Sid;
                remote = s.Remote.Values.Where(r => !r.Publication.IsMuted && r.Publication.IsSubscribed)
                    .Select(r => r.Track).ToArray();
                var meter = s.Audio.TakeMeters();
                var raw = s.Audio.TakeCaptureLevel();
                var diagnostics = s.Audio.TakeDiagnostics();
                bool measured = published != null && !s.Music.VoiceMuted && s.Audio.Capturing &&
                    (s.Audio is CatRoomAudio ? diagnostics.HasValue : raw.HasValue || meter.AudioLevel.HasValue);
                var neural = diagnostics?.Neural ?? s.Audio.TakeNeuralStatus();
                foreach (var receiver in s.Remote.Values)
                {
                    var (frames, level, channels) = receiver.Take();
                    levels.Add((receiver.Uid, frames, level, channels));
                }
                var tracks = levels.GroupBy(x => x.Uid, StringComparer.Ordinal)
                    .Select(group => s.Audio.Output.TakeUser(group.Key, group.Sum(x => x.Frames), group.Max(x => x.Level))
                        with { RxChannels = group.Max(x => x.Channels) })
                    .OrderBy(track => track.Uid, StringComparer.Ordinal).ToArray();
                sample = new CatMediaSample(s.Role, published == null, published == null ? null : meter.AudioLevel,
                    AudioMode: s.Audio.Mode, Input: s.Audio.Input, Route: s.Audio.Route, SampleRateHz: s.Audio.SampleRateHz,
                    DecodedFrames: levels.Sum(x => x.Frames), DecodedLevel: levels.Max(x => x.Level),
                    RenderedFrames: meter.RenderedFrames, RenderedLevel: meter.RenderedLevel,
                    AecEnabled: measured ? diagnostics?.Aec ?? s.Audio.AecEnabled : null)
                {
                    ParticipantSid = participantSid,
                    RequestedChannels = s.Channels.Requested,
                    ChannelFallback = s.Channels.Fallback,
                    PlayoutChannels = s.Audio.PlayoutChannels,
                    SoundCardMode = _preferences.Mode,
                    ExternalInput = measured ? diagnostics?.External : null,
                    SoundCardDirect = measured ? diagnostics?.Direct : null,
                    AgcEnabled = measured ? diagnostics?.Agc : null,
                    MusicDetected = measured ? diagnostics?.Music : null,
                    FeedbackSuppressed = measured ? diagnostics?.Feedback : null,
                    NeuralNsEnabled = measured ? neural : null,
                    NsEnabled = measured ? diagnostics?.Ans ?? s.Audio.NsEnabled : null,
                    CaptureLevel = published != null ? raw : null,
                    RemoteAudio = Array.AsReadOnly(tracks)
                };
                sample = s.Music.Sample(sample);
            }
            finally { _control.Release(); }

            try { sample = await rtp.SampleAsync(sample, published, remote, ct).ConfigureAwait(false); }
            catch (Exception) when (!ct.IsCancellationRequested) { Notify(s, () => OnTelemetryError?.Invoke("stats_unavailable")); }
            if (!ReferenceEquals(sampledRoom, s.Room) || Volatile.Read(ref s.Rejoining) != 0 ||
                s != _session || !s.Ready || intent != Interlocked.Read(ref s.Intent) ||
                s.NativeReconnect || sample.ParticipantSid != sampledRoom.LocalParticipant?.Sid ||
                s.Role != sample.Role || s.VoiceMuted != sample.Muted ||
                s.Room.ConnectionState != LiveKit.Proto.ConnectionState.ConnConnected ||
                subscriptions != Interlocked.Read(ref s.Subscriptions)) continue;
            if (uplink != null && ReferenceEquals(s.Uplink, uplink) && publicationSid != null &&
                s.Published?.Sid == publicationSid && s.Sending)
                sample = uplink.Apply(sample, publicationSid);
            sample = s.Call.Stamp(sample);
            Notify(s, () =>
            {
                if (subscriptions != Interlocked.Read(ref s.Subscriptions) || !ReferenceEquals(sampledRoom, s.Room)) return;
                var speakers = new List<(string Uid, int Volume)>();
                foreach (var track in sample.RemoteAudio)
                {
                    OnRemoteAudioSample?.Invoke(track.Uid, track.DecodedFrames, track.AudioLevel);
                    if (track.AudioLevel > 0) speakers.Add((track.Uid, track.AudioLevel.Value * 255 / 100));
                }
                if (sample.AudioLevel > 0) speakers.Add((s.Config.Uid, sample.AudioLevel.Value * 255 / 100));
                OnActiveSpeakersVolume?.Invoke(speakers);
                OnMediaSample?.Invoke(sample);
            });
            QueueReport(s, "stats", sample, sampledRoom);
        }
    }

    private async Task CloseAsync(Session s)
    {
        bool leave = s.Ready;
        // DisconnectAsync releases the local participant. Do not look it up in the outbox.
        string? leavingSid = leave ? s.Room.LocalParticipant?.Sid : null;
        s.Ready = false;
        s.Block();
        s.Life.Cancel();
        lock (s.Expiry) s.Expiry.Dispose();
        // A device may go away during teardown. Still release all other resources and the room.
        bool failed = false;
        void Cleanup(Action close)
        {
            try { close(); }
            catch (Exception) { failed = true; }
        }
        try
        {
            try { await Task.WhenAll(s.Reporting, s.WatchingRoute, s.WatchingAudio).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception) { failed = true; }
            try { await StopAsync(s, false).ConfigureAwait(false); }
            catch (Exception) { failed = true; }
            foreach (var receiver in s.Remote.Values) Cleanup(receiver.Dispose);
            s.Remote.Clear();
            Cleanup(() => s.Audio?.Output.Reset(leave: true));
            Cleanup(() => s.Audio?.Dispose());
            try { await s.Room.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception) { failed = true; }
        }
        finally
        {
            Cleanup(() => ReleaseMic(s));
            Cleanup(s.Room.Dispose);
            if (s == _session) _session = null;
            if (leave) QueueReport(s, "leave", s.Call.Stamp(new CatMediaSample(s.Role, true) { ParticipantSid = leavingSid }));
            if (s.Reports != null) await s.Reports.FinishAsync().ConfigureAwait(false);
            if (failed) System.Diagnostics.Trace.TraceWarning("CatRTC: incomplete session cleanup.");
        }
    }

    public async Task LeaveChannelAsync()
    {
        Interlocked.Increment(ref _leaves);
        var s = _session;
        s?.Block();
        s?.Life.Cancel();
        await _control.WaitAsync().ConfigureAwait(false);
        try
        {
            if (s == _session && s != null) await CloseAsync(s).ConfigureAwait(false);
        }
        finally { _control.Release(); }
    }

    public void SetMuteAllRemoteAudioStreams(bool mute)
    {
        if (_session is { } s && Current(s)) s.Audio.Output.Mute(mute);
    }

    public bool SetMuteRemoteAudioStream(string uid, bool mute) => SetRemote(uid, mute, null);
    public bool SetRemoteUserVolume(string uid, int volume) => SetRemote(uid, null, volume);

    private bool SetRemote(string uid, bool? muted, int? volume)
    {
        var s = _session;
        return s != null && Current(s) && s.Config.Uid != uid &&
            s.Audio.Output.Set(uid, muted, volume) && Current(s);
    }

    public bool SetMusicStereoEnabled(bool enabled)
    {
        if (_disposed || _session != null) return false;
        _preferStereo = enabled;
        return true;
    }

    public bool SetSoundCardMode(string mode)
    {
        if (mode is not ("auto" or "direct" or "processed")) return false;
        lock (_preferenceGate) return ApplyPreferences(_preferences with { Mode = mode });
    }

    public bool SetAudio3A(bool aec, bool ans, bool agc)
    {
        lock (_preferenceGate) return ApplyPreferences(_preferences with { Aec = aec, Ans = ans, Agc = agc });
    }

    private bool ApplyPreferences(CapturePreferences next)
    {
        if (_disposed) return false;
        if (Connected is { } s && !s.Audio.ConfigureProcessing(next)) return false;
        _preferences = next;
        return true;
    }

    public bool SetAudioProfile(CatAudioProfile profile)
    {
        if (_session != null || !Enum.IsDefined(profile)) return false;
        _profile = profile;
        return true;
    }
    public IReadOnlyList<CatAudioDeviceInfo> EnumerateInputDevices() => _catalog.EnumerateInputDevices();
    public IReadOnlyList<CatAudioDeviceInfo> EnumerateOutputDevices() => _catalog.EnumerateOutputDevices();
    public void SetInputDevice(string deviceId, WindowsAudioDriverType driverType)
    {
        if (driverType != WindowsAudioDriverType.WasapiShared)
            throw new NotSupportedException("Room capture requires WASAPI shared mode.");
        if (_session != null) throw new InvalidOperationException("Choose the input before joining.");
        _inputId = deviceId;
    }
    public void SetOutputDevice(string deviceId)
    {
        if (_session != null) throw new InvalidOperationException("Choose the output before joining.");
        _outputId = deviceId;
    }

    public bool StartProcessLoopback(uint targetProcessId, int publishVolume = 80) => false;
    public void StopProcessLoopback() { }
    /// <summary>Local playback only. Mono or stereo PCM16 WAV up to 30 seconds, -1 loops forever.</summary>
    public bool PlayEffect(string key, string filePath, int loops = 1, int volume = 100) =>
        Connected is { } s && s.Music.PlayEffect(key, filePath, loops, volume) && Current(s);
    public void SetEffectVolume(string key, int volume) => Connected?.Music.UpdateEffect(key, volume);
    public void StopEffect(string key) => Connected?.Music.UpdateEffect(key, null);

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await LeaveChannelAsync().ConfigureAwait(false);
        _catalog.Dispose();
    }
}
