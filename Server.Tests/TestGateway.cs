using System.Net;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using VRCX.Server;
using VRCX.Server.VRChat;
using VRCX.Sync;

// Use the real pinned transport on loopback. The server's only upstream
// connection is an in-memory handler with a synthetic VRChat profile.
internal static class TestGateway
{
    private const string Invite = """{"instanceId":"wrld_test:12345"}""";
    private const string Session = "fake-token";
    private const string Profile = """{"bio":"Updated on phone"}""";
    private const string Multipart = "multipart/form-data; boundary=example";
    private const string ImagePath = "file/file_Test/1/file";
    private static readonly byte[] Image = [137, 80, 78, 71, 13, 10, 26, 10, 0, 255];
    private static readonly byte[] Upload =
    [
        .. "--example\r\nContent-Disposition: form-data; name=\"image\"; filename=\"test.png\"\r\n\r\n"u8,
        .. Image, .. "\r\n--example--\r\n"u8
    ];

    private sealed class Fixture(string account) : HttpMessageHandler
    {
        internal int Calls;
        internal int Invites;
        internal int Lookups;
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            if (uri.GetLeftPart(UriPartial.Authority) != "https://api.vrchat.cloud" || request.Headers.Authorization != null)
                throw new Exception("Unexpected API origin or client credentials");
            static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            };
            switch (request.Method.Method, uri.PathAndQuery)
            {
                case ("GET", "/api/1/auth/user"):
                    return Json(new { id = account, displayName = "Test account", nested = new[] { new { authToken = "private" } } });
                case ("GET", "/api/1/config"):
                    return Json(new { testConfig = true });
                case ("GET", "/api/1/users/usr_echo"):
                    return Json(new { field = "private-device-cookie" });
                case ("POST", "/api/1/invite/usr_rejected"):
                    Interlocked.Increment(ref Invites);
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                case ("GET", "/api/1/auth/user/friends?n=50"):
                    return Json(new[] {
                        new { id = "usr_visible", displayName = "Visible", location = "wrld_a:123~hidden(usr_friend)" },
                        new { id = "usr_hidden", displayName = "Hidden", location = "private" }
                    });
                case ("GET", "/api/1/users/usr_visible"):
                    return Json(new { id = "usr_visible", displayName = "Renamed", tags = new[] { "system_trust_basic" } });
                case ("GET", "/api/1/profile/usr_visible"):
                    return Json(new { id = "usr_visible", trustTags = new[] { "system_trust_known" } });
                case ("GET", "/api/1/users/usr_simultaneous"):
                    Interlocked.Increment(ref Lookups);
                    Started.TrySetResult();
                    await Release.Task.WaitAsync(ct);
                    return Json(new { id = "usr_simultaneous", displayName = "Not a friend", tags = new[] { "system_trust_known" } });
                case ("PUT", "/api/1/file/file_Test/1/file/start"):
                    return Json(new { url = "https://example.s3.amazonaws.com/test.png?temporary=private" });
                case ("POST", "/api/1/invite/usr_other"):
                    if (await request.Content!.ReadAsStringAsync(ct) != Invite) throw new Exception("Changed invite");
                    Interlocked.Increment(ref Invites);
                    return Json(new { id = "not_test" });
                case ("PUT", var path) when path == "/api/1/users/" + account:
                    if (await request.Content!.ReadAsStringAsync(ct) != Profile) throw new Exception("Changed profile");
                    return Json(new { id = account, bio = "Updated on phone" });
                case ("POST", "/api/1/file/image"):
                    if (request.Content!.Headers.ContentType?.ToString() != Multipart ||
                        !(await request.Content.ReadAsByteArrayAsync(ct)).SequenceEqual(Upload))
                        throw new Exception("Changed multipart content");
                    return Json(new { id = "file_Test" });
                case ("GET", "/api/1/" + ImagePath):
                case ("GET", "/api/1/file/file_Test/2/file"):
                case ("GET", "/api/1/image/file_Test/1/128"):
                case ("GET", "/api/1/image/file_Test/1/256"):
                case ("GET", "/api/1/file/file_Private/1/file"):
                    var image = new ByteArrayContent(Image);
                    image.Headers.ContentType = new("application/octet-stream");
                    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = image };
                    if (uri.AbsolutePath == "/api/1/file/file_Private/1/file")
                        response.Headers.CacheControl = new() { NoStore = true };
                    return response;
                default: throw new Exception("Unexpected API request");
            }
        }
    }

    private static async Task CheckImages(Fixture upstream, Pairing pc, Pairing phone, Pairing syncOnly, CancellationToken ct)
    {
        async Task Fetch(Pairing client, string path)
        {
            var image = await client.CallAsync(path, ct: ct);
            if (image.Status != 200 || image.ContentType != "image/png" || image.Bytes == null || !image.Bytes.SequenceEqual(Image))
                throw new Exception($"Image relay failed for {path} with status {image.Status} and type {image.ContentType}");
        }

        foreach (var path in new[] { ImagePath, "file/file_Test/2/file", "image/file_Test/1/128", "image/file_Test/1/256" })
        {
            // Sequential requests rule out in-flight deduplication as the reason for reuse.
            var before = upstream.Calls;
            await Fetch(pc, path);
            if (upstream.Calls != before + 1) throw new Exception("Mixed file versions or thumbnail dimensions");
            await Fetch(phone, "https://api.vrchat.cloud/api/1/" + path);
            if (upstream.Calls != before + 1) throw new Exception("Phone did not reuse the Docker image cache");
        }
        var calls = upstream.Calls;
        var denied = await syncOnly.CallAsync(ImagePath, ct: ct);
        if (denied.Status != 403 || denied.Bytes != null || upstream.Calls != calls)
            throw new Exception("Sync-only pairing could read a cached image");
        await Fetch(pc, "file/file_Private/1/file");
        await Fetch(phone, "file/file_Private/1/file");
        if (upstream.Calls != calls + 2) throw new Exception("Stored an image marked no-store");
        Console.WriteLine("Passed shared Docker images, independent versions and sizes, no-store and sync-only access checks");
    }

    private static async Task CheckEvents(State state, ApiGateway gateway, Pairing pc, Pairing phone, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clients = new[] { pc, phone }.Select(peer =>
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var times = System.Threading.Channels.Channel.CreateUnbounded<InstanceSnapshot>();
            var listener = peer.ListenAsync(online => { if (online) ready.TrySetResult(); },
                raw => received.TrySetResult(raw), stop.Token, snapshot => times.Writer.TryWrite(snapshot));
            return (ready, received, listener, times);
        }).ToArray();
        try
        {
            await Task.WhenAll(clients.Select(c => c.ready.Task)).WaitAsync(ct);
            var page = await pc.CallAsync("auth/user/friends?n=50", ct: ct);
            if (page.Status != 200 || !gateway.HasListeners) throw new Exception("No authenticated timer listeners");
            var people = InstanceTimers.Read(state, DateTime.UtcNow);
            if (people.Single().UserId != "usr_visible") throw new Exception("Incorrect location visibility");
            gateway.SetInstanceTimes([..people, new("usr_secret", "wrld_a:123~nonce(fake-token)", people[0].Since),
                new("usr_secret", "wrld_a:123~nonce(private-device-cookie)", people[0].Since)]);
            gateway.SetInstanceTimes(people.ToArray());
            foreach (var client in clients)
            {
                var snapshot = await client.times.Reader.ReadAsync(ct);
                if (snapshot.Account != state.Account || snapshot.People.Single() != people[0] || snapshot.Now < people[0].Since)
                    throw new Exception("Inconsistent Docker times");
            }
            // A new connection must receive the original arrival even with no new upstream traffic.
            var attached = new TaskCompletionSource<InstanceSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var late = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var listener = (phone with { }).ListenAsync(_ => { }, _ => { }, late.Token, data => attached.TrySetResult(data));
                if ((await attached.Task.WaitAsync(ct)).People.Single() != people[0]) throw new Exception("Lost timer on attach");
                late.Cancel();
                await listener;
            }
            gateway.SetInstanceTimes([]);
            foreach (var client in clients)
                if ((await client.times.Reader.ReadAsync(ct)).People.Length != 0)
                    throw new Exception("Duplicate snapshot or stale instance");
            Console.WriteLine("Passed Docker instance times on PC, phone, late subscriber and departure");
            gateway.Publish("""{"type":"friend-online","content":"fake-token"}""");
            gateway.Publish("""{"type":"friend-online","content":"private-device-cookie"}""");
            const string raw = """{"type":"friend-online","content":"{\"userId\":\"usr_test\",\"authToken\":\"private\"}"}""";
            gateway.Publish(raw);
            var events = await Task.WhenAll(clients.Select(c => c.received.Task)).WaitAsync(ct);
            foreach (var message in events)
            {
                using var envelope = JsonDocument.Parse(message);
                var body = envelope.RootElement.GetProperty("content");
                using var content = JsonDocument.Parse(body.GetString()!);
                if (envelope.RootElement.GetProperty("type").GetString() != "friend-online" ||
                    content.RootElement.GetProperty("userId").GetString() != "usr_test" ||
                    message.Contains(Session) || message.Contains("private"))
                    throw new Exception("Changed or lost a pipeline event");
            }
        }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(clients.Select(c => c.listener)).WaitAsync(ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    internal static async Task Run(State state)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var upstream = new Fixture(state.Account);
        using var api = new Api(upstream, new CookieContainer());
        api.UseTrustedCookie(new SavedCookie("private-device-cookie"));
        await api.Restore(Session, ct);
        var gateway = new ApiGateway(state);
        using var server = new SyncServer(IPAddress.Loopback, 0, state.Account, state.Connection,
            state.Certificate(), state.Read("account-token"), state.Host)
            { ServeGateway = gateway.Serve, SyncOnlyToken = state.Read("token") };
        Pairing Client() => Pairing.Parse(server.Code) with { Host = IPAddress.Loopback };
        var pc = Client();
        var phone = Client();
        using (gateway.Attach(api))
        {
            gateway.Connected(true);
            var old = pc with { Token = state.Read("token")! };
            if ((await old.CallAsync("auth/user", ct: ct)).Status != 403 ||
                (await old.SyncAsync(Library.Empty, ct)).Data.Account != state.Account)
                throw new Exception("Legacy database-only pairing has the wrong permissions");
            var config = await pc.CallAsync("https://api.vrchat.cloud/api/1/config", ct: ct);
            var me = await phone.CallAsync("auth/user", ct: ct);
            if (config.Status != 200 || !config.Body.Contains("testConfig") || me.Status != 200 ||
                !me.Body.Contains(state.Account) || me.Body.Contains(Session) || me.Body.Contains("private"))
                throw new Exception("Could not load a Docker profile and config");
            var invite = await pc.CallAsync("invite/usr_other", "POST", Invite, ct, "application/json");
            if (invite.Status != 200 || !invite.Body.Contains("not_test") || upstream.Invites != 1)
                throw new Exception("Invite not submitted exactly once");
            var failure = await pc.CallAsync("invite/usr_rejected", "POST", Invite, ct, "application/json");
            if (failure.Status != 503 || upstream.Invites != 2 || !api.TakeSessionCheck() || api.TakeSessionCheck())
                throw new Exception("Failed request was replayed or did not schedule one check");
            var echo = await phone.CallAsync("users/usr_echo", ct: ct);
            if (echo.Status != 502 || echo.Body.Contains("private-device-cookie"))
                throw new Exception("Remembered-device cookie exposed to a client");
            var profile = await phone.CallAsync("users/" + state.Account, "PUT", Profile, ct);
            if (profile.Status != 200 || !profile.Body.Contains("Updated on phone")) throw new Exception("Profile update failed");
            var upload = await pc.CallAsync("file/image", "POST", Convert.ToBase64String(Upload), ct, Multipart);
            if (upload.Status != 200 || !upload.Body.Contains("file_Test")) throw new Exception("Upload failed");
            await CheckImages(upstream, pc, phone, old, ct);
            var start = await pc.CallAsync("file/file_Test/1/file/start", "PUT", "{}", ct);
            using var grant = JsonDocument.Parse(start.Body);
            var uploadPath = grant.RootElement.GetProperty("url").GetString()!;
            if (!uploadPath.StartsWith("https://api.vrchat.cloud/api/1/vrcx-upload/") || start.Body.Contains("private") ||
                (await pc.CallAsync(uploadPath, "PUT", "AA==", ct, "text/plain")).Status != 403 ||
                (await pc.CallAsync(uploadPath, "PUT", "AA==", ct, "image/png")).Status != 403)
                throw new Exception("Temporary upload link escaped or was reused");
            var first = pc.CallAsync("users/usr_simultaneous", ct: ct);
            await upstream.Started.Task.WaitAsync(ct);
            var second = phone.CallAsync("users/usr_simultaneous", ct: ct);
            await Task.Delay(150, ct);
            upstream.Release.TrySetResult();
            if ((await first).Status != 200 || (await second).Status != 200 || upstream.Lookups != 1)
                throw new Exception("Duplicate upstream profile request");
            if ((await phone.CallAsync("users/usr_simultaneous", ct: ct)).Status != 200 || upstream.Lookups != 2)
                throw new Exception("Stale profile cached");
            await CheckEvents(state, gateway, pc, phone, ct);
            if ((await pc.CallAsync("users/usr_visible", ct: ct)).Status != 200 ||
                (await phone.CallAsync("profile/usr_visible", ct: ct)).Status != 200)
                throw new Exception("Relayed friend lookup failed");

            var calls = upstream.Calls;
            foreach (var path in new[]
            {
                "auth", "auth/device/code", "logout", "config?authToken=test", "https://example.invalid/api/1/config",
                "https://test@api.vrchat.cloud/api/1/config", "http://api.vrchat.cloud/api/1/config", "users/../auth"
            })
            {
                var denied = await phone.CallAsync(path, ct: ct);
                if (denied.Status is < 400 or >= 500 || denied.Body.Contains(Session) || upstream.Calls != calls)
                    throw new Exception("Gateway failed to restrict " + path);
            }
            if ((await phone.CallAsync("users/usr_other", "PUT", Profile, ct)).Status != 403 ||
                (await phone.CallAsync("users/" + state.Account, "PUT", """{"email":"demo@example.invalid"}""", ct)).Status != 403 ||
                upstream.Calls != calls)
                throw new Exception("Unapproved account edit reached the upstream");
            var wrongToken = (pc.Token[0] == '0' ? "1" : "0") + pc.Token[1..];
            var wrongPin = pc.Pin.ToArray();
            wrongPin[0] ^= 1;
            foreach (var unpaired in new[] { pc with { Token = wrongToken }, pc with { Pin = wrongPin }, pc with { Account = "usr_wrong" } })
            {
                try
                {
                    await unpaired.CallAsync("config", ct: ct);
                    throw new Exception("Allowed an unpaired API call");
                }
                catch (Exception ex) when (ex is IOException or AuthenticationException or InvalidDataException) { }
            }
            if (upstream.Calls != calls) throw new Exception("Unpaired request reached VRChat");
        }
        var detached = await phone.CallAsync(ImagePath, ct: ct);
        if (detached.Status != 503 || detached.Bytes != null || (await phone.CallAsync("config", ct: ct)).Status != 503)
            throw new Exception("Detached session still usable");
        Console.WriteLine("Passed Docker API relay, profile, image upload/download, dual event streams, pairing, privacy and offline handling");
    }
}
