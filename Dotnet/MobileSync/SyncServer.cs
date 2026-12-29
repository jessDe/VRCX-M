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
    private readonly TcpListener listener;
    private readonly X509Certificate2 certificate;
    private readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly string account;
    private readonly SyncDatabase database;
    internal readonly ConcurrentDictionary<string, bool> Changed = new();
    internal string Code { get; }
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

    internal SyncServer(IPAddress address, int port, string account, string connectionString)
    {
        DatabaseMerge.Prefix(account);
        this.account = account;
        database = new(connectionString, account);
        listener = new TcpListener(address, port);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=VRCX", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
        // Schannel needs a persisted key handle for server authentication.
        certificate = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
        try { listener.Start(4); }
        catch { certificate.Dispose(); throw; }
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        Code = $"vrcx2|{address}|{endpoint.Port}|{certificate.GetCertHashString(HashAlgorithmName.SHA256)}|{token}|{account}";
        _ = Task.Run(Run);
    }

    private async Task Run()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    var ct = timeout.Token;
                    using var tls = new SslStream(client.GetStream());
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate
                    }, ct);
                    var bytes = await Protocol.Read(tls, Protocol.MaxRequest, ct);
                    var request = JsonSerializer.Deserialize(bytes, SyncJson.Default.Request);
                    if (request?.Account != account || request.Token is not { Length: 64 } ||
                        !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token),
                            Encoding.UTF8.GetBytes(request.Token)) ||
                        request.Edits is not { Count: <= Protocol.MaxEdits }) continue;
                    timeout.CancelAfter(TimeSpan.FromSeconds(25));
                    if (request.UserCode != null)
                    {
                        if (request.Merge || request.Edits.Count > 0) continue;
                        OfferLogin(request.UserCode);
                        await Protocol.Write(tls, JsonSerializer.SerializeToUtf8Bytes(
                            new Handshake(account), SyncJson.Default.Handshake), 1024, ct);
                        continue;
                    }
                    if (request.Merge)
                    {
                        Status = "Merging phone and PC history";
                        using var db = database.Open();
                        var merge = new DatabaseMerge(db, account, revisions: request.Revisions);
                        await Protocol.Write(tls, JsonSerializer.SerializeToUtf8Bytes(
                            new Handshake(account, merge.Identity(), request.Revisions), SyncJson.Default.Handshake), 1024, ct);
                        await merge.Server(tls, timeout);
                        if (merge.Changes > 0) Changed["@history"] = true;
                        timeout.CancelAfter(TimeSpan.FromSeconds(25));
                    }
                    var data = database.Exchange(request.Edits, ct);
                    foreach (var edit in request.Edits)
                        if (edit.Kind == "Friend") Changed[edit.Id] = true;
                    await Protocol.Write(tls, JsonSerializer.SerializeToUtf8Bytes(data, SyncJson.Default.Snapshot),
                        Protocol.MaxResponse, ct);
                    Status = $"Last sync at {DateTime.Now:T}";
                }
                catch (Exception ex)
                {
                    Status = $"Sync failed ({ex.GetType().Name})";
                }
            }
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { Status = $"Listener stopped ({ex.GetType().Name})"; }
        finally
        {
            listener.Stop();
            certificate.Dispose();
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
    }
}
