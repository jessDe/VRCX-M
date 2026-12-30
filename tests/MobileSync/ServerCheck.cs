using System.Data.SQLite;
using System.Net;
using System.Text.RegularExpressions;
using VRCX.Sync;

internal static class ServerCheck
{
    // Use only a disposable test instance, published to localhost.
    internal static async Task Run(int port)
    {
        var code = Console.ReadLine() ?? throw new InvalidDataException();
        var peer = Pairing.Parse(code);
        if (peer.Account != "usr_22222222-1111-4444-9999-000000000001" || !peer.IsServer)
            throw new InvalidOperationException("Use the disposable server test account.");
        using var proxy = peer.Domain == null ? null : new TestTunnel(port);
        peer = proxy == null ? peer with { Host = IPAddress.Loopback, Port = port } : proxy.Route(peer);
        if (proxy != null) await TestTunnel.CheckRoute(port);
        // Feed the old code on a second private stdin line only when checking
        // an upgraded, disposable server with no live VRChat credentials.
        if (Environment.GetEnvironmentVariable("VRCX_TEST_UPGRADE") == "1")
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var old = Pairing.Parse(Console.ReadLine() ?? throw new InvalidDataException());
            if (old.Account != peer.Account || !old.Pin.SequenceEqual(peer.Pin) || old.Token == peer.Token)
                throw new Exception("Unexpected pairing identity after upgrade");
            old = proxy == null ? old with { Host = IPAddress.Loopback, Port = port } : proxy.Route(old);
            if ((await old.SyncAsync(Library.Empty, timeout.Token)).Data.Account != peer.Account ||
                (await old.CallAsync("auth/user", ct: timeout.Token)).Status != 403)
                throw new Exception("Prior token must only grant sync");
            var calls = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => peer.CallAsync("auth/user", ct: timeout.Token)));
            if (calls.Any(reply => reply.Status != 503 || reply.Bytes != null))
                throw new Exception("Unsigned Docker should report unavailable across pooled API connections");
            Console.WriteLine("Passed Docker upgrade, previous code restricted to sync and pooled requests without a session");
        }
        var p = DatabaseMerge.Prefix(peer.Account);
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.sqlite3");
        var name = Guid.NewGuid().ToString("N");
        var user = "usr_" + name;
        try
        {
            using var pc = new SQLiteConnection($"Data Source=\"{path}\";Version=3;PRAGMA journal_mode=WAL;", true);
            pc.Open();
            using var mobile = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
            mobile.Open();
            void Sql(System.Data.Common.DbConnection db, string sql)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
            string Read(string sql)
            {
                using var cmd = pc.CreateCommand();
                cmd.CommandText = sql;
                return cmd.ExecuteScalar()?.ToString() ?? "";
            }
            var schema = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schema.js"));
            foreach (Match m in Regex.Matches(schema, @"`(CREATE TABLE IF NOT EXISTS [^`]+)`"))
            {
                var statement = m.Groups[1].Value.Replace("${dbVars.userPrefix}", p);
                Sql(pc, statement);
                Sql(mobile, statement);
            }
            Sql(pc, $"""
                INSERT INTO {p}_friend_log_current VALUES ('{user}','Test Friend','Known',1);
                INSERT INTO {p}_notes VALUES ('{user}','Test Friend','note','2026');
                INSERT INTO memos VALUES ('{user}','2026','PC');
                INSERT INTO {p}_feed_online_offline(created_at,user_id,type) VALUES ('{name}','{user}','Online');
                """);
            using var hub = new HubClient(peer, peer.Account, pc.ConnectionString);
            await hub.Sync(default);
            if (proxy != null)
            {
                foreach (var invalid in new[] { peer with { Pin = new byte[32] }, peer with { Token = new string('0',64) } })
                {
                    try { await invalid.SyncAsync(Library.Empty); }
                    catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException
                        or System.Net.WebSockets.WebSocketException) { continue; }
                    throw new Exception("Tunnel accepted an invalid server pin or token");
                }
                Console.WriteLine("Passed inner certificate pin and token checks through WSS");
            }
            Sql(mobile, $"INSERT INTO gamelog_location(created_at,world_name,location) VALUES ('{name}','Test World','room')");
            var library = await peer.SyncAsync(Library.Empty, default, mobile);
            var record = library.Data.Entries.Single(e => e.Id == user);
            if (record.Name != "Test Friend" || record.Memo != "PC" || !record.Detail.Contains("note"))
                throw new Exception("Missing PC directory/memo");
            using var check = mobile.CreateCommand();
            check.CommandText = $"SELECT COUNT(*) FROM {p}_feed_online_offline WHERE user_id='{user}'";
            if ((long)check.ExecuteScalar()! != 1) throw new Exception("Missing feed");
            Console.WriteLine("Passed PC to Docker to mobile, including directory and feed");
            library.Pending.Add(new Edit("Friend", user, "PC", "Mobile"));
            await peer.SyncAsync(library, default, mobile);
            await hub.Sync(default);
            if (Read("SELECT memo FROM memos WHERE user_id='" + user + "'") != "Mobile" ||
                Read($"SELECT world_name FROM gamelog_location WHERE created_at='{name}'") != "Test World")
                throw new Exception("Missing phone change");
            Console.WriteLine("Passed mobile to Docker to PC without direct device pairing");
            Sql(pc, $"UPDATE memos SET memo='New PC' WHERE user_id='{user}'");
            await peer.SyncAsync(Library.Empty with { Pending = [new("Friend", user, "Mobile", "New phone")] });
            await hub.Sync(default);
            if (hub.Conflicts.Single(c => c.Id == user).Remote != "New phone") throw new Exception("Conflict missing");
            hub.Resolve("Friend", user, false);
            await hub.Sync(default);
            if (Read($"SELECT memo FROM memos WHERE user_id='{user}'") != "New phone") throw new Exception("Resolution failed");
            Console.WriteLine("Passed simultaneous memo changes and resolution");
        }
        finally { File.Delete(path); }
    }
}
