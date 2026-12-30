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
        var folder = Directory.CreateTempSubdirectory("VRCX-paired-images-");
        try { await Run(folder.FullName); }
        finally { folder.Delete(true); }
    }

    private static async Task Run(string folder)
    {
        long second = 0;
        var meter = new DownloadMeter(() => second);
        meter.Add(1234);
        second = 59;
        meter.Add(2000);
        meter.Add(345);
        var snapshotBytes = meter.Snapshot();
        if (snapshotBytes.Length != 60 || snapshotBytes[0] != 1234 || snapshotBytes[^1] != 2345)
            throw new Exception("Incorrect rolling meter samples");
        second++;
        if (meter.Snapshot().Sum() != 2345) throw new Exception("Old traffic failed to expire");
        second += 90;
        if (meter.Snapshot().Sum() != 0) throw new Exception("Stale traffic after sleep");
        Console.WriteLine("Passed 60-second Docker download history and expiry");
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
        await TestPairedImages.Run(peer, () => new System.Data.SQLite.SQLiteConnection(
            $"Data Source={Path.Join(folder, "test.sqlite")}"));
        using var session = new DockerSession(peer, "", folder);
        byte[] png = [137, 80, 78, 71, 13, 10, 26, 10];
        const string profile = """{"id":"usr_desktop"}""";
        const string url = "https://api.vrchat.cloud/api/1/";
        const string asset = "https://assets.vrchat.com/badge.png?size=128";
        const string message = """{"type":"friend-online","content":"{}"}""";
        var pausePipeline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeLink = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long sentBytes = 0;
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
                var hello = JsonSerializer.SerializeToUtf8Bytes(new Handshake(peer.Account, channel), SyncJson.Default.Handshake);
                sentBytes += hello.Length + 4;
                await Protocol.Write(stream, hello, 1024, ct);
                async Task Reply(ApiReply reply)
                {
                    var payload = JsonSerializer.SerializeToUtf8Bytes(reply, SyncJson.Default.ApiReply);
                    sentBytes += payload.Length + 4;
                    await Protocol.Write(stream, payload, Protocol.MaxReply, ct);
                }
                if (channel == "events")
                {
                    var timers = new InstanceSnapshot(peer.Account, 100000, [new("usr_friend", "wrld_test:1", 10000)]);
                    await Reply(new ApiReply(200, "", Timers: timers));
                    await Reply(new ApiReply(200, message, Timers: timers with { Account = "usr_other" }));
                    await pausePipeline.Task.WaitAsync(ct);
                    await Reply(new ApiReply(503, ""));
                    await closeLink.Task.WaitAsync(ct);
                    return;
                }
                for (var i = 0; i < 7; i++)
                {
                    var call = JsonSerializer.Deserialize(await Protocol.Read(stream, Protocol.MaxCall, ct), SyncJson.Default.ApiCall);
                    await Reply((i, call) switch
                    {
                        (0, { Path: url + "auth/user", Method: "GET", Body: null }) => new ApiReply(200, profile),
                        (1, { Path: url + "file/test", Method: "GET" }) => new ApiReply(200, "", "image/png", png),
                        (2, { Method: "PUT", Body: "AQID", ContentType: "image/png" }) => new ApiReply(200, ""),
                        (3, { Path: url + "auth/user" }) => new ApiReply(200, """{"id":"usr_other"}"""),
                        (4, { Path: asset, Method: "GET", Body: null }) => new ApiReply(200, "", "image/png", png),
                        (5, { Path: asset + "&v=2" }) => new ApiReply(503, "Offline"),
                        (6, { Path: asset + "&v=2" }) => new ApiReply(200, "Not an image", "application/json"),
                        _ => throw new Exception("Unexpected API relay request")
                    });
                }
            }
        }

        var server = Serve();
        using var auth = new HttpRequestMessage(HttpMethod.Get, url + "auth/user");
        var result = await session.Request(auth).WaitAsync(ct);
        if (result.Body != profile || result.Bytes is { Length: > 0 }) throw new Exception("Lost Docker profile");
        if (!(await session.Image(url + "file/test").WaitAsync(ct)).Bytes!.SequenceEqual(png)) throw new Exception("No image");
        using var preview = new HttpRequestMessage(HttpMethod.Get, url + "file/test#preview");
        if (!(await session.Request(preview).WaitAsync(ct)).Bytes!.SequenceEqual(png))
            throw new Exception("Preview did not reuse the cached image");
        using var usage = JsonDocument.Parse((await session.Images.Settings()).ToJson());
        if (usage.RootElement.GetProperty("usedBytes").GetInt64() != 4096 ||
            usage.RootElement.GetProperty("limitMiB").GetInt32() != 512 ||
            usage.RootElement.GetProperty("maxMiB").GetInt32() != PairedImageCache.MaxLimitMiB)
            throw new Exception("Desktop settings reported incorrect usage or limits");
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
        foreach (var address in new[] { "https://files.vrchat.cloud/icon.png", asset,
            "https://d348imysud55la.cloudfront.net/icon.png", url + "image/file_test/1/128" })
            if (!DockerSession.IsVrchat(new Uri(address))) throw new Exception("Missed VRChat image host");
        foreach (var address in new[] { "https://example.com/image.jpg", "file:///local.png", "data:image/png;base64,AA==",
            "blob:https://example.com/123", "https://api.vrchat.cloud.example.com/path" })
            if (DockerSession.IsVrchat(new Uri(address))) throw new Exception("Captured unrelated image");
        var staging = Directory.CreateTempSubdirectory("VRCX-notification-");
        try
        {
            var old = Path.Join(staging.FullName, Guid.NewGuid().ToString("N") + ".png");
            File.WriteAllBytes(old, [9]);
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-1));
            await session.Image(asset).WaitAsync(ct);
            using var notifications = new DockerSession(peer, "", folder);
            var file = await notifications.NotificationImage(asset + "#crop", staging.FullName).WaitAsync(ct);
            if (File.Exists(old) || !File.ReadAllBytes(file).SequenceEqual(png))
                throw new Exception("Missing relayed notification image");
            // A new version must never fall back to the old bytes or a direct GET.
            foreach (var address in new[] { asset + "&v=2", asset + "&v=2", "https://example.com/image.png", "http://assets.vrchat.com/asset.png" })
            {
                try
                {
                    await notifications.NotificationImage(address, staging.FullName).WaitAsync(ct);
                    throw new Exception("Invalid notification accepted");
                }
                catch (InvalidDataException) { }
            }
            if (staging.GetFiles().Length != 1) throw new Exception("Stored a failed response");
            notifications.Dispose();
            while (File.Exists(file)) await Task.Delay(20, ct);
            Console.WriteLine("Passed Docker media routing, notification image staging, cleanup and outage handling");
        }
        finally { staging.Delete(true); }
        var started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var receivedTimers = false;
        while (true)
        {
            using var batch = JsonDocument.Parse(session.ReadEvents());
            if (batch.RootElement.TryGetProperty("timers", out var timers))
            {
                var snapshot = timers.Deserialize(SyncJson.Default.InstanceSnapshot);
                var receivedAt = batch.RootElement.GetProperty("receivedAt").GetInt64();
                if (!batch.RootElement.GetProperty("serverConnected").GetBoolean() ||
                    receivedTimers || snapshot?.Account != peer.Account || snapshot.Now != 100000 ||
                    snapshot.People is not [{ UserId: "usr_friend", Location: "wrld_test:1", Since: 10000 }] ||
                    receivedAt < started || receivedAt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                    throw new Exception("Invalid or repeated Docker instance timers");
                receivedTimers = true;
            }
            var events = batch.RootElement.GetProperty("messages");
            if (events.GetArrayLength() > 0 && events[0].GetString() == message) break;
            await Task.Delay(20, ct);
        }
        using var idle = JsonDocument.Parse(session.ReadEvents());
        var totals = idle.RootElement.GetProperty("downloadHistory").EnumerateArray().Select(n => n.GetInt64()).ToArray();
        if (totals.Length != 60 || totals.Sum() != sentBytes || (peer with { }).DownloadHistory().Sum() != 0)
            throw new Exception("Docker download meter lost bytes, counted uploads or leaked across pairings");
        Console.WriteLine("Passed exact incoming API, image and event bytes, excluding uploads");
        if (!receivedTimers || idle.RootElement.TryGetProperty("timers", out _))
            throw new Exception("Docker instance timers must arrive once per snapshot");
        if (!idle.RootElement.GetProperty("connected").GetBoolean() || !idle.RootElement.GetProperty("serverConnected").GetBoolean())
            throw new Exception("Both Docker and the VRChat pipeline should be connected");
        pausePipeline.SetResult();
        while (true)
        {
            using var paused = JsonDocument.Parse(session.ReadEvents());
            if (!paused.RootElement.GetProperty("serverConnected").GetBoolean())
                throw new Exception("Reported Docker offline while the authenticated event stream was still open");
            if (!paused.RootElement.GetProperty("connected").GetBoolean()) break;
            await Task.Delay(20, ct);
        }
        closeLink.SetResult();
        await server;
        if (!(await session.Image(asset).WaitAsync(ct)).Bytes!.SequenceEqual(png))
            throw new Exception("Cached image lost when Docker went offline");
        while (true)
        {
            using var closed = JsonDocument.Parse(session.ReadEvents());
            if (!closed.RootElement.GetProperty("serverConnected").GetBoolean()) break;
            await Task.Delay(20, ct);
        }
        Console.WriteLine("Passed independent Docker and upstream WebSocket connection states");
        Console.WriteLine("Passed pinned desktop login, account isolation, images, uploads, relayed pipeline and instance timers");
    }
}
