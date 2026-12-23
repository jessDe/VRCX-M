using VRCX.Mobile.VRChat;
using VRCX.Sync;
using VRCX.Mobile;
using System.Text.Json.Nodes;

static void Check(bool success, string name)
{
    if (!success) throw new Exception(name);
    Console.WriteLine("Passed " + name);
}

var fixture = new Fixture();
using var api = new Api(fixture);
var code = await api.StartLogin(default);
Check(code.Link.Host == "vrchat.com" && code.Link.Query.Contains("ABCD1234") && !code.Link.Query.Contains(code.Secret), "trusted verification URL");
Check(!await api.CheckLogin(code, default) && api.UserId == "", "approval pending");
Check(await api.CheckLogin(code, default) && api.UserId == "usr_demo", "device authorization");
var saved = api.Session;
using var restored = new Api(new Fixture());
await restored.Restore(saved, default);
Check(restored.UserId == api.UserId, "session restore without login");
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

using (var db = new ClientDatabase(":memory:"))
{
    await db.Execute("ExecuteNonQuery", "CREATE TABLE configs (id INTEGER PRIMARY KEY, key TEXT, value TEXT)", null, default);
    var parameters = JsonNode.Parse("""{"@key":"a'b","@value":"☃"}""")!.AsObject();
    var id = await db.Execute("ExecuteInsert", "INSERT INTO configs(key,value) VALUES (@key,@value)", parameters, default);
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
