using VRCX.Mobile.VRChat;
using VRCX.Sync;
using VRCX.Mobile;
using System.Text.Json;
using System.Text.Json.Nodes;

static void Check(bool success, string name)
{
    if (!success) throw new Exception(name);
    Console.WriteLine("Passed " + name);
}

var fixture = new Fixture();
using var api = new Api(fixture, fixture.Cookies);
var code = await api.StartLogin(default);
Check(code.Link.Host == "vrchat.com" && code.Link.Query.Contains("ABCD1234") && !code.Link.Query.Contains(code.Secret), "trusted verification URL");
Check(!await api.CheckLogin(code, default) && api.UserId == "", "approval pending");
Check(await api.CheckLogin(code, default) && api.UserId == "usr_demo", "device authorization");
var saved = api.Session;
var restoredFixture = new Fixture();
using var restored = new Api(restoredFixture, restoredFixture.Cookies);
await restored.Restore(saved, default);
Check(restored.UserId == api.UserId, "session restore without login");
var incomplete = new Fixture { ApprovedUser = "{}", Checks = 1, InterruptProfile = true };
using (var retry = new Api(incomplete, incomplete.Cookies))
{
    var pendingLogin = await retry.StartLogin(default);
    try { await retry.CheckLogin(pendingLogin, default); throw new Exception(); }
    catch (HttpRequestException) { }
    Check(await retry.CheckLogin(pendingLogin, default) && retry.UserId == api.UserId && incomplete.Checks == 2,
        "partial approval and profile retry without spending the code twice");
}
foreach (var failure in new[] { new Fixture { Checks = 1, MissingCookie = true },
    new Fixture { Checks = 1, ApprovedUser = """{"id":"usr_other"}""" } })
{
    using var denied = new Api(failure, failure.Cookies);
    try { await denied.CheckLogin(await denied.StartLogin(default), default); throw new Exception(); }
    catch (ApiError e) { Check(e.Status == 401 && denied.UserId == "", "missing cookie or different profile fails closed"); }
}
await TestLogin.Run();
await TestReconnect.Run();
const string root = "https://api.vrchat.cloud/api/1/";
Task<JsonObject> Request(string url) => RendererApi.Request(api, new() { ["url"] = url, ["method"] = "GET" }, default);
var result = await Request(root + "auth/user/friends?n=50");
Check(result["Item1"]!.GetValue<int>() == 200 && result.Text("Item2").Contains("Alex") &&
    !result.ToJsonString().Contains(saved), "Vue request uses native session without returning credentials");
Check((await Request(root + "instances/wrld_demo:12345")).Text("Item2").Contains("Cloud Forest"),
    "desktop world and instance paths");
Check((await Request(root + "auth/permissions")).Text("Item1") == "200", "account permissions");
var before = fixture.Calls;
foreach (var url in new[] { "https://invalid.example", root + "auth", root + "auth/device/status", root + "users/../auth",
    root + "users/%2e%2e/auth", root + "//invalid.example", root + "logout" })
    Check((await Request(url))["Item1"]!.GetValue<int>() == 403 && fixture.Calls == before, "reject renderer URL " + url);

const string world = "wrld_4432ea9b-729c-46e3-8eaf-846aa0a37fdd";
const string location = world + ":12345~region(us)";
const string player = "usr_032383a7-748c-4fb2-94e4-bcb928e5de6b";
var target = GameTarget.Parse(location, "invite-code");
Check(GameTarget.Parse(world).WebLink == "https://vrchat.com/home/launch?worldId=" + world &&
    target.WebLink.Contains("&instanceId=12345~region%28us%29&shortName=invite-code") &&
    Uri.UnescapeDataString(target.AppLink).Contains("&id=" + location), "VRChat launch links preserve instance and short name");
foreach (var invalid in new[] { "https://other.example", world + ":", location + "?url=x", location + "/../config" })
{
    try { GameTarget.Parse(invalid); throw new Exception(); }
    catch (InvalidDataException) { Check(true, "reject malformed game target"); }
}
OutputLog ParseLog(string input, bool watching = true)
{
    using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(input));
    return OutputLog.Read(stream, watching, default);
}
var startLog = $"""
    2025.10.12 19:45:00 Log        -  [Behaviour] Entering Room: VRChat Home
    2025.10.12 19:45:01 Debug      -  [Behaviour] Joining {location}
    2025.10.12 19:45:02 Log        -  [Behaviour] OnPlayerJoined Alex ({player})
    2025.10.12 19:45:08 Log        -  [UdonBehaviour] OnPlayerJoined Ignore
    2025.10.12 19:46:02 Log        -  [Behaviour] OnPlayerLeft Ale
    """;
