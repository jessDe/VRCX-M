using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using VRCX.Sync;

// Test desktop traffic at the actual pinned TLS boundary, with no VRChat credentials.
internal static class TestDockerSession
{
    internal static async Task Run()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var peer = new Pairing(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port,
            cert.GetCertHash(HashAlgorithmName.SHA256), new string('A', 64), "usr_desktop", true, true);
        using var session = new DockerSession(peer, "");
        const string profile = """{"id":"usr_desktop"}""";
        const string url = "https://api.vrchat.cloud/api/1/";
        const string message = """{"type":"friend-online","content":"{}"}""";
        async Task Serve()
        {
            foreach (var channel in new[] { "api", "events" })
            {
                using var socket = await listener.AcceptTcpClientAsync(ct);
                using var stream = new SslStream(socket.GetStream());
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, ct);
                var open = JsonSerializer.Deserialize(await Protocol.Read(stream, Protocol.MaxRequest, ct), SyncJson.Default.Request);
                if (open?.Channel != channel || open.Account != peer.Account || open.Token != peer.Token)
                    throw new Exception("Unpaired Docker request");
                await Protocol.Write(stream, JsonSerializer.SerializeToUtf8Bytes(
                    new Handshake(peer.Account, channel), SyncJson.Default.Handshake), 1024, ct);
                async Task Reply(ApiReply reply) => await Protocol.Write(stream,
                    JsonSerializer.SerializeToUtf8Bytes(reply, SyncJson.Default.ApiReply), Protocol.MaxReply, ct);
                if (channel == "events")
                {
                    await Reply(new ApiReply(200, message));
                    return;
                }
                for (var i = 0; i < 4; i++)
                {
                    var call = JsonSerializer.Deserialize(await Protocol.Read(stream, Protocol.MaxCall, ct), SyncJson.Default.ApiCall);
                    await Reply((i, call) switch
                    {
                        (0, { Path: url + "auth/user", Method: "GET", Body: null }) => new ApiReply(200, profile),
                        (1, { Path: url + "file/test", Method: "GET" }) => new ApiReply(200, "", "image/png", [1, 2, 3]),
                        (2, { Method: "PUT", Body: "AQID", ContentType: "image/png" }) => new ApiReply(200, ""),
                        (3, { Path: url + "auth/user" }) => new ApiReply(200, """{"id":"usr_other"}"""),
                        _ => throw new Exception("Unexpected API relay request")
                    });
                }
            }
        }

        var server = Serve();
        using var auth = new HttpRequestMessage(HttpMethod.Get, url + "auth/user");
        var result = await session.Request(auth).WaitAsync(ct);
        if (result.Body != profile || result.Bytes is { Length: > 0 }) throw new Exception("Lost Docker profile");
        if ((await session.Image(url + "file/test").WaitAsync(ct)).Bytes!.Length != 3) throw new Exception("No image");
        using var upload = new HttpRequestMessage(HttpMethod.Put, url + "vrcx-upload/" + Guid.NewGuid().ToString("N"))
        {
            Content = new ByteArrayContent([1, 2, 3])
        };
        upload.Content.Headers.ContentType = new("image/png");
        await session.Request(upload).WaitAsync(ct);
        try { await session.Request(auth).WaitAsync(ct); throw new Exception("Accepted mismatched profile"); }
        catch (InvalidDataException) { }
        auth.Headers.Authorization = new("Basic", "synthetic");
        try { await session.Request(auth).WaitAsync(ct); throw new Exception("Forwarded a local login"); }
        catch (InvalidOperationException) { }
        while (true)
        {
            using var batch = JsonDocument.Parse(session.ReadEvents());
            var events = batch.RootElement.GetProperty("messages");
            if (events.GetArrayLength() > 0 && events[0].GetString() == message) break;
            await Task.Delay(20, ct);
        }
        await server;
        Console.WriteLine("Passed pinned desktop login, account isolation, images, uploads and relayed pipeline");
    }
}
