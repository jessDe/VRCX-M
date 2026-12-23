using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VRCX.Server;
using VRCX.Sync;

var dir = Directory.CreateTempSubdirectory("VRCX-test-");
try
{
    var state = new State(dir.FullName, "usr_1", IPAddress.Parse("192.168.10.11"));
    state.Initialize();
    var code = state.Code();
    var tunnel = new State(dir.FullName, state.Account, IPAddress.Loopback, "sync.example.com");
    var publicPeer = Pairing.Parse(tunnel.Code());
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
}
finally
{
    SqliteConnection.ClearAllPools();
    dir.Delete(true);
}
