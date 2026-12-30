using System.Data.SQLite;
using System.Net;
using System.Text.RegularExpressions;
using VRCX.Sync;

if (args is ["--docker", var port])
{
    await ServerCheck.Run(int.Parse(port));
    return;
}

await TestDockerSession.Run();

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
    await client.RequestLogin("ABC123XY", default);
    Check(server.PendingLogin == "ABC123XY" && !server.TakeLogin("usr_2", "ABC123XY") &&
        !server.TakeLogin("usr_1", "WRONG123") && server.TakeLogin("usr_1", "ABC123XY") &&
        !server.TakeLogin("usr_1", "ABC123XY"), "approve only the matching signed-in account and code once");
    using var phone = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
    phone.Open();
    void PhoneSql(string sql)
    {
        using var cmd = phone.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
    long Count(System.Data.Common.DbConnection connection, string table)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM " + table;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
    foreach (Match m in Regex.Matches(schema, @"`(CREATE TABLE IF NOT EXISTS [^`]+)`"))
        PhoneSql(m.Groups[1].Value.Replace("${dbVars.userPrefix}", "usr1"));
    PhoneSql("""
        INSERT INTO gamelog_location (created_at,location,world_name,time) VALUES ('2026','private instance','Beach',120000);
        INSERT INTO gamelog_join_leave (created_at,type,display_name) VALUES ('2026','OnPlayerJoined','Alex');
        INSERT INTO favorite_world VALUES (1,'2026','wrld_9','Test');
        INSERT INTO usr1_friend_log_history (created_at,user_id,type) VALUES ('2026','usr_9','Friend');
        INSERT INTO avatar_tags VALUES ('avtr_1','red',NULL);
        """);
    Sql("""
        INSERT INTO favorite_friend VALUES (1,'2026','usr_2','Test');
        INSERT INTO usr1_notifications (id,message) VALUES ('not_1','hello');
        CREATE TABLE usr2_feed_status (id INTEGER PRIMARY KEY, created_at TEXT);
        INSERT INTO usr2_feed_status VALUES (1,'other');
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<1234)
        INSERT INTO usr1_feed_status (created_at,user_id,status) SELECT i,'usr_2','Online' FROM n;
        """);
    // Both clients observed the same login before the first merge. Keep each
    // original timestamp, preserve existing duplicates, and ignore new copies.
    Sql("""
        INSERT INTO usr1_feed_online_offline(created_at,user_id,type,location) VALUES
            ('2026-12-23T15:12:28.186Z','usr_near','Online','private'),
            ('2026-12-22T15:12:28.186Z','usr_existing','Online','private'),
            ('2026-12-22T15:12:28.251Z','usr_existing','Online','private');
        """);
    PhoneSql("""
        INSERT INTO usr1_feed_online_offline(created_at,user_id,type,location)
        VALUES ('2026-12-23T15:12:28.717Z','usr_near','Online','private');
        """);
    var merged = await client.SyncAsync(Library.Empty, default, phone);
    Check(merged.FeedUntil == 0, "direct pairing never disables local Feed recording");
    Check(Count(db, "usr1_feed_online_offline WHERE user_id='usr_existing'") == 2, "existing Feed history untouched");
    Check(Count(db, "usr1_feed_online_offline WHERE user_id='usr_near'") == 1 &&
        Count(phone, "usr1_feed_online_offline WHERE user_id='usr_near'") == 1, "same login merges in both directions");
    foreach (var target in new System.Data.Common.DbConnection[] { db, phone })
    {
        using var insert = target.CreateCommand();
        insert.CommandText = """
            INSERT OR IGNORE INTO usr1_feed_online_offline(created_at,user_id,type,location)
            VALUES ('2026-12-23T15:12:28.251Z','usr_near','Online','private')
            """;
        Check(insert.ExecuteNonQuery() == 0, "late local observation returns no inserted row");
    }
    PhoneSql("""
        INSERT INTO usr1_feed_online_offline(created_at,user_id,type,location) VALUES
            ('2026-12-23T15:12:28.800Z','usr_near','Offline','private'),
            ('2026-12-23T15:12:28.900Z','usr_near','Online','private'),
            ('2026-12-23T15:12:28.950Z','usr_near','Online','another'),
            ('2026-12-23T15:12:28.950Z','usr_other','Online','private'),
            ('2026-12-23T15:12:31.000Z','usr_near','Online','another');
        """);
    Check(merged.Data.Entries.Any(e => e.Id == "wrld_9") && Count(db, "gamelog_join_leave") == 1 &&
        Count(db, "avatar_tags") == 1 && Count(db, "usr1_friend_log_history") == 1 &&
        Count(db, "gamelog_location WHERE time=120000") == 1, "mobile history, tags, favorites and completed duration reach PC");
    Check(Count(phone, "usr1_feed_status") == 1234 && Count(phone, "usr1_notifications") == 1 &&
        Count(phone, "favorite_friend") == 1 && Count(phone, "sqlite_master WHERE name='usr2_feed_status'") == 0,
        "multi-page PC history to phone, isolated per account");
    PhoneSql("INSERT INTO usr1_feed_status (created_at,user_id,status) VALUES ('new','usr_3','Offline')");
    await client.SyncAsync(merged, default, phone);
    await client.SyncAsync(merged, default, phone);
    Check(Count(db, "usr1_feed_status") == 1235 && Count(phone, "usr1_feed_status") == 1235 &&
        Count(db, "favorite_world") == 1 && Count(phone, "favorite_friend") == 1, "incremental merge and replay without duplicate rows");
    Check(Count(db, "usr1_feed_online_offline WHERE user_id='usr_near'") == 5 &&
        Count(phone, "usr1_feed_online_offline WHERE user_id='usr_near'") == 5 &&
        Count(db, "usr1_feed_online_offline WHERE user_id='usr_other'") == 1,
        "rapid relogin, different location, different user and later event survive replay");
    // Drop a batch midway through an insert, then retry with the same stable
    // PC database identity. No partial page or skipped rows should remain.
    Sql("""
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<700)
        INSERT INTO usr1_feed_status (created_at,user_id,status) SELECT i,'usr_retry','Offline' FROM n;
        """);
    PhoneSql("""
        CREATE TRIGGER interrupt_merge BEFORE INSERT ON usr1_feed_status
        WHEN NEW.user_id='usr_retry' AND NEW.created_at='560'
        BEGIN SELECT RAISE(ABORT,'test interruption'); END;
        """);
    try { await client.SyncAsync(merged, default, phone); throw new Exception("Expected interrupted merge"); }
    catch (Microsoft.Data.Sqlite.SqliteException)
    {
        Check(Count(phone, "usr1_feed_status WHERE user_id='usr_retry'") == 480, "only complete pages commit on interruption");
    }
    PhoneSql("DROP TRIGGER interrupt_merge");
    var dockerPeer = client with { IsServer = true };
    using var session = new DockerSession(dockerPeer, "test-pairing", Path.GetDirectoryName(path)!);
    using var hub = new HubClient(session, dockerPeer.Account, db.ConnectionString);
    await dockerPeer.SyncAsync(merged, default, phone);
    Check(hub.Code == session.Code && dockerPeer.DownloadHistory().Sum() > 4096 && client.DownloadHistory().Sum() == 0,
        "Docker meter includes database pages and preserves the pairing code");
    Check(Count(phone, "usr1_feed_status WHERE user_id='usr_retry'") == 700, "interrupted merge resumes without duplication");
    server.Dispose();
    await Reject(client, "revocation");
}
finally { File.Delete(path); }
