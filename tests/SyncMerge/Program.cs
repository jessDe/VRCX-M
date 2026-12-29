using System.Data.Common;
using System.Data.SQLite;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using VRCX.Sync;

// Use the real schema, both SQLite providers and the framed client/server protocol.
// The only transport is a private local pipe. Each database disappears on close.
const string account = "usr_1";
string[] caches = ["cache_world", "cache_avatar"];
var counts = new Dictionary<string, int>
{
    ["usr1_notifications"] = 541, ["usr1_notifications_v2"] = 543,
    ["cache_world"] = 543, ["cache_avatar"] = 543
};
var failures = new List<string>();
using var pc = new SQLiteConnection("Data Source=:memory:;Version=3;", true);
using var host = new SqliteConnection("Data Source=:memory:");
using var phone = new SqliteConnection("Data Source=:memory:");
DbConnection[] devices = [pc, host, phone];
var schema = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schema.js"));
foreach (var db in devices)
{
    db.Open();
    foreach (Match m in Regex.Matches(schema, @"`(CREATE TABLE IF NOT EXISTS [^`]+)`"))
        Execute(db, m.Groups[1].Value.Replace("${dbVars.userPrefix}", DatabaseMerge.Prefix(account)));
}

static void Execute(DbConnection db, string sql)
{
    using var command = db.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
}

static long Count(DbConnection db, string sql)
{
    using var command = db.CreateCommand();
    command.CommandText = "SELECT count(*) FROM " + sql;
    return Convert.ToInt64(command.ExecuteScalar());
}

void Check(bool ok, string description)
{
    if (!ok) failures.Add(description);
    Console.WriteLine((ok ? "Passed " : "FAILED ") + description);
}

void Verify(string sql, string description)
{
    var missing = devices.Where(db => Count(db, sql) != 1)
        .Select(db => db == pc ? "PC" : db == host ? "host" : "phone").ToArray();
    Check(missing.Length == 0, missing.Length == 0 ? description : $"{description} ({string.Join(", ", missing)})");
}

async Task<int> Exchange(DbConnection source, bool revisions = true)
{
    var desktop = source == pc;
    var client = new DatabaseMerge(source, account, desktop, revisions);
    var server = new DatabaseMerge(host, account, desktop, revisions);
    var name = $"vrcx-merge-{Guid.NewGuid():N}";
    using var incoming = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    using var outgoing = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
    using var send = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var receive = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await Task.WhenAll(incoming.WaitForConnectionAsync(receive.Token), outgoing.ConnectAsync(send.Token));
    var peer = server.Identity();
    await Task.WhenAll(server.Server(incoming, receive), client.Client(outgoing, peer, send));
    return client.Changes + server.Changes;
}

// Peers running older versions do not send a revision capability.
var oldClient = JsonSerializer.Deserialize(
    """{"Token":"test","Account":"usr_1","Edits":[],"Merge":true}""", SyncJson.Default.Request);
var oldServer = JsonSerializer.Deserialize(
    """{"Account":"usr_1","Peer":"test"}""", SyncJson.Default.Handshake);
Check(oldClient is { Revisions: false, Merge: true }, "old client uses legacy cursors");
Check(oldServer is { Revisions: false, Account: account }, "old server uses legacy cursors");

Execute(pc, """
    INSERT INTO usr1_notifications (id,message,expired) VALUES ('legacy','invite',0);
    INSERT INTO usr1_notifications_v2 (id,created_at,updated_at,expires_at,message,seen,data,responses,details) VALUES
        ('notice','2026-01-01','2026-01-01','2026-02-01','old',0,'{}','[]','{}'),
        ('dismissed','2026-01-01','2026-01-01','2026-02-01','dismiss me',0,'{}','[]','{}'),
        ('readOnly','2026-01-01','2026-01-01','2026-02-01','same',0,'{}','[]','{}');
    """);
foreach (var table in caches)
    Execute(pc, $"""
        INSERT INTO {table}(id,name,updated_at,version,added_at) VALUES
            ('byDate','old','2026-01-01',10,'2026-01-01'),
            ('byVersion','old','2026-01-01',9,'2026-01-01'),
            ('byAdded','same','2026-01-01',9,'2026-01-01');
        """);

// Put the rows on a previous 512-row page and well behind the old 32-row
// overlap. Prime old send and receive cursors, then enable revision support.
foreach (var table in counts.Keys)
    Execute(pc, $"""
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<540)
        INSERT INTO {table}(id) SELECT 'padding_' || i FROM n;
        """);
await Exchange(pc, false);
await Exchange(pc, false);
await Exchange(phone, false);
await Exchange(phone, false);
foreach (var (table, count) in counts)
    Check(devices.All(db => Count(db, table) == count), $"{table} initial transfer");

Execute(pc, "UPDATE usr1_notifications_v2 SET seen=1 WHERE id='padding_1'");
await Exchange(pc);
await Exchange(phone);
Verify("usr1_notifications_v2 WHERE id='padding_1' AND seen=1", "edits prior to upgrade survive legacy cursors");
await Exchange(pc);
await Exchange(phone);

// The phone read the old message while the PC received a newer version.
// Reading or dismissing a message locally leaves its updated_at untouched.
Execute(phone, """
    UPDATE usr1_notifications_v2 SET seen=1 WHERE id='notice';
    UPDATE usr1_notifications_v2 SET seen=1,expires_at='2026-01-04' WHERE id='dismissed';
    UPDATE usr1_notifications SET expired=1,sender_username='Z',world_name='Station' WHERE id='legacy';
    """);
