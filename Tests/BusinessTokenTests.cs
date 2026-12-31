using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Keke.CatRTC.Net.Protocol;

namespace Keke.CatRTC.Net.Tests;

internal static class BusinessTokenTests
{
    private const string App = "app10001", User = "1001", Room = "880192", Media = "ca17.isolated";
    private static readonly Uri Origin = new("https://gateway.example.test:8443/");

    private static string Encode(byte[] input) =>
        Convert.ToBase64String(input).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Segment(object obj) => Encode(JsonSerializer.SerializeToUtf8Bytes(obj));

    private static void Check(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException("Business ticket test failed: " + step);
    }

    private static async Task RejectAsync(Func<Task> request)
    {
        try { await request(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Accepted a request outside the ticket scope");
    }

    public static async Task RunAsync()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var claims = new Dictionary<string, object>
        {
            ["iss"] = App, ["aud"] = "catrtc-join", ["sub"] = User, ["room_id"] = Room,
            ["scene"] = "1v1_voice", ["can_publish"] = false, ["can_subscribe"] = true,
            ["iat"] = now, ["exp"] = now + 3600
        };
        // Placeholder signature bytes: only the server authenticates the token.
        var header = Segment(new { alg = "HS256", typ = "JWT" });
        var signature = Encode(new byte[32]);
        string Ticket(string key = "", object? value = null)
        {
            var body = new Dictionary<string, object>(claims);
            if (value == null) body.Remove(key); else body[key] = value;
            return header + "." + Segment(body) + "." + signature;
        }

        string initial = Ticket(), next = Ticket("can_publish", true);
        using var gateway = CatGatewayClient.FromBusinessToken(Origin, App, initial);
        var maxUid = new string('界', 42) + "12";
        var maxRoom = new string('界', 24);
        using var unicode = CatGatewayClient.FromBusinessToken(Origin, App, Ticket("sub", maxUid));
        using var longRoom = CatGatewayClient.FromBusinessToken(Origin, App, Ticket("room_id", maxRoom));
        Check(unicode.UserId == maxUid && longRoom.BusinessRoomId == maxRoom, "UTF-8 byte limits");
        int padding = (4096 - Ticket("padding", "").Length) * 3 / 4;
        var full = Enumerable.Range(padding - 2, 5).Select(n => Ticket("padding", new string('x', n)))
            .Single(token => token.Length == 4096);
        Check(gateway.UpdateBusinessToken(full), "4096 byte token");
        Check(gateway.AppId == App && gateway.UserId == User && gateway.BusinessRoomId == Room, "identity");
        using var old = new CatGatewayClient(new Uri(Origin, "client"), App, User, (_, _, _) => Task.FromResult(initial));
        Check(old.BusinessRoomId == null && !old.UpdateBusinessToken(next), "legacy provider");
        using var development = CatGatewayClient.FromBusinessToken(new Uri("http://127.0.0.1:8123"), App,
            Ticket("scene", "party_voice"), allowInsecureDevelopment: true);
        Check(development.BusinessRoomId == Room && !development.UpdateBusinessToken(initial), "development scene");
        foreach (string url in new[] { "http://localhost/", "https://example.org/base", "https://example.org/a/..",
            "https://example.org//", "https://a@example.org", "https://example.org?q=x", "https://example.org#x" })
        {
            try { using var invalid = CatGatewayClient.FromBusinessToken(new Uri(url), App, initial); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException("Invalid gateway origin accepted");
        }
        var duplicate = JsonSerializer.Serialize(claims).Replace("{", "{\"sub\":\"1002\",");
        var malformed = new[] {
            "", "Bearer " + initial, initial + ".extra", initial + "=", initial[..^1], "bad.payload.sig",
            new string('x', 4097), initial.Replace(header, Segment(new { alg = "none", typ = "JWT" })),
            initial.Replace(header, Segment(new { alg = "HS256", typ = "other" })),
            header + "." + Encode(Encoding.UTF8.GetBytes(duplicate)) + "." + signature,
            Ticket("iss", "otherApp"), Ticket("aud", "catrtc-admin"), Ticket("scene", "unsupported"),
            Ticket("video", new { roomJoin = true }), Ticket("app_id", App), Ticket("sub", "user\n"),
            Ticket("Video", new { roomJoin = true }), Ticket("sub", maxUid + "1"), Ticket("room_id", maxRoom + "1"),
            Ticket("padding", new string('x', padding + 2)), Ticket("iat", 0), Ticket("exp", now + .5),
            Ticket("sub", "catrtc-worker-test"), Ticket("room_id", "ca17.hidden"), Ticket("room_id", new string('中', 25)),
            Ticket("sub", ""), Ticket("sub", 1001), Ticket("room_id", " "), Ticket("can_publish", "false"),
            Ticket("can_subscribe", 1), Ticket("iat", now + 40), Ticket("exp", now), Ticket("exp", now + 3601),
            Ticket("iat", now + .25), Ticket("nbf", now + 90), Ticket("nbf", "wrong"), Ticket("nbf", -1)
        };
        foreach (var bad in malformed.Concat(claims.Keys.Select(key => Ticket(key))))
        {
            Check(!gateway.UpdateBusinessToken(bad), "invalid update");
            try { using var invalid = CatGatewayClient.FromBusinessToken(Origin, App, bad); }
            catch (ArgumentException e) when (bad.Length == 0 || !e.ToString().Contains(bad, StringComparison.Ordinal)) { continue; }
            throw new InvalidOperationException("Malformed ticket accepted");
        }
        Check(gateway.UpdateBusinessToken(Ticket("nbf", 0)) &&
            gateway.UpdateBusinessToken(Ticket("nbf", now - 1)), "valid nbf");
        Check(!gateway.UpdateBusinessToken(Ticket("sub", "1002")) &&
            !gateway.UpdateBusinessToken(Ticket("room_id", "other")), "immutable scope");

        string jwt = "e30." + Segment(new { sub = User, app_id = App, room_id = Room, exp = now + 900,
            video = new { room = Media, roomJoin = true } }) + ".test";
        var session = new { provider = "catrtc", route_version = 9, uid = User, app_id = App, room_id = Room,
            media_room_id = Media, token = jwt, catrtc_config = new { ws_url = "wss://media.example.test" } };
        var handler = new CatRtcNetSpecTests.StubGateway { Response = new { code = 0, data = session } };
        using var http = new HttpClient(handler);
        using var client = new CatGatewayClient(Origin, App, BusinessRoomTicket.Read(App, initial)!, false, http);
        var cfg = await client.FetchJoinConfigAsync(Room);
        Check(handler.Auth == "Bearer " + initial && handler.App == App && handler.Path == "/v2/rtc/token" &&
            handler.Body.GetProperty("scene").GetString() == "1v1_voice" && cfg.Token == jwt, "token exchange");
        await RejectAsync(() => client.FetchJoinConfigAsync("different"));
        await RejectAsync(() => client.FetchRouteAsync("another", Room));
        await RejectAsync(() => client.ReportTelemetryAsync(cfg with { RoomId = "other" }, "leave", null));
        await RejectAsync(() => client.ReportFallbackAsync(cfg with { AppId = "otherapp" }, 2001, "test"));
        Check(client.UpdateBusinessToken(next) && !client.UpdateBusinessToken(Ticket("scene", "party_voice")), "rotation");
        await client.FetchJoinConfigAsync(User, Room, isHost: true, developmentSeat: true);
        Check(handler.Auth == "Bearer " + next && handler.Seat == null &&
            handler.Body.GetProperty("scene").GetString() == "1v1_voice", "replacement retained");
        await client.FetchRouteAsync(User, Room);
        Check(handler.Auth == "Bearer " + next, "route credentials");
        await client.ReportFallbackAsync(cfg, 2001, "test");
        Check(handler.Auth == "Bearer " + next, "fallback credentials");
        await client.ReportTelemetryAsync(cfg, "leave", null);
        Check(handler.Auth == "Bearer " + jwt, "media credentials");
        Parallel.For(0, 64, i => {
            Check(client.UpdateBusinessToken(i % 2 == 0 ? initial : next), "concurrent ticket rotation");
            Check(!client.UpdateBusinessToken(Ticket("room_id", "other")), "concurrent invalid ticket");
        });
        await client.FetchJoinConfigAsync(Room);
        Check(handler.Auth == "Bearer " + initial || handler.Auth == "Bearer " + next, "coherent rotation");
        Console.WriteLine("PASS app ticket scope, strict origin, 1v1, rotation and media authorization");
    }
}