var snapshot = ParseLog(startLog);
var completed = ParseLog(startLog + $"x ({player})\n2025.10.12 19:47:01 Log - [Behaviour] OnLeftRoom", false);
Check(snapshot.Players.Single().Id == player && snapshot.Visits.Single().Duration == 0,
    "ignore partial writes and unrelated events");
Check(completed.Players.Count == 2 && completed.Players.Last().Duration == 60000 &&
    completed.Visits.Single().Duration == 120000, "session and player durations in milliseconds");

using (var db = new ClientDatabase(":memory:"))
{
    var legacy = JsonSerializer.Deserialize("""{"Account":"usr_1","Entries":[],"Recent":[]}""", SyncJson.Default.Snapshot);
    Check(legacy is { FeedTracking: false }, "older servers keep local Feed recording enabled");
    await db.Execute("ExecuteNonQuery", "CREATE TABLE gamelog_location (id INTEGER PRIMARY KEY, created_at TEXT, location TEXT, world_id TEXT, world_name TEXT, time INTEGER, group_name TEXT, UNIQUE(created_at, location))", null, default);
    await db.Execute("ExecuteNonQuery", "CREATE TABLE gamelog_join_leave (id INTEGER PRIMARY KEY, created_at TEXT, type TEXT, display_name TEXT, location TEXT, user_id TEXT, time INTEGER, UNIQUE(created_at, type, display_name))", null, default);
    Check(await db.Import(snapshot, default) == 2 && await db.Import(completed, default) == 2 &&
        await db.Import(completed, default) == 0 && await db.Import(snapshot, default) == 0,
        "rescanning logs updates open visits only once");
    var session = await db.Execute("Execute", "SELECT world_name,time,(SELECT count(*) FROM gamelog_join_leave) FROM gamelog_location", null, default);
    Check(session.ToJsonString() == """[["VRChat Home",120000,2]]""", "Game Log stores one completed session and both player events");
    await db.Execute("ExecuteNonQuery", "CREATE TABLE configs (id INTEGER PRIMARY KEY, key TEXT, value TEXT)", null, default);
    var parameters = JsonNode.Parse("""{"@key":"a'b","@value":"☃"}""")!.AsObject();
    var id = await db.Execute("ExecuteInsert", "INSERT INTO configs(key,value) VALUES (@key,@value)", parameters, default);
    var ignored = await db.Execute("ExecuteInsert", "INSERT OR IGNORE INTO configs(id,key) VALUES (1,'ignored')", null, default);
    Check(ignored.GetValue<long>() == 0, "ignored Feed inserts cannot reuse an earlier row ID");
    var data = await db.Execute("Execute", "SELECT id, key, value, NULL FROM configs", null, default);
    Check(id.GetValue<long>() == 1 && data[0]![1]!.ToString() == "a'b" && data[0]![2]!.ToString() == "☃"
        && data[0]![3] == null, "desktop SQLite positional results and named parameters");
    try { await db.Execute("Execute", "ATTACH DATABASE ':memory:' AS other", null, default); throw new Exception(); }
    catch (InvalidDataException) { Check(true, "reject external SQLite databases"); }
}
var friends = Section.For(0, api.UserId)[0];
var person = friends.Parse(await api.Send(friends.Query("", 0))).Single();
Check(person.Title == "Alex" && person.Detail.Contains("Exploring"), "online friends and status");
var search = Section.For(1, api.UserId)[1];
Check(search.Query("a&b +?", 50) == "users?n=50&offset=50&search=a%26b%20%2B%3F", "safe pagination and search");
var events = Section.For(1, api.UserId)[3];
Check(events.Parse(await api.Send("calendar")).Single().Title == "Garden party", "calendar envelope");
var groups = Section.For(2, api.UserId)[3];
Check(groups.Parse(await api.Send(groups.Path)).Single().Id == "grp_demo", "membership ID resolution");
var live = FeedEvent.Parse("""{"type":"friend-location","content":"{\"user\":{\"displayName\":\"Alex\",\"id\":\"usr_alex\"},\"world\":{\"name\":\"Cloud Forest\"}}"}"""u8);
Check(live?.UserId == "usr_alex" && live.Message.Contains("Cloud Forest"), "live location event");
var count = fixture.Calls;
try { await api.Send("https://invalid.example/collect"); throw new Exception(); }
catch (InvalidOperationException) { Check(fixture.Calls == count, "session never sent to another host"); }
try { Api.Id("../wrong"); throw new Exception(); }
catch (InvalidDataException) { Check(true, "reject malformed IDs"); }
fixture.Expired = true;
try { await api.RefreshMe(); throw new Exception(); }
catch (ApiError ex) { Check(ex.Status == 401, "session expiry"); }
fixture.Expired = false;
await api.Send("logout", "PUT");
try { await api.Send("throttle"); } catch (ApiError) { }
count = fixture.Calls;
try { await api.RefreshMe(); throw new Exception(); }
catch (ApiError ex) { Check(ex.Status == 429 && count == fixture.Calls, "rate limit cooldown"); }
var pending = new Library(new("usr_demo", [], []), [new("Friend", "usr_alex", "old", "new")], default);
var conflict = pending.Merge(new("usr_demo", [new("Friend", "usr_alex", "Alex", "", "", "PC")], []));
Check(conflict.Pending.Count == 1, "PC memo conflict retained");
try { pending.Merge(new("usr_other", [], [])); throw new Exception(); }
catch (InvalidDataException) { Check(true, "PC library account isolation"); }

