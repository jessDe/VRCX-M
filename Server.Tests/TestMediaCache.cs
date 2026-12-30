using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using VRCX.Server;
using VRCX.Server.VRChat;
using VRCX.Sync;

internal static class TestMediaCache
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Fixture(bool cdn) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (cdn)
            {
                if (uri.Host != "files.vrchat.cloud" || request.Headers.Contains("Cookie") ||
                    request.Headers.Authorization != null) throw new Exception("Invalid file host request");
                Calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("GIF89a-test"u8.ToArray())
                });
            }
            if (uri.AbsolutePath == "/api/1/auth/user")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("""{"id":"usr_cache"}""") });
            Calls++;
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://files.vrchat.cloud/picture?temporary=" + Calls);
            return Task.FromResult(response);
        }
    }

    private static async Task CheckRedirect(State state)
    {
        var upstream = new Fixture(false);
        var cdn = new Fixture(true);
        using var api = new Api(upstream, new CookieContainer());
        using var downloads = new HttpClient(cdn);
        await api.Restore("fake-session", default);
        var request = new ApiCall("file/file_redirect/1/file", "GET", null, null);
        for (var i = 0; i < 2; i++)
        {
            var cache = new MediaCache(state, 8192);
            var result = await ApiRelay.Execute(api, request, default, cache, downloads);
            if (result.Status != 200 || result.ContentType != "image/gif" || result.Bytes == null ||
                !result.Bytes.AsSpan().SequenceEqual("GIF89a-test"u8))
                throw new Exception("Redirected image lost");
        }
        if (upstream.Calls != 1 || cdn.Calls != 1) throw new Exception("Fetched a fresh redirect for a cached image");
        Console.WriteLine("Passed Docker file redirect and reuse after cache reopen");
    }

    internal static async Task Run()
    {
        var dir = Directory.CreateTempSubdirectory("VRCX-media-");
        try
        {
            var state = new State(dir.FullName, "usr_cache", IPAddress.Loopback);
            var clock = new Clock();
            var avatar = new Uri(Api.Root, "file/file_A/1/file?variant=full");
            var other = new Uri(Api.Root, "file/file_A/1/file?variant=small");
            var icon = new Uri("https://assets.vrchat.com/test.png");
            var bytes = "GIF89a-test"u8.ToArray();
            using var image = new HttpResponseMessage(HttpStatusCode.OK);
            var file = state.FilePath("media-cache.sqlite");
            new MediaCache(state, 0, clock).Store(avatar, bytes, image);
            if (File.Exists(file)) throw new Exception("Cache created while disabled");

            var cache = new MediaCache(state, 8192, clock);
            cache.Store(avatar, bytes, image);
            if (cache.Read(other) != null || cache.Read(avatar)?.SequenceEqual(bytes) != true)
                throw new Exception("Lost query variant");
            SqliteConnection.ClearAllPools();
            if (File.Exists(state.FilePath("vrcx.sqlite")) ||
                File.ReadAllBytes(file).AsSpan().IndexOf(Encoding.UTF8.GetBytes("variant=full")) >= 0)
                throw new Exception("Cache leaked a URL or modified the sync database");

            cache = new MediaCache(state, 8192, clock);
            cache.Initialize();
            clock.Now = clock.Now.AddMinutes(2);
            cache.Store(other, bytes, image);
            clock.Now = clock.Now.AddMinutes(2);
            if (cache.Read(avatar) == null) throw new Exception("Missing media after restart");
            cache.Store(icon, bytes, image);
            if (cache.Read(other) != null || cache.Read(icon) == null || cache.Read(avatar) == null)
                throw new Exception("Did not evict the least recently used media");
            clock.Now = clock.Now.AddHours(1);
            if (cache.Read(icon) != null || cache.Read(avatar) == null) throw new Exception("Incorrect mutable URL lifetime");
            var separate = new State(dir.FullName, "usr_other", IPAddress.Loopback);
            if (new MediaCache(separate, 8192, clock).Read(avatar) != null)
                throw new Exception("Cache hit for a different account");

            image.Headers.CacheControl = new() { MaxAge = TimeSpan.FromSeconds(20) };
            image.Headers.Age = TimeSpan.FromSeconds(10);
            cache.Store(other, bytes, image);
            if (cache.Read(other) == null) throw new Exception("Fresh response ignored");
            clock.Now = clock.Now.AddSeconds(10);
            if (cache.Read(other) != null) throw new Exception("Exceeded upstream max-age");
            image.Headers.CacheControl.NoCache = true;
            cache.Store(other, bytes, image);
            if (cache.Read(other) != null) throw new Exception("Reused response requiring revalidation");
            image.Headers.CacheControl = null;
            cache.Store(other, new byte[8193], image);
            if (cache.Read(other) != null || cache.Read(avatar) == null) throw new Exception("Oversized item displaced media");
            clock.Now = clock.Now.AddDays(7);
            if (cache.Read(avatar) != null) throw new Exception("Expired file reused");
            cache.Store(avatar, bytes, image);
            if (cache.Read(avatar) == null) throw new Exception("Could not replace expired media");

            var unavailable = new State(Path.Combine(dir.FullName, "missing"), state.Account, IPAddress.Loopback);
            var broken = new MediaCache(unavailable, 8192, clock);
            broken.Store(avatar, bytes, image);
            if (broken.Read(avatar) != null || !broken.Status.Contains("unavailable"))
                throw new Exception("Unavailable cache did not fall back to live requests");
            Console.WriteLine("Passed media restart, account isolation, expiry, size limit, eviction and storage failure");
            await CheckRedirect(state);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(true);
        }
    }
}
