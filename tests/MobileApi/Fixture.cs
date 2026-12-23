using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace VRCX.Mobile.VRChat;

// An offline HTTP handler for exercising the real device flow and mobile views.
internal sealed class Fixture : HttpMessageHandler
{
    internal int Checks;
    internal readonly CookieContainer Cookies = new();
    internal string ApprovedUser = Account;
    internal bool MissingCookie;
    internal bool InterruptProfile;
    internal bool Expired;
    internal int Calls;
    internal const string Account = """{"id":"usr_demo","displayName":"Sam","friends":["usr_alex"],"onlineFriends":["usr_alex"],"offlineFriends":[],"activeFriends":[],"tags":[],"badges":[],"bioLinks":[],"status":"active","statusDescription":"","state":"online","last_platform":"standalonewindows","bio":"World explorer","location":"wrld_demo:12345"}""";
    internal const string Person = """{"id":"usr_alex","displayName":"Alex","status":"join me","statusDescription":"Exploring worlds","location":"wrld_demo:12345","isFriend":true,"note":"Met in April","bio":"I make worlds","tags":["system_trust_known"]}""";
    private const string World = """{"id":"wrld_demo","name":"Cloud Forest","authorName":"Alex","authorId":"usr_alex","occupants":12,"capacity":32,"favorites":48,"visits":89,"instances":[["12345",12]]}""";
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++;
        var uri = request.RequestUri!;
        if (uri.Host != "api.vrchat.cloud" || uri.Scheme != "https" || !request.Headers.UserAgent.ToString().Contains("VRCX-Mobile"))
            throw new InvalidOperationException("Request origin or user agent");
        var path = uri.AbsolutePath["/api/1/".Length..];
        HttpResponseMessage Reply(string json, int status = 200) =>
            new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (path == "config") return Reply("""{"whiteListedAssetUrls":[]}""");
        if (path == "auth/device/code" && request.Method == HttpMethod.Post)
            return Reply("""{"deviceCode":"dc_example","userCode":"ABCD1234","interval":5,"expiresIn":300,"verificationUrlComplete":"https://invalid.example/"}""");
        if (path == "auth/device/status" && request.Method == HttpMethod.Post)
        {
            var payload = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (payload.Text("deviceCode") != "dc_example") throw new InvalidOperationException();
            if (++Checks == 1) return Reply("""{"status":"pending"}""");
            if (!MissingCookie) Cookies.SetCookies(uri, "auth=demo-session; Path=/; Secure; HttpOnly");
            return Reply("{\"user\":" + ApprovedUser + "}");
        }
        if (Expired || Cookies.GetCookieHeader(uri) != "auth=demo-session")
            return Reply("{}", 401);
        if (path == "auth/user" && InterruptProfile)
        {
            InterruptProfile = false;
            throw new HttpRequestException("Temporary profile failure");
        }
        return path switch
        {
            "auth/user" => Reply(Account),
            "auth" => Reply("""{"ok":false}"""),
            "inventory" => Reply("""{"data":[],"totalCount":0}"""),
            "users/usr_demo/instances/groups" => Reply("""{"instances":[]}"""),
            "auth/user/friends" => Reply(uri.Query.Contains("offline=true") ? "[]" : "[" + Person + "]"),
            "users/usr_alex" => Reply(Person),
            "users" => Reply("[" + Person + "]"),
            "worlds" or "worlds/favorites" => Reply("[" + World + "]"),
            "worlds/wrld_demo" => Reply(World),
            "instances/wrld_demo:12345" => Reply("""{"id":"wrld_demo:12345","worldId":"wrld_demo","instanceId":"12345","type":"public","region":"us","userCount":1,"capacity":32,"users":[],"world":{"id":"wrld_demo","name":"Cloud Forest","authorName":"Alex","capacity":32,"tags":[]}}"""),
            "auth/user/notifications" => Reply("""[{"id":"not_demo","senderUsername":"Em","senderUserId":"usr_em","type":"friendRequest","message":"Friend request"}]"""),
            "notifications" => Reply("""[{"id":"not_demo","title":"Group announcement","type":"group.announcement","message":"Party tomorrow"}]"""),
            "calendar" => Reply("""{"results":[{"id":"cal_demo","title":"Garden party","ownerId":"grp_demo","startsAt":"2026-03-03T10:00:00Z"}]}"""),
            "groups" or "users/usr_demo/groups" => Reply("""[{"groupId":"grp_demo","id":"gmem_example","name":"Explorers"}]"""),
            "groups/grp_demo" => Reply("""{"id":"grp_demo","name":"Explorers","membershipStatus":"member"}"""),
            "userNotes" => Reply("""[{"id":"note_demo","targetUserId":"usr_alex","targetUser":{"displayName":"Alex"},"note":"Met in April"}]"""),
            "logout" when request.Method == HttpMethod.Put => Reply("{}"),
            "throttle" => Reply("{}", 429),
            _ => Reply("[]")
        };
    }
}