var pairingCode = $"vrcx2|192.168.10.11|47853|{new string('B',64)}|{new string('A',64)}|usr_demo";
var docker = Pairing.Parse(pairingCode.Replace("vrcx2", "vrcx3"));
var tunnelCode = pairingCode.Replace("vrcx2|192.168.10.11|47853", "vrcx4|sync.example.com|443");
var tunnel = Pairing.Parse(tunnelCode);
Check(PairingInput.Read(tunnelCode, out _) == tunnelCode &&
    PairingInput.Read(tunnelCode.Insert(78, "\r\n"), out _) == tunnelCode, "accept scanned and terminal-wrapped server pairings");
Check(PairingInput.Read("https://vrchat.com/home/device?code=ABCD", out var loginHint) == null &&
    loginHint.Contains("login") && PairingInput.Read(tunnelCode + "|extra", out _) == null,
    "distinguish VRChat approvals from VRCX pairing codes");
Check(tunnel.IsServer && tunnel.SupportsMerge && tunnel.Address == "sync.example.com" &&
    tunnel.Host == null && tunnel.Port == 443, "Docker WSS pairing");
foreach (var bad in new[] { "https://sync.example.com", "127.0.0.1", "localhost", "a@b.com", "sync.example.com/path",
    "sync.example.com:443", "bad..com", "-bad.com", "bad-.com", new string('a',64) + ".com", "sync.example.com?key" })
{
    try { Pairing.Parse(tunnelCode.Replace("sync.example.com",bad)); throw new Exception("Invalid domain accepted"); }
    catch (FormatException) { }
}
Check(docker.IsServer && docker.SupportsMerge && !Pairing.Parse(pairingCode).IsServer, "select Docker login with a server pairing");
try
{
    await TestPairedImages.Run(docker, () => new Microsoft.Data.Sqlite.SqliteConnection(
        $"Data Source={Path.Join(FileSystem.CacheDirectory, "test.sqlite")};Pooling=False"));
    await TestDocker.Run();
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    Directory.Delete(FileSystem.CacheDirectory, true);
}
Check(Pairing.Parse(pairingCode).SupportsMerge && !Pairing.Parse(pairingCode.Replace("vrcx2","vrcx1")).SupportsMerge,
    "QR pairing distinguishes library-only and two-way protocols");
