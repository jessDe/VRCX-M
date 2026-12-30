using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VRCX.Server;
using VRCX.Server.VRChat;
using VRCX.Sync;

const string publicCode = "ABCD1234";
const string secret = "dc_private";
const string complete = "https://vrchat.com/home/device?code=ABCD1234&source=app&locale=en";
if (DeviceCode.ApprovalLink(complete, publicCode, secret).AbsoluteUri != complete)
    throw new Exception("Lost the verification URL returned by VRChat");
foreach (var invalid in new[] { "", complete.Replace("https:", "http:"), complete.Replace("vrchat.com", "vrchat.com.example.org"),
    complete.Replace("vrchat.com", "vrchat.com@other.example.org"), complete.Replace(publicCode, "OTHER"),
    complete + "&deviceCode=dc_private", complete + "&secret=dc%5Fprivate" })
{
    if (DeviceCode.ApprovalLink(invalid, publicCode, secret).AbsoluteUri != "https://vrchat.com/home/device?code=ABCD1234&source=app")
        throw new Exception("Unsafe device approval link");
}
Console.WriteLine("Passed VRChat verification URL, account code and polling secret checks");
await TestLogin.Run();
await TestRenewal.Run();
await TestFriendProfiles.Run();
await TestMediaCache.Run();

var dir = Directory.CreateTempSubdirectory("VRCX-test-");
try
{
    var state = new State(dir.FullName, "usr_1", IPAddress.Parse("192.168.10.11"));
    state.Initialize();
    var code = state.Code();
    var tunnel = new State(dir.FullName, state.Account, IPAddress.Loopback, "sync.example.com");
    var publicPeer = Pairing.Parse(tunnel.Code());
    var page = QrDisplay.ImagePage(tunnel.Code());
    if (!page.Contains("data:image/png;base64,iVBOR") || page.Contains(publicPeer.Token))
        throw new Exception("Invalid offline QR page");
    if (publicPeer.Domain != tunnel.Domain || publicPeer.Port != 443 || !publicPeer.IsServer ||
        publicPeer.Token != Pairing.Parse(code).Token || !publicPeer.Pin.SequenceEqual(Pairing.Parse(code).Pin))
        throw new Exception("Tunnel pairing changed the server identity");
    state.Initialize();
    if (state.Code() != code || !Pairing.Parse(code).IsServer) throw new Exception("Lost pairing after restart");
    state.Rotate();
    if (state.Code() == code) throw new Exception("Pairing secret not rotated");
    try
    {
        new State(dir.FullName, "usr_2", state.Host).Initialize();
        throw new Exception("Shared an account volume");
    }
    catch (InvalidDataException) { Console.WriteLine("Passed stable identity, rotation and volume isolation"); }

    await TestRenewal.RunTracker(state);
    var tracker = new Tracker(state);
    var timestamp = DateTime.UtcNow;
    void Record(string type, object content)
    {
        tracker.Record(JsonSerializer.Serialize(new { type, content = JsonSerializer.Serialize(content) }), timestamp);
        timestamp = timestamp.AddMinutes(1);
    }
    var friend = new { userId = "usr_other", user = new { displayName = "Test", status = "active", statusDescription = "Hello" },
        location = "wrld_test:12345", world = new { name = "Test Room" } };
    Record("friend-add", friend);
    Record("friend-online", friend);
    Record("friend-online", friend);
    Record("friend-location", friend);
    Record("friend-location", friend);
    Record("friend-update", friend);
    Record("friend-update", friend);
    Record("friend-offline", new { userId = "usr_other" });
    Record("unrelated", friend);
    timestamp = timestamp.AddMinutes(1);
    tracker.Presence.Flush(timestamp);
    Record("friend-delete", new { userId = "usr_other" });
    using var db = new SqliteConnection(state.Connection);
    db.Open();
    void Count(string table, long expected)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM usr1_{table}";
        if ((long)cmd.ExecuteScalar()! != expected) throw new Exception(table);
        Console.WriteLine("Passed " + table);
    }
    Count("feed_online_offline WHERE display_name='Test'", 2);
    Count("feed_status WHERE status_description='Hello'", 1);
    Count("feed_gps WHERE world_name='Test Room'", 1);
    Count("friend_log_history", 2);
    Count("friend_log_current", 0);
    await TestGateway.Run(state);
    Count("friend_log_history WHERE user_id='usr_visible' AND type='DisplayName' AND previous_display_name='Visible' AND display_name='Renamed'", 1);
    Count("friend_log_history WHERE user_id='usr_visible' AND type='TrustLevel' AND previous_trust_level='New User' AND trust_level='User'", 1);
    Count("friend_log_current WHERE user_id='usr_simultaneous'", 0);
    await TestFeed.Run(state, db);
    TestInstanceTimers.Run(state);
}
finally
{
    SqliteConnection.ClearAllPools();
    dir.Delete(true);
}
