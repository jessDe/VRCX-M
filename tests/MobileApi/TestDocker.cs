using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using VRCX.Mobile.VRChat;
using VRCX.Sync;

internal static class TestDocker
{
    // Both channels terminate on loopback. No VRChat session is present on the phone.
    internal static async Task Run()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var peer = new Pairing(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port,
            cert.GetCertHash(HashAlgorithmName.SHA256), new string('B', 64), "usr_demo", true, true);
        async Task<SslStream> Connect(string channel, string? scope = null)
        {
            var socket = await listener.AcceptTcpClientAsync(ct);
            var tls = new SslStream(socket.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, ct);
            var hello = JsonSerializer.Deserialize(await Protocol.Read(tls, Protocol.MaxRequest, ct), SyncJson.Default.Request);
            if (hello?.Channel != channel || hello.Account != peer.Account || hello.Token != peer.Token)
                throw new Exception("Invalid mobile handshake");
            await Protocol.Write(tls, JsonSerializer.SerializeToUtf8Bytes(new Handshake(peer.Account, scope ?? channel),
                SyncJson.Default.Handshake), 1024, ct);
            return tls;
        }
        Task Reply(SslStream tls, ApiReply reply) => Protocol.Write(tls,
            JsonSerializer.SerializeToUtf8Bytes(reply, SyncJson.Default.ApiReply), Protocol.MaxReply, ct);
        async Task Serve()
        {
            using var tls = await Connect("api");
            async Task Expect(string method, string path, ApiReply reply)
            {
                var call = JsonSerializer.Deserialize(await Protocol.Read(tls, Protocol.MaxCall, ct), SyncJson.Default.ApiCall);
                if (call?.Method != method || call.Path != "https://api.vrchat.cloud/api/1/" + path)
                    throw new Exception("Unexpected API call on mobile");
                await Reply(tls, reply);
            }
            await Expect("GET", "auth/user", new(200, Fixture.Account));
            await Expect("GET", "config", new(401, "{}"));
            await Expect("GET", "auth/user/friends", new(401, "{}"));
            await Expect("GET", "users/usr_alex", new(200, Fixture.Person));
            await Expect("PUT", "users/usr_demo", new(200, Fixture.Account));
            await Expect("GET", "image/file_demo/1/128?format=png", new(200, "", "image/png", [137, 80, 78, 71, 13, 10, 26, 10]));
            await Expect("GET", "auth/user", new(200, """{"id":"usr_other"}"""));
            await Expect("GET", "auth/user", new(401, "{}"));
            // Even the exact old error text relayed from upstream is not a pairing decision.
            await Expect("GET", "auth/user", new(403, """{"error":{"message":"Scan a fresh Docker QR to enable VRChat access.","status_code":403}}"""));
            await Expect("GET", "auth/user", new(503, "{}"));
            await Expect("GET", "auth/user", new(200, Fixture.Account));
            using var syncOnly = await Connect("api", "sync-only");
            using var events = await Connect("events");
            InstanceTime[] people = [new("usr_alex", "wrld_a:123", 1000)];
            await Reply(events, new(200, "", Timers: new("usr_other", 2000, people)));
            await Reply(events, new(200, "", Timers: new(peer.Account, 2000, people)));
            await Reply(events, new(200, """{"type":"friend-online","content":{"userId":"usr_alex"}}"""));
        }

        var serve = Serve();
        using var api = new Api(peer);
        await api.RefreshMe(ct);
        if (api.UserId != peer.Account || api.Session != "") throw new Exception("Unexpected local auth");
        var boot = await RendererApi.Request(api, new() { ["url"] = "https://api.vrchat.cloud/api/1/config",
            ["method"] = "GET", ["dockerStartup"] = true }, ct);
        if (boot.Text("Item1") != "401") throw new Exception("Lost startup retry status");
        try
        {
            await RendererApi.Request(api, new() { ["url"] = "https://api.vrchat.cloud/api/1/auth/user/friends",
                ["method"] = "GET" }, ct);
            throw new Exception("Did not request runtime reauthentication");
        }
        catch (ApiError ex) when (ex.Status == 401) { }
        var profile = await RendererApi.Request(api, new() { ["url"] = "https://api.vrchat.cloud/api/1/users/usr_alex",
            ["method"] = "GET" }, ct);
        if (profile.Text("Item1") != "200") throw new Exception("Renderer failed to use Docker");
        await api.Send("users/usr_demo", "PUT", new() { ["status"] = "active" }, ct);
        var image = await api.ServerImage(new Uri("https://api.vrchat.cloud/api/1/image/file_demo/1/128?format=png#preview"), ct);
        if (image.Mime != "image/png" || image.Data.Length != 8) throw new Exception("Docker image lost");
        var repeat = await api.ServerImage(new Uri("https://api.vrchat.cloud/api/1/image/file_demo/1/128?format=png"), ct);
        if (!repeat.Data.SequenceEqual(image.Data) || repeat.Mime != image.Mime)
            throw new Exception("Mobile cache lost image or type");
        using var usage = JsonDocument.Parse((await api.Images!.Settings()).ToJson());
        if (usage.RootElement.GetProperty("usedBytes").GetInt64() != 4096 ||
            usage.RootElement.GetProperty("limitMiB").GetInt32() != 128 ||
            usage.RootElement.GetProperty("maxMiB").GetInt32() != PairedImageCache.MaxLimitMiB)
            throw new Exception("Mobile settings reported incorrect usage or limits");
        try { await api.RefreshMe(ct); throw new Exception("Accepted mismatched profile"); }
        catch (ApiError ex) when (ex.Status == 401) { }
        var reconnect = new DockerReconnect();
        var failures = new List<(int Status, int Seconds)>();
        await reconnect.Run(api.RefreshMe, (failure, seconds) =>
        {
            if (failure == null) return;
            if (failure is not ApiError ex || failure.Message.Contains("QR")) throw failure;
            failures.Add((ex.Status, seconds));
            reconnect.RetryNow();
        }, ct);
        if (!failures.SequenceEqual([(401, 2), (403, 4), (503, 8)])) throw new Exception("Unexpected retry sequence");
        if (api.UserId != peer.Account || api.Session != "") throw new Exception("Failed to reuse Docker pairing");
        // A separate pairing object opens a new connection and performs its own handshake.
        using var old = new Api(peer with { });
        try { await reconnect.Run(old.RefreshMe, (_, _) => { }, ct); throw new Exception("Accepted a sync-only pairing"); }
        catch (PairingAccessException ex) when (ex.Message.Contains("fresh Docker QR")) { }
        using var stream = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var received = false;
        var clocks = new List<InstanceSnapshot>();
        try
        {
            await Pipeline.Listen(api, ev => { received = ev.UserId == "usr_alex"; stream.Cancel(); },
                _ => { }, stream.Token, timers: clocks.Add);
        }
        catch (OperationCanceledException) when (received) { }
        await serve;
        if (!received) throw new Exception("Missing Docker event");
        if (clocks.Count != 1 || clocks[0].Account != peer.Account || clocks[0].Now != 2000 ||
            clocks[0].People.Single() != new InstanceTime("usr_alex", "wrld_a:123", 1000))
            throw new Exception("Missing or cross-account instance clock");
        Console.WriteLine("Passed Docker instance times, account isolation and separate pipeline events");
        listener.Stop();
        try { await api.RefreshMe(ct); throw new Exception("Direct fallback after Docker disconnect"); }
        catch (ApiError ex) when (ex.Status == 503) { }
        Console.WriteLine("Passed Docker login, API, image, events, account mismatch, auth recovery, sync-only handshake and offline failure");
    }
}
