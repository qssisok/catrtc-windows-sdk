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

    // Let LiveKit finish native retries before asking the gateway for a fresh grant.
    private void Disconnected(Session s, DisconnectReason reason)
    {
        if (Interlocked.Exchange(ref s.Rejoining, 1) != 0) return;
        if (_gateway == null || !MayRejoin(reason) || Environment.TickCount64 < s.RetryAfter)
        {
            Fail(s, CatErrorCode.IceMediaFailed, $"room_disconnected_{reason}");
            return;
        }
        s.RetryAfter = Environment.TickCount64 + 30000;
        long intent = Interlocked.Read(ref s.Intent);
        bool resume = s.Pump is { Active: true };
        s.Pump?.Block();
        Notify(s, () => OnRecoveryStateChanged?.Invoke(CatRecoveryState.Reconnecting));
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(s.Life.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var ct = timeout.Token;
                var previous = s.Config;
                CatRtcConfig updated;
                for (int attempt = 0; ; ++attempt)
                {
                    try
                    {
                        updated = await _gateway.FetchJoinConfigAsync(previous.Uid, previous.RoomId, ct: ct)
                            .ConfigureAwait(false);
                        break;
                    }
                    catch (HttpRequestException e) when (!e.StatusCode.HasValue || (int)e.StatusCode >= 500)
                    {
                        await Task.Delay(250 << Math.Min(3, attempt), ct).ConfigureAwait(false);
                    }
                }
                if (!Current(s)) return;
                if (!Matches(previous, updated))
                {
                    if (updated.Provider == "agora" && updated.RouteVersion >= previous.RouteVersion)
                        OnRoomRouteChanged?.Invoke(new CatRoomRoute(updated.RoomId, updated.Provider, updated.RouteVersion));
                    throw new InvalidOperationException("Route changed.");
                }

                await _control.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!Current(s)) return;
                    await StopAsync(s, false).ConfigureAwait(false);
                    ReleaseMic(s);
                    foreach (var receiver in s.Remote.Values) receiver.Dispose();
                    s.Remote.Clear();
                    Interlocked.Increment(ref s.Subscriptions);
                    s.Audio.Output.Reset();
                    var old = s.Room;
                    var room = new Room();
                    s.Room = room;
                    old.Dispose();
                    if (_profile.HasValue) updated = updated with { AudioProfile = _profile.Value };
                    await room.ConnectAsync(updated.WsUrl!, updated.Token, MakeOptions(updated), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!room.IsConnected || room.Name != updated.RoomId || room.LocalParticipant?.Identity != updated.Uid)
                        throw new InvalidOperationException("Session identity mismatch.");
                    if (!Allowed(room.LocalParticipant.Permissions))
                    {
                        s.Role = CatRole.Audience;
                        s.Music.Detach(true);
                    }
                    // Select the new publisher layout from the fresh grant. The open WASAPI
                    // render client keeps its own layout until its next device restart.
                    s.Config = updated;
                    s.Rtp = new();
                    s.NativeReconnect = false;
                    BindRoom(s);
                    Schedule(s);
                    if (!room.IsConnected) throw new InvalidOperationException("Disconnected while reconnecting.");
                }
                finally { _control.Release(); }
                Interlocked.Exchange(ref s.Rejoining, 0);
                if (resume && Current(s) && s.Role == CatRole.Broadcaster && intent == Interlocked.Read(ref s.Intent))
                    await SetMutedAsync(s, false, intent).ConfigureAwait(false);
                Notify(s, () => OnRecoveryStateChanged?.Invoke(CatRecoveryState.Reconnected));
            }
            catch (Exception) { if (Current(s)) Fail(s, CatErrorCode.IceMediaFailed, "room_recovery_failed"); }
        });
    }
}
