using System.Text;
using System.Text.Json;

namespace Keke.CatRTC.Net.Protocol;

/// <summary>Reads routing hints only. The gateway authenticates the ticket and decides permissions.</summary>
internal sealed class BusinessRoomTicket
{
    // Keep credentials out of record ToString() and exceptions. Readers see a coherent token/expiry pair.
    private sealed class Value(string raw, long expiration)
    {
        internal readonly string Raw = raw;
        internal readonly long Expiration = expiration;
    }

    private Value _value;
    internal string Uid { get; }
    internal string Room { get; }
    internal string Scene { get; }

    private BusinessRoomTicket(string uid, string room, string scene, Value value)
        => (Uid, Room, Scene, _value) = (uid, room, scene, value);

    internal Task<string> ProvideAsync(string uid, string room, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var value = Volatile.Read(ref _value);
        if (uid != Uid || room != Room || DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= value.Expiration)
            throw new InvalidOperationException("A fresh business ticket for this user and room is required.");
        return Task.FromResult(value.Raw);
    }

    internal bool Update(string appId, string token)
    {
        var next = Read(appId, token);
        if (next == null || next.Uid != Uid || next.Room != Room || next.Scene != Scene) return false;
        Interlocked.Exchange(ref _value, next._value);
        return true;
    }

    internal static BusinessRoomTicket? Read(string appId, string token)
    {
        if (token is not { Length: > 0 and <= 4096 }) return null;
        var parts = token.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            // Check compact JWT encoding and HS256 signature size, without any signing key.
            if (Decode(parts[2]).Length != 32) return null;
            using var header = JsonDocument.Parse(Decode(parts[0]));
            var h = header.RootElement;
            if (!UniqueFields(h) || Text(h, "alg") != "HS256" || Text(h, "typ") != "JWT") return null;
            using var payload = JsonDocument.Parse(Decode(parts[1]));
            var c = payload.RootElement;
            if (!UniqueFields(c, rejectMediaFields: true) || Text(c, "iss") != appId || Text(c, "aud") != "catrtc-join" ||
                !Boolean(c, "can_publish") || !Boolean(c, "can_subscribe")) return null;

            var uid = Text(c, "sub");
            var room = Text(c, "room_id");
            var scene = Text(c, "scene");
            if (!Identity(uid, 128, "catrtc-worker-") || !Identity(room, 72, "ca17.") ||
                scene is not ("party_voice" or "1v1_voice")) return null;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!Integer(c, "iat", out var issued) || issued <= 0 || issued > now + 5 ||
                !Integer(c, "exp", out var expires) || expires <= now || expires <= issued || expires - issued > 3600 ||
                c.TryGetProperty("nbf", out _) && (!Integer(c, "nbf", out var start) || start < 0 || start > now)) return null;

            return new BusinessRoomTicket(uid, room, scene, new Value(token, expires));
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static byte[] Decode(string part)
    {
        if (part.Length == 0 || part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new FormatException();
        var base64 = part.Replace('-', '+').Replace('_', '/');
        var bytes = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
        if (Convert.ToBase64String(bytes).TrimEnd('=') != base64) throw new FormatException();
        return bytes;
    }

    private static bool UniqueFields(JsonElement value, bool rejectMediaFields = false)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // The gateway's JSON reader may bind field names case-insensitively.
        if (rejectMediaFields) names.UnionWith(["video", "app_id"]);
        return value.EnumerateObject().All(p => names.Add(p.Name));
    }

    private static string Text(JsonElement obj, string field) =>
        obj.TryGetProperty(field, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString()! : "";

    private static bool Boolean(JsonElement obj, string field) =>
        obj.TryGetProperty(field, out var x) && x.ValueKind is JsonValueKind.True or JsonValueKind.False;

    private static bool Integer(JsonElement obj, string field, out long value)
    {
        value = 0;
        return obj.TryGetProperty(field, out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetInt64(out value);
    }

    private static bool Identity(string text, int maxBytes, string reserved) =>
        text.Length != 0 && text.Trim() == text && !text.Any(char.IsControl) &&
        Encoding.UTF8.GetByteCount(text) <= maxBytes && !text.StartsWith(reserved, StringComparison.Ordinal);
}
