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
        async Task<SslStream> Connect(string channel)
        {
            var socket = await listener.AcceptTcpClientAsync(ct);
            var tls = new SslStream(socket.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, ct);
            var hello = JsonSerializer.Deserialize(await Protocol.Read(tls, Protocol.MaxRequest, ct), SyncJson.Default.Request);
            if (hello?.Channel != channel || hello.Account != peer.Account || hello.Token != peer.Token)
                throw new Exception("Invalid mobile handshake");
            await Protocol.Write(tls, JsonSerializer.SerializeToUtf8Bytes(new Handshake(peer.Account, channel),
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
            await Expect("GET", "users/usr_alex", new(200, Fixture.Person));
            await Expect("PUT", "users/usr_demo", new(200, Fixture.Account));
            await Expect("GET", "image/file_demo/1/128", new(200, "", "image/png", [1, 2, 3]));
            await Expect("GET", "auth/user", new(200, """{"id":"usr_other"}"""));
            await Expect("GET", "auth/user", new(403, "{}"));
            using var events = await Connect("events");
            await Reply(events, new(200, """{"type":"friend-online","content":{"userId":"usr_alex"}}"""));
        }

        var serve = Serve();
        using var api = new Api(peer);
        await api.RefreshMe(ct);
        if (api.UserId != peer.Account || api.Session != "") throw new Exception("Unexpected local auth");
        var profile = await RendererApi.Request(api, new() { ["url"] = "https://api.vrchat.cloud/api/1/users/usr_alex",
            ["method"] = "GET" }, ct);
        if (profile.Text("Item1") != "200") throw new Exception("Renderer failed to use Docker");
        await api.Send("users/usr_demo", "PUT", new() { ["status"] = "active" }, ct);
        var image = await api.ServerImage(new Uri("https://api.vrchat.cloud/api/1/image/file_demo/1/128"), ct);
        if (image.Mime != "image/png" || image.Data.Length != 3) throw new Exception("Docker image lost");
        try { await api.RefreshMe(ct); throw new Exception("Accepted mismatched profile"); }
        catch (ApiError ex) when (ex.Status == 401) { }
        try { await api.RefreshMe(ct); throw new Exception("Accepted a sync-only pairing"); }
        catch (ApiError ex) when (ex.Status == 403 && ex.Message.Contains("fresh Docker QR")) { }
        using var stream = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var received = false;
        try
        {
            await Pipeline.Listen(api, ev => { received = ev.UserId == "usr_alex"; stream.Cancel(); },
                _ => { }, stream.Token);
        }
        catch (OperationCanceledException) when (received) { }
        await serve;
        if (!received) throw new Exception("Missing Docker event");
        listener.Stop();
        try { await api.RefreshMe(ct); throw new Exception("Direct fallback after Docker disconnect"); }
        catch (ApiError ex) when (ex.Status == 503) { }
        Console.WriteLine("Passed Docker login, API reads and writes, image, live events, wrong account and offline failure");
    }
}
