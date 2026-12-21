using Keke.CatRTC.Net.Audio;

namespace Keke.CatRTC.Net;

public sealed partial class CatRtcEngine
{
    private Session? Connected => _session is { } s && Current(s) ? s : null;
    private static bool CanMix(Session s) => s.Role == CatRole.Broadcaster && s.Sending &&
        Allowed(s.Room.LocalParticipant?.Permissions);

    /// <summary>Mute voice and its delay tails only. The capture clock remains open.</summary>
    public int SetMuteLocalMicIgnoreMusic(bool mute)
    {
        if (Connected is not { } s) return CatErrorCode.EngineUninitialized;
        // Accept a stricter voice-only mute while capture is suspended. Never
        // let an unmute during recovery override it on the next endpoint.
        if ((!mute && (s.NativeReconnect || s.Migrating)) ||
            (!CanMix(s) && !(mute && s.WantsCapture(Interlocked.Read(ref s.Intent)))))
            return CatErrorCode.PublishUnauthorized;
        s.Music.MuteVoice(mute);
        return CatErrorCode.Ok;
    }

    /// <summary>Decode a local WAV outside the real-time callback. Pass -1 for infinite repeat.</summary>
    public int PlayBackgroundMusic(string filePath, int loopCount = 1)
    {
        if (Connected is not { } s) return CatErrorCode.EngineUninitialized;
        if (!CanMix(s)) return CatErrorCode.PublishUnauthorized;
        if (loopCount is 0 or < -1 || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return CatErrorCode.InvalidArgument;
        long ticket = Interlocked.Read(ref s.Intent);
        long generation = s.Music.BeginLoad();
        short[] clip;
        try { clip = RoomMusic.Load(filePath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or
            FormatException or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
        {
            return CatErrorCode.InvalidArgument;
        }
        // A long decode must not restore a song after leave, revocation or an intervening mute.
        if (Connected != s || !CanMix(s) || ticket != Interlocked.Read(ref s.Intent))
            return CatErrorCode.PublishUnauthorized;
        return s.Music.Start(clip, loopCount, generation) ? CatErrorCode.Ok : CatErrorCode.PublishUnauthorized;
    }

    public void PauseAudioMixing() => Connected?.Music.Pause(true);
    public void ResumeAudioMixing() => Connected?.Music.Pause(false);
    public void StopAudioMixing() => Connected?.Music.Stop();
    public void AdjustAudioMixingPlayoutVolume(int volume) => Connected?.Music.Gain(local: volume);
    public void AdjustAudioMixingPublishVolume(int volume) => Connected?.Music.Gain(publish: volume);
    public int GetAudioMixingPositionMs() => Connected?.Music.Position ?? CatErrorCode.EngineUninitialized;
    public void SetAudioMixingPositionMs(int positionMs) => Connected?.Music.Seek(positionMs);

    public bool SetVoiceEffect(CatVoiceEffect effect)
    {
        if (Connected is not { } s || !Enum.IsDefined(effect)) return false;
        s.Music.Effects(voice: effect);
        return true;
    }

    public bool SetReverb(CatReverb reverb)
    {
        if (Connected is not { } s || !Enum.IsDefined(reverb)) return false;
        s.Music.Effects(reverb: reverb);
        return true;
    }

    public bool EnableInEarMonitoring(bool enabled) => Connected is { } s &&
        s.Music.Monitor(enabled, s.Audio.Route == "headphones" && CanMix(s));

    public bool SetInEarMonitoringVolume(int volume)
    {
        if (Connected is not { } s || volume is < 0 or > 100) return false;
        s.Music.Gain(monitor: volume);
        return true;
    }
}