Execute(pc, """
    UPDATE usr1_notifications SET sender_username='A',invite_message='Join us' WHERE id='legacy';
    UPDATE usr1_notifications_v2 SET updated_at='2026-01-03',expires_at='2026-03-01',
        message='revised',data='{"rev":2}',responses='["ok"]',details='{"new":true}' WHERE id='notice';
    UPDATE usr1_notifications_v2 SET seen=1 WHERE id='readOnly';
    """);
foreach (var table in caches)
{
    Execute(pc, $"""
        UPDATE {table} SET updated_at='2026-01-03',added_at='2026-01-04',
            name='revised',description='current',image_url='image2',version=10 WHERE id='byDate';
        """);
    // Same timestamp, numerically greater version. The host can also edit
    // records without inserting a row or changing its content revision.
    Execute(phone, $"UPDATE {table} SET version=10,name='v10' WHERE id='byVersion'");
    Execute(host, $"UPDATE {table} SET added_at='2026-01-05' WHERE id='byAdded'");
}
await Exchange(pc);
await Exchange(phone);
await Exchange(pc);

void CheckMerged(string phase)
{
    Verify("usr1_notifications WHERE id='legacy' AND expired=1 AND message='invite'",
        $"{phase}: legacy expiration survives");
    Verify("usr1_notifications WHERE id='legacy' AND world_name='Station' AND invite_message='Join us'",
        $"{phase}: partial copies preserve both world and invitation");
    Verify("""
        usr1_notifications_v2 WHERE id='notice' AND updated_at='2026-01-03'
        AND message='revised' AND data='{"rev":2}' AND responses='["ok"]' AND details='{"new":true}'
        """, $"{phase}: newer notification fields");
    Verify("usr1_notifications_v2 WHERE id='notice' AND expires_at='2026-03-01'",
        $"{phase}: newer notification revision can extend expiry");
    Verify("usr1_notifications_v2 WHERE id='dismissed' AND seen=1 AND expires_at='2026-01-04'",
        $"{phase}: a dismissal shortens expiry within the same revision");
    Verify("usr1_notifications_v2 WHERE id='notice' AND seen=1", $"{phase}: seen survives concurrent changes");
    Verify("usr1_notifications_v2 WHERE id='readOnly' AND seen=1 AND updated_at='2026-01-01'",
        $"{phase}: seen propagates without updated_at changing");
    foreach (var table in caches)
    {
        Verify($"""
            {table} WHERE id='byDate' AND name='revised' AND updated_at='2026-01-03'
            AND version=10 AND description='current' AND image_url='image2'
            """, $"{phase}: {table} new content");
        Verify($"{table} WHERE id='byVersion' AND version=10 AND name='v10' AND updated_at='2026-01-01'",
            $"{phase}: {table} numeric version breaks timestamp ties");
        Verify($"{table} WHERE id='byAdded' AND name='same' AND version=9 AND added_at='2026-01-05'",
            $"{phase}: {table} later added_at for unchanged content");
    }
}
CheckMerged("behind cursor");

// A stale client reinserts old data with high rowids. Refetching an older cache
// entry more recently must never let that stale payload replace a newer revision.
Execute(phone, """
    INSERT OR REPLACE INTO usr1_notifications (id,message,expired) VALUES ('legacy','invite',0);
    INSERT OR REPLACE INTO usr1_notifications_v2(id,created_at,updated_at,expires_at,message,seen,data,responses,details) VALUES
        ('notice','2026-01-01','2026-01-01','2026-02-01','stale',0,'{}','[]','{}'),
        ('dismissed','2026-01-01','2026-01-01','2026-02-01','dismiss me',0,'{}','[]','{}'),
        ('readOnly','2026-01-01','2026-01-01','2026-02-01','same',0,'{}','[]','{}');
    """);
foreach (var table in caches)
    Execute(phone, $"""
        INSERT OR REPLACE INTO {table}(id,name,updated_at,version,added_at) VALUES
            ('byDate','stale','2026-01-01',10,'2026-01-07'),
            ('byVersion','stale','2026-01-01',9,'2026-01-07'),
            ('byAdded','same','2026-01-01',9,'2026-01-02');
        """);
await Exchange(phone);
CheckMerged("stale replay");

// One peer can temporarily speak the legacy protocol again. The rowid
// exchange must not advance revision cursors beyond the next unseen edit.
Execute(pc, "UPDATE usr1_notifications_v2 SET seen=1 WHERE id='padding_2'");
await Exchange(pc, false);
await Exchange(phone, false);
await Exchange(pc);
await Exchange(phone);
Verify("usr1_notifications_v2 WHERE id='padding_2' AND seen=1", "revision exchange resumes after legacy sync");
foreach (var (table, count) in counts)
{
    Check(devices.All(db => Count(db, table) == count), $"{table} no duplicates");
    Check(devices.All(db => Count(db, $"vrcx_rev_{table}") == count), $"{table} one tracked revision per ID");
}
var changed = await Exchange(pc) + await Exchange(phone);
Check(changed == 0, "no writes to unchanged shared records on replay");
if (failures.Count != 0) throw new Exception($"{failures.Count} merge checks failed");
