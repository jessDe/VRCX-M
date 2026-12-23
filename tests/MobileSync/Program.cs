using System.Data.SQLite;
using System.Net;
using System.Text.RegularExpressions;
using VRCX.Sync;

static void Check(bool success, string message)
{
    if (!success) throw new Exception(message);
    Console.WriteLine("Passed " + message);
}

var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.sqlite3");
try
{
    using var db = new SQLiteConnection($"Data Source=\"{path}\";Version=3;PRAGMA journal_mode=WAL;", true);
    db.Open();
    void Sql(string sql)
    {
        using var cmd = new SQLiteCommand(sql, db);
        cmd.ExecuteNonQuery();
    }

    var schema = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schema.js"));
    foreach (Match m in Regex.Matches(schema, @"`(CREATE TABLE IF NOT EXISTS [^`]+)`"))
        Sql(m.Groups[1].Value.Replace("${dbVars.userPrefix}", "usr1"));
    Sql("""
        INSERT INTO usr1_friend_log_current VALUES ('usr_2', 'Alex', 'Trusted', 1);
        INSERT INTO usr1_notes VALUES ('usr_2', 'Alex', 'met in April', '');
        INSERT INTO favorite_world VALUES (1, '', 'wrld_3', 'Chill');
        INSERT INTO cache_world (id, name) VALUES ('wrld_3', 'Beach');
        INSERT INTO avatar_memos VALUES ('avtr_4', '', 'green');
        INSERT INTO gamelog_location (created_at, world_name, location) VALUES ('2026', 'Beach', 'private instance');
        """);

    using var server = new SyncServer(IPAddress.Loopback, 0, "usr_1", db.ConnectionString);
    var client = Pairing.Parse(server.Code.Replace("127.0.0.1", "192.168.1.1")) with { Host = IPAddress.Loopback };
    var lib = await client.SyncAsync(Library.Empty);
    Check(lib.Data.Entries.Count == 3 && lib.Data.Recent.Single().Name == "Beach" &&
        lib.Data.Entries[0].Detail.Contains("April") && lib.Data.Entries[1].Groups == "Chill", "initial snapshot");

    lib.Pending.Add(new("Friend", "usr_2", "", "nickname"));
    lib.Pending.Add(new("World", "wrld_3", "", "visit again"));
    lib.Pending.Add(new("Avatar", "avtr_4", "green", ""));
    await client.SyncAsync(lib);
    lib = await client.SyncAsync(lib);
    Check(lib.Pending.Count == 0 && lib.Data.Entries.Count == 2 &&
          lib.Data.Entries[0].Memo == "nickname" && lib.Data.Entries[1].Memo == "visit again", "create, delete and replay");

    Sql("UPDATE memos SET memo = 'PC'; DELETE FROM favorite_world; DELETE FROM world_memos;");
    lib.Pending.Add(new("Friend", "usr_2", "nickname", "phone"));
    lib.Pending.Add(new("World", "wrld_3", "visit again", "new"));
    lib = await client.SyncAsync(lib);
    Check(lib.Pending.Count == 2 && lib.Data.Entries[0].Memo == "PC" && lib.Data.Entries[1].Memo == "", "concurrent edit and removal");
    lib.Pending.Clear();
    lib.Pending.Add(new("Friend", "usr_2", "PC", "resolved"));
    lib = await client.SyncAsync(lib);
    Check(lib.Data.Entries.Single().Memo == "resolved", "resolution and removal propagation");

    async Task Reject(Pairing bad, string message)
    {
        try { await bad.SyncAsync(lib); }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or System.Net.Sockets.SocketException or InvalidDataException)
        {
            Check(true, message);
            return;
        }
        throw new Exception("Accepted " + message);
    }
    await Reject(client with { Pin = new byte[32] }, "bad certificate pin");
    await Reject(client with { Token = new string('0', 64) }, "bad token");
    await Reject(client with { Account = "usr_2" }, "wrong account");
    lib.Pending.Add(new("Friend", "usr_2", "resolved", "rollback"));
    lib.Pending.Add(new("Invalid", "usr_2", "", "invalid"));
    await Reject(client, "invalid batch");
    Check((await client.SyncAsync(Library.Empty)).Data.Entries.Single().Memo == "resolved", "transaction rollback");
    server.Dispose();
    await Reject(client, "revocation");
}
finally { File.Delete(path); }
