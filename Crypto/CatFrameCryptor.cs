// CatFrameCryptor.cs & CatOpusSdpRewriter.cs
// Windows C# 端到端 AES-128-GCM 帧加密 (PBKDF2-HMAC-SHA256 1000 次迭代) 与 Opus 192kbps Stereo CBR SDP 改写。
// 权威规范见 kb/02-audio-quality-and-3a-spec.md 第二节与第五节。

using System;
using System.Security.Cryptography;
using System.Text;

namespace Keke.CatRTC.Net.Crypto;

public sealed class CatFrameCryptor
{
    public const int Pbkdf2Iterations = 1000;
    public const int Aes128KeyBytes = 16;
    public const int GcmNonceBytes = 12;
    public const int GcmTagBytes = 16;

    private readonly byte[] _key16;

    public CatFrameCryptor(string passphrase, string salt)
    {
        _key16 = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            Encoding.UTF8.GetBytes(salt),
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            Aes128KeyBytes);
    }

    public byte[] EncryptOpusPayload(ReadOnlySpan<byte> plainOpus, byte keyIndex = 0, int unencryptedHeaderBytes = 0)
    {
        int headerLen = Math.Clamp(unencryptedHeaderBytes, 0, plainOpus.Length);
        ReadOnlySpan<byte> aad = plainOpus[..headerLen];
        ReadOnlySpan<byte> body = plainOpus[headerLen..];

        Span<byte> nonce = stackalloc byte[GcmNonceBytes];
        RandomNumberGenerator.Fill(nonce);

        byte[] output = new byte[headerLen + body.Length + GcmTagBytes + GcmNonceBytes + 2];
        aad.CopyTo(output.AsSpan(0, headerLen));

        Span<byte> cipherDest = output.AsSpan(headerLen, body.Length);
        Span<byte> tagDest = output.AsSpan(headerLen + body.Length, GcmTagBytes);

        using var gcm = new AesGcm(_key16, GcmTagBytes);
        gcm.Encrypt(nonce, body, cipherDest, tagDest, aad);

        nonce.CopyTo(output.AsSpan(headerLen + body.Length + GcmTagBytes, GcmNonceBytes));
        output[^2] = GcmNonceBytes;
        output[^1] = keyIndex;
        return output;
    }

    public byte[] DecryptOpusPayload(ReadOnlySpan<byte> encryptedOpus)
    {
        if (encryptedOpus.Length < GcmTagBytes + 4)
        {
            throw new CryptographicException("Frame too short for AES-128-GCM");
        }

        int ivLen = encryptedOpus[^2];
        if (ivLen <= 0 || ivLen > 16 || encryptedOpus.Length < ivLen + 2 + GcmTagBytes)
        {
            throw new CryptographicException("Invalid FrameCryptor IV length");
        }

        int ivStart = encryptedOpus.Length - 2 - ivLen;
        ReadOnlySpan<byte> nonce = encryptedOpus.Slice(ivStart, ivLen);
        ReadOnlySpan<byte> frameBody = encryptedOpus[..ivStart];

        using var gcm = new AesGcm(_key16, GcmTagBytes);
        foreach (int unenc in new[] { 0, 1 })
        {
            if (frameBody.Length < unenc + GcmTagBytes) continue;
            ReadOnlySpan<byte> aad = frameBody[..unenc];
            int cipherLen = frameBody.Length - unenc - GcmTagBytes;
            ReadOnlySpan<byte> cipher = frameBody.Slice(unenc, cipherLen);
            ReadOnlySpan<byte> tag = frameBody.Slice(unenc + cipherLen, GcmTagBytes);

            byte[] plainOut = new byte[unenc + cipherLen];
            aad.CopyTo(plainOut.AsSpan(0, unenc));
            try
            {
                gcm.Decrypt(nonce, cipher, tag, plainOut.AsSpan(unenc, cipherLen), aad);
                return plainOut;
            }
            catch (CryptographicException)
            {
                // try next unencrypted header size
            }
        }

        throw new CryptographicException("AES-128-GCM authentication tag mismatch");
    }
}

public static class CatOpusSdpRewriter
{
    public static string GetFmtpParameters(CatAudioProfile profile) => profile switch
    {
        CatAudioProfile.VoiceChat => "minptime=10;useinbandfec=1;usedtx=1;stereo=0;sprop-stereo=0;maxaveragebitrate=48000",
        CatAudioProfile.MusicStereo => "minptime=10;useinbandfec=1;usedtx=0;stereo=1;sprop-stereo=1;maxaveragebitrate=128000;cbr=0",
        CatAudioProfile.StudioDirect => "minptime=10;useinbandfec=1;usedtx=0;stereo=1;sprop-stereo=1;maxaveragebitrate=192000;cbr=1",
        _ => "minptime=10;useinbandfec=1;usedtx=0;stereo=1;sprop-stereo=1;maxaveragebitrate=192000;cbr=1"
    };

    public static string RewriteSdp(string sdp, CatAudioProfile profile)
    {
        string sep = sdp.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] lines = sdp.Split(sep);
        string? opusPt = null;

        foreach (string line in lines)
        {
            if (line.StartsWith("a=rtpmap:", StringComparison.OrdinalIgnoreCase) &&
                line.Contains("opus/48000", StringComparison.OrdinalIgnoreCase))
            {
                int space = line.IndexOf(' ');
                if (space > "a=rtpmap:".Length)
                {
                    opusPt = line["a=rtpmap:".Length..space];
                    break;
                }
            }
        }

        if (opusPt is null) return sdp;

        string fmtpPrefix = $"a=fmtp:{opusPt} ";
        string targetLine = fmtpPrefix + GetFmtpParameters(profile);

        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith(fmtpPrefix, StringComparison.Ordinal))
            {
                lines[i] = targetLine;
            }
        }
        return string.Join(sep, lines);
    }
}