foreach (var bad in new[] { "https://vrchat.com", pairingCode.Replace("usr_demo","../outside"),
    tunnelCode.Replace("|443|","|8080|"), tunnelCode.Replace("vrcx4","vrcx3").Replace("|443|","|47853|"),
    pairingCode.Replace("192.168.10.11","8.8.8.8"), pairingCode.Replace("AAA","!!!") })
{
    try { Pairing.Parse(bad); throw new Exception(); }
    catch (FormatException) { Check(true, "reject invalid pairing QR"); }
}
using (var local = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"))
{
    local.Open();
    using var cmd = local.CreateCommand();
    cmd.CommandText = """
        CREATE TABLE memos (user_id TEXT PRIMARY KEY, edited_at TEXT, memo TEXT);
        CREATE TABLE world_memos (world_id TEXT PRIMARY KEY, edited_at TEXT, memo TEXT);
        CREATE TABLE avatar_memos (avatar_id TEXT PRIMARY KEY, edited_at TEXT, memo TEXT);
        INSERT INTO memos VALUES ('usr_alex','1','phone');
        INSERT INTO world_memos VALUES ('wrld_2','1','local');
        """;
    cmd.ExecuteNonQuery();
    var imports = PhoneStore.LocalMemos(local, Library.Empty);
    Check(imports.Count == 2 && imports.All(e => e.Original == "") && PhoneStore.LocalMemos(local, pending).Count == 1,
        "pre-pairing memos never overwrite PC text or an existing draft");
    PhoneStore.MarkImported(local, imports);
    Check(PhoneStore.LocalMemos(local, Library.Empty).Count == 0, "do not replay previously imported memos");
    cmd.CommandText = "UPDATE memos SET edited_at='2', memo='new note'";
    cmd.ExecuteNonQuery();
    Check(PhoneStore.LocalMemos(local, Library.Empty).Single().Text == "new note", "detect a later unpaired edit");
}

try
{
    Directory.CreateDirectory(FileSystem.AppDataDirectory);
    var original = new PhoneState("synthetic private code", new(new("usr_demo", [], []), [], default));
    var entry = new Entry("World", "wrld_demo", "Cloud Forest", "", "", "");
    await original.SaveEdit(new("World", "wrld_demo", "", "Visit again"), entry);
    var file = Directory.GetFiles(FileSystem.AppDataDirectory).Single();
    Check(!File.ReadAllText(file).Contains("Visit again"), "encrypted mobile cache");
    var loaded = await PhoneStore.Load();
    Check(loaded.Library.Pending.Single().Text == "Visit again" && loaded.Library.Data.Entries.Single() == entry,
        "memo queued from a live record absent on PC");
    try { await PhoneStore.Remember(pairingCode, "usr_other", default); throw new Exception(); }
    catch (InvalidDataException) { Check(true, "decline mismatched QR approval"); }
    await PhoneStore.Remember(pairingCode, "usr_demo", default);
    loaded = await PhoneStore.Load();
    Check(loaded.MergeEnabled && loaded.Library.Pending.Count == 1 && loaded.Code == pairingCode &&
        !File.ReadAllText(file).Contains(pairingCode), "QR sign-in preserves queued edits and protects pairing");
    var untouched = await PhoneStore.Synchronize("usr_other", null, default);
    Check(untouched.Library.Pending.Count == 1, "skip auto-sync on mismatched account before reading connection info");
    await loaded.SaveEdit(new("World", "wrld_demo", "", ""));
    Check((await PhoneStore.Load()).Library.Pending.Count == 0, "discard pending change");
    var queued = await PhoneStore.QueueMemo("usr_demo", "World", "wrld_demo", "", "From Vue", default);
    Check(queued == 1 && (await PhoneStore.Load()).Library.Pending.Single().Text == "From Vue",
        "shared editor writes to encrypted pending queue");
    try { await PhoneStore.QueueMemo("usr_demo", "World", "wrld_demo", "", "Stale", default); throw new Exception(); }
    catch (InvalidDataException) { Check(true, "reject stale memo editor"); }
    try { await PhoneStore.QueueMemo("usr_other", "World", "wrld_demo", "From Vue", "", default); throw new Exception(); }
    catch (InvalidDataException) { Check(true, "reject memo edit across accounts"); }
    Check(await PhoneStore.QueueMemo("usr_demo", "World", "wrld_demo", "From Vue", "", default) == 0,
        "clearing an unsynced memo removes it from the queue");
    await PhoneStore.Remember(tunnelCode, "usr_demo", default);
    Check((await PhoneStore.Load()).Server?.Account == "usr_demo", "restore Docker before local login");
    await PhoneStore.QueueMemo("usr_demo", "World", "wrld_demo", "", "Carry forward", default);
    var upgradedCode = tunnelCode.Replace(new string('A',64), new string('C',64));
    await PhoneStore.Remember(upgradedCode, "usr_demo", default);
    var replacement = await PhoneStore.Load();
    Check(replacement.Code == upgradedCode && replacement.Library.Data.Entries.Single() == entry &&
        replacement.Library.Pending.Single().Text == "Carry forward", "replace a sync-only QR without losing cached data or edits");
    await PhoneStore.PauseServer("usr_demo");
    var paused = await PhoneStore.Load();
    Check(!paused.MergeEnabled && paused.Server != null, "Docker sign-out keeps only the paired library");
    await PhoneStore.Forget();
    Check(!File.Exists(file) && (await PhoneStore.Load()).Code == "", "forget only PC library");
}
finally
{
    await PhoneStore.Forget();
    Directory.Delete(FileSystem.AppDataDirectory);
}

// Test-only substitutes for the two platform storage APIs, using an isolated folder.
internal static class FileSystem
{
    internal static string CacheDirectory { get; } = Directory.CreateTempSubdirectory("vrcx-images-").FullName;
    internal static string AppDataDirectory { get; } = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
}

internal sealed class SecureStorage
{
    internal static SecureStorage Default { get; } = new();
    private readonly Dictionary<string, string> keys = new();
    internal Task<string?> GetAsync(string name) => Task.FromResult(keys.GetValueOrDefault(name));
    internal Task SetAsync(string name, string value) { keys[name] = value; return Task.CompletedTask; }
    internal void Remove(string name) => keys.Remove(name);
}
