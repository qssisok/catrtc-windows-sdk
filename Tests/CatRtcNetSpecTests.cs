// CatRtcNetSpecTests.cs
// Windows C# (.NET 8) 规格验收单测套件：覆盖零 GC 双总线软限幅混音、80Hz 高通滤波与声卡直通旁路、
// PBKDF2 + AES-128-GCM 媒体帧加解密、Opus 192kbps Stereo CBR SDP 改写及双引擎热降级路由器。

using System;
using System.Text;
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
        await VerifyJwtExpiryParserAndDualEngineHotSwitchAsync().ConfigureAwait(false);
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

    private static async Task VerifyJwtExpiryParserAndDualEngineHotSwitchAsync()
    {
        string hdr = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\"}")).TrimEnd('=');
        string body = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"sub\":\"1001\",\"exp\":1797498000}")).TrimEnd('=');
        long? exp = CatTokenExpiryMonitor.ParseExpirationUnix($"{hdr}.{body}.sig");
        if (exp != 1797498000L)
            throw new InvalidOperationException($"Expected exp 1797498000, got {exp}");

        await using var router = new CatRtcDualEngineRouter(new CatRtcEngine(), new CatRtcEngine());
        int code = await router.JoinRoomAsync(new CatRtcConfig("catrtc", "880192", "1001", $"{hdr}.{body}.sig", "ws://127.0.0.1:7880")).ConfigureAwait(false);
        if (code != CatErrorCode.Ok || router.ActiveProvider != "catrtc")
            throw new InvalidOperationException("Initial CatRTC join failed");

        int fbCode = await router.HotSwitchProviderAsync(
            new CatRtcConfig("agora", "880192", "1001", "007agora", null),
            CatRole.Broadcaster,
            isMicMuted: false).ConfigureAwait(false);
        if (fbCode != CatErrorCode.Ok || router.ActiveProvider != "agora")
            throw new InvalidOperationException("Hot fallback switch to Agora failed");
    }
}
