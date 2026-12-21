using System.Text;
using Keke.CatRTC.Net.Protocol;
using LiveKit.Rtc;
using DisconnectReason = LiveKit.Proto.DisconnectReason;

namespace Keke.CatRTC.Net;

public enum CatRecoveryState { Reconnecting, Reconnected, RebuildingDevice, DeviceRestored }

public sealed partial class CatRtcEngine
{
    private static RoomOptions MakeOptions(CatRtcConfig cfg)
    {
        // In single-PC mode the native client offers stereo reception during renegotiation.
        // Dual-PC answers in LiveKit.Rtc.Dotnet 0.1.8 can downmix a stereo Opus stream to mono.
        var opts = new RoomOptions { AutoSubscribe = true,
            SinglePeerConnection = cfg.AudioProfile != CatAudioProfile.VoiceChat,
            ConnectTimeout = TimeSpan.FromSeconds(15) };
        if (cfg.EncryptionKey != null)
            opts.E2EE = new E2EEOptions { KeyProviderOptions = new KeyProviderOptions {
                SharedKey = Encoding.UTF8.GetBytes(cfg.EncryptionKey),
                RatchetSalt = Encoding.UTF8.GetBytes(cfg.EncryptionSalt!)
            } };
        return opts;
    }

    // Do not switch a pinned microphone to a different physical input on failure.
    // Explicit mute, seat release, permission loss and leave invalidate the recovery ticket.
    private void RepairDevice(Session s)
    {
        if (!Current(s) || Interlocked.Exchange(ref s.RepairingDevice, 1) != 0) return;
        long intent = Interlocked.Read(ref s.Intent);
        bool resume = s.Pump is { Active: true };
        s.Pump?.Block();
        Notify(s, () => OnRecoveryStateChanged?.Invoke(CatRecoveryState.RebuildingDevice));
        _ = Task.Run(async () =>
        {
            try
            {
                for (int attempt = 0; attempt < 5; ++attempt)
                {
                    await Task.Delay(150 << attempt, s.Life.Token).ConfigureAwait(false);
                    await _control.WaitAsync(s.Life.Token).ConfigureAwait(false);
                    try
                    {
                        if (!Current(s)) return;
                        // A stopped WASAPI endpoint is local, not a mute request. Toggling a
                        // published track here could deliver its async TrackMuted event after
                        // capture resumed, revoking the new pump. Keep the SFU publication intact.
                        if (attempt == 0 && s.Pump is { Active: false })
                        {
                            await StopInputAsync(s).ConfigureAwait(false);
                            s.Input?.ClearQueue();
                        }
                        if (!s.Audio.Playing) s.Audio.StartPlayback(_outputId);
                        if (s.Audio.Playing) break;
                    }
                    catch (Exception) when (attempt < 4 && !s.Audio.Playing) { }
                    finally { _control.Release(); }
                }
                if (!s.Audio.Playing) throw new InvalidOperationException("Playback unavailable.");
                await _control.WaitAsync(s.Life.Token).ConfigureAwait(false);
                try
                {
                    if (!Current(s)) return;
                    bool CanResume() => intent == Interlocked.Read(ref s.Intent) &&
                        s.Role == CatRole.Broadcaster && s.Room.IsConnected &&
                        Allowed(s.Room.LocalParticipant?.Permissions) &&
                        s.Mic is { IsMuted: false } && s.Input != null &&
                        s.Published is { IsMuted: false } pub &&
                        ReferenceEquals(s.Room.LocalParticipant?.GetTrackPublication(pub.Sid), pub);
                    if (resume && s.Pump == null && CanResume())
                    {
                        bool started = await StartInputAsync(s, CanResume).ConfigureAwait(false);
                        if (!started || !CanResume() || !s.Sending)
                        {
                            await StopInputAsync(s).ConfigureAwait(false);
                            if (CanResume()) throw new InvalidOperationException("Capture did not resume.");
                        }
                    }
                }
                finally { _control.Release(); }
                Notify(s, () => OnRecoveryStateChanged?.Invoke(CatRecoveryState.DeviceRestored));
            }
            catch (OperationCanceledException) when (s.Life.IsCancellationRequested) { }
            catch (Exception) { if (Current(s)) Fail(s, CatErrorCode.AudioDeviceBusy, "device_restart_failed"); }
            finally { Interlocked.Exchange(ref s.RepairingDevice, 0); }
        });
    }

    internal static bool MayRejoin(DisconnectReason reason) => reason is
        DisconnectReason.ConnectionTimeout or DisconnectReason.SignalClose or
        DisconnectReason.MediaFailure or DisconnectReason.ServerShutdown or DisconnectReason.StateMismatch;

    internal static bool Matches(CatRtcConfig before, CatRtcConfig after) =>
        before.RoomId == after.RoomId && before.Uid == after.Uid && after.Provider == "catrtc" &&
        after.RouteVersion >= before.RouteVersion &&
        (before.EncryptionKey == null || !string.IsNullOrEmpty(after.EncryptionKey));

    internal static bool AcceptGrant(CatRtcConfig before, CatRtcConfig after,
        bool requireNewer, long minimumVersion) =>
        Matches(before, after) && after.RouteVersion >= minimumVersion &&
        (after.RouteVersion > before.RouteVersion || (!requireNewer &&
            (before.NodeId == null || after.NodeId == before.NodeId)));

