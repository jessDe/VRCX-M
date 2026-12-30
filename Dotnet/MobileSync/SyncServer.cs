#nullable enable
using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VRCX.Sync;

internal sealed class SyncServer : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly TcpListener? listener;
    private readonly X509Certificate2 certificate;
    private readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly string account;
    private readonly SyncDatabase database;
    internal readonly ConcurrentDictionary<string, bool> Changed = new();
    internal string Code { get; }
    internal Task Completion { get; }
    private readonly bool headless;
    internal bool TracksFriendProfiles { get; init; }
    internal Func<bool>? IsFeedTracking { get; init; }
    internal Func<string, System.IO.Stream, CancellationToken, Task>? ServeGateway { get; init; }
    internal string? SyncOnlyToken { get; init; }
    internal volatile string Status = "Waiting for phone";
    private readonly object loginLock = new();
    private string? pending;
    private DateTime expires;
    internal string? PendingLogin
    {
        get { lock (loginLock) return DateTime.UtcNow < expires ? pending : null; }
    }

    private void OfferLogin(string code)
    {
        if (!Regex.IsMatch(code, @"\A[A-Z0-9]{6,12}\z")) throw new InvalidOperationException();
        lock (loginLock)
        {
            if (PendingLogin != null && pending != code) throw new InvalidOperationException();
            pending = code;
            expires = DateTime.UtcNow.AddMinutes(2);
        }
    }

    internal bool TakeLogin(string user, string code)
    {
        lock (loginLock)
        {
            if (user != account || string.IsNullOrEmpty(code) || PendingLogin != code || stop.IsCancellationRequested)
                return false;
            pending = null;
            return true;
        }
    }

    internal SyncServer(IPAddress? address, int port, string account, string connectionString,
        X509Certificate2? identity = null, string? secret = null, IPAddress? advertised = null)
    {
        DatabaseMerge.Prefix(account);
        this.account = account;
        database = new(connectionString, account);
        headless = identity != null;
        if (headless)
        {
            token = secret ?? throw new ArgumentNullException(nameof(secret));
            certificate = identity!;
        }
        else
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=VRCX", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
            certificate = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
        }
        if (address == null)
        {
            // In tunnel mode Kestrel owns the only listener.
            Code = "";
            Completion = Task.CompletedTask;
            return;
        }
        listener = new TcpListener(address, port);
        try { listener.Start(headless ? 24 : 4); }
        catch { certificate.Dispose(); throw; }
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        Code = $"vrcx{(headless ? 3 : 2)}|{advertised ?? address}|{endpoint.Port}|{certificate.GetCertHashString(HashAlgorithmName.SHA256)}|{token}|{account}";
        Completion = Task.Run(() => Run(listener));
    }

    private async Task Run(TcpListener listener)
    {
        var sessions = new System.Collections.Generic.List<Task>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (sessions.Count >= (headless ? 24 : 4)) await Task.WhenAny(sessions);
                sessions.RemoveAll(task => task.IsCompleted);
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                sessions.Add(Serve(client));
            }
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { Status = $"Listener stopped ({ex.GetType().Name})"; }
        finally
        {
            stop.Cancel();
            listener.Stop();
            await Task.WhenAll(sessions);
            certificate.Dispose();
        }
    }

    private async Task Serve(TcpClient client)
    {
        using var connection = client;
        await ServeStream(client.GetStream(), stop.Token);
    }

    internal async Task ServeStream(System.IO.Stream transport, CancellationToken aborted)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, aborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var ct = timeout.Token;
            using var tls = new SslStream(transport, leaveInnerStreamOpen: true);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate
            }, ct);
            var bytes = await Protocol.Read(tls, Protocol.MaxRequest, ct);
            var request = JsonSerializer.Deserialize(bytes, SyncJson.Default.Request);
            if (request?.Account != account || request.Token is not { Length: 64 } ||
                request.Edits is not { Count: <= Protocol.MaxEdits }) return;
            var supplied = Encoding.UTF8.GetBytes(request.Token);
            var full = CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), supplied);
            if (!full && (!headless || SyncOnlyToken == null ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(SyncOnlyToken), supplied))) return;
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            if (request.Channel != null)
            {
                if (!headless || ServeGateway == null || request.Channel is not ("api" or "events") ||
                    request.Merge || request.Desktop || request.UserCode != null || request.Edits.Count != 0) return;
                await Protocol.Write(tls, JsonSerializer.SerializeToUtf8Bytes(
                    new Handshake(account, full ? request.Channel : "sync-only"), SyncJson.Default.Handshake), 1024, ct);
                if (!full) return;
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                try { await ServeGateway(request.Channel, tls, ct); }
                catch (Exception ex) when (ex is System.IO.IOException or OperationCanceledException
                    or System.Net.WebSockets.WebSocketException or ObjectDisposedException) { }
                return;
            }
            if (request.UserCode != null)
            {
                if (headless || request.Merge || request.Edits.Count > 0) return;
                OfferLogin(request.UserCode);
                await Protocol.Write(tls, JsonSerializer.SerializeToUtf8Bytes(
                    new Handshake(account), SyncJson.Default.Handshake), 1024, ct);
                return;
            }
            if (request.Merge)
            {
                Status = "Merging phone and PC history";
                using var db = database.Open();
                var merge = new DatabaseMerge(db, account, headless && request.Desktop, request.Revisions,
                    serverProfiles: headless && TracksFriendProfiles);
                await Protocol.Write(tls, JsonSerializer.SerializeToUtf8Bytes(
                    new Handshake(account, merge.Identity(), request.Revisions), SyncJson.Default.Handshake), 1024, ct);
                await merge.Server(tls, timeout);
                if (!headless && merge.Changes > 0) Changed["@history"] = true;
                timeout.CancelAfter(TimeSpan.FromSeconds(25));
            }
            var data = database.Exchange(request.Edits, ct);
            if (headless && request.Merge && IsFeedTracking?.Invoke() == true)
                data = data with { FeedTracking = true };
            foreach (var edit in request.Edits)
                if (!headless && edit.Kind == "Friend") Changed[edit.Id] = true;
            await Protocol.Write(tls, JsonSerializer.SerializeToUtf8Bytes(data, SyncJson.Default.Snapshot),
                Protocol.MaxResponse, ct);
            Status = $"Last sync at {DateTime.Now:T}";
        }
        catch (Exception ex)
        {
            Status = $"Sync failed ({ex.GetType().Name})";
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        if (listener == null) certificate.Dispose();
        else listener.Stop();
    }
}
