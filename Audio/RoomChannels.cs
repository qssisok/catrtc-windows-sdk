namespace Keke.CatRTC.Net.Audio;

/// <summary>Publishing follows the current grant. Monitoring and receiving are independent of uplink policy.</summary>
internal readonly record struct RoomChannels(int Requested, int Publish, int Output, string? Fallback)
{
    internal static RoomChannels Select(CatRtcConfig config, bool preferStereo)
    {
        if (config.AudioProfile == CatAudioProfile.VoiceChat) return new(1, 1, 1, null);
        if (!preferStereo) return new(1, 1, 2, null);
        return config.StereoSupported ? new(2, 2, 2, null) : new(2, 1, 2, "server");
    }
}