    private void Disconnected(Session s, Room room, DisconnectReason reason)
    {
        if (Volatile.Read(ref s.Rejoining) != 0 || !ReferenceEquals(s.Room, room)) return;
        if (_gateway == null || !MayRejoin(reason) || Environment.TickCount64 < s.RetryAfter)
        {
            Fail(s, CatErrorCode.IceMediaFailed, $"room_disconnected_{reason}");
            return;
        }
        s.RetryAfter = Environment.TickCount64 + 30000;
        Recover(s, room, s.Config.RouteVersion, requireNewer: false);
    }

    // A dead regional SFU can leave its native reconnect loop running. Both the
    // route poll and a telemetry acknowledgement enter this one recovery gate.
    private void Recover(Session s, Room expected, long version, bool requireNewer, long minimumVersion = 0)
    {
        if (_gateway == null || !Current(s) || !ReferenceEquals(expected, s.Room) ||
            version != s.Config.RouteVersion || Interlocked.CompareExchange(ref s.Rejoining, 1, 0) != 0) return;
        if (!Current(s) || !ReferenceEquals(expected, s.Room) || version != s.Config.RouteVersion)
        {
            Volatile.Write(ref s.Rejoining, 0);
            return;
        }
        var previous = s.Config;
        long intent = Interlocked.Read(ref s.Intent);
        bool resume = s.Pump is { Active: true };
        s.Pump?.Block();
        if (!s.NativeReconnect)
            Notify(s, () => OnRecoveryStateChanged?.Invoke(CatRecoveryState.Reconnecting));
        _ = Task.Run(async () =>
        {
            Room? next = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(s.Life.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var ct = timeout.Token;
                CatRtcConfig updated;
                for (int attempt = 0; ; ++attempt)
                {
                    if (attempt > 0) await Task.Delay(250 << Math.Min(3, attempt - 1), ct).ConfigureAwait(false);
                    try
                    {
                        // Read-only grant refresh. Never impersonate a business seat update.
                        updated = await _gateway.FetchJoinConfigAsync(previous.Uid, previous.RoomId, ct: ct)
                            .ConfigureAwait(false);
                    }
                    catch (HttpRequestException e) when (!e.StatusCode.HasValue || (int)e.StatusCode >= 500)
                    {
                        continue;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { continue; }
                    if (!Current(s) || !ReferenceEquals(expected, s.Room) || version != s.Config.RouteVersion) return;
                    if (updated.Provider == "agora" && updated.RouteVersion > previous.RouteVersion)
                        OnRoomRouteChanged?.Invoke(new CatRoomRoute(updated.RoomId, updated.Provider, updated.RouteVersion));
                    if (!Matches(previous, updated)) throw new InvalidOperationException("Invalid route grant.");
                    if (!AcceptGrant(previous, updated, requireNewer, minimumVersion)) continue;
                    // Do not fall back to an older lease after a failed attempt.
                    minimumVersion = updated.RouteVersion;
                    if (_profile.HasValue) updated = updated with { AudioProfile = _profile.Value };
                    next = new Room();
                    try
                    {
                        await next.ConnectAsync(updated.WsUrl!, updated.Token, MakeOptions(updated), ct).ConfigureAwait(false);
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        next.Dispose();
                        next = null;
                        continue;
                    }
                    ct.ThrowIfCancellationRequested();
                    if (!next.IsConnected || next.Name != updated.RoomId || next.LocalParticipant?.Identity != updated.Uid)
                        throw new InvalidOperationException("Session identity mismatch.");
                    break;
                }

                await _control.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!Current(s) || !ReferenceEquals(expected, s.Room) || version != s.Config.RouteVersion) return;
                    await StopInputAsync(s).ConfigureAwait(false);
                    ReleaseMic(s);
                    foreach (var receiver in s.Remote.Values) receiver.Dispose();
                    s.Remote.Clear();
                    Interlocked.Increment(ref s.Subscriptions);
                    s.Audio.Output.Reset();
                    s.Room = next;
                    next = null;
                    expected.Dispose();
                    if (!Allowed(s.Room.LocalParticipant?.Permissions))
                    {
                        s.Role = CatRole.Audience;
                        s.Music.Detach(true);
                    }
                    lock (s.Expiry)
                    {
                        s.Config = updated;
                        Schedule(s);
                    }
                    s.Rtp = new();
                    Interlocked.Exchange(ref s.NativeRetry, 0);
                    BindRoom(s);
                    if (!s.Room.IsConnected) throw new InvalidOperationException("Disconnected while reconnecting.");
                    s.RetryAfter = 0;
                    s.Call.Recovered();
                }
                finally { _control.Release(); }
                if (resume && Current(s) && s.Role == CatRole.Broadcaster && intent == Interlocked.Read(ref s.Intent))
                    await SetMutedAsync(s, false, intent).ConfigureAwait(false);
                if (Current(s) && !s.Room.IsConnected) throw new InvalidOperationException("Room recovery interrupted.");
                Notify(s, () => OnRecoveryStateChanged?.Invoke(CatRecoveryState.Reconnected));
            }
            catch (Exception) { if (Current(s)) Fail(s, CatErrorCode.IceMediaFailed, "room_recovery_failed"); }
            finally
            {
                try { next?.Dispose(); } catch (Exception) { }
                Volatile.Write(ref s.Rejoining, 0);
            }
        });
    }
}
