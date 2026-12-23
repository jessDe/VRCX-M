using VRCX.Mobile.VRChat;
using VRCX.Sync;
using VRCX.Mobile;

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
