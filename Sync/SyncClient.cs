#nullable enable
using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VRCX.Sync;

// Only the pinned server's handshake can establish that a pairing is sync-only.
// An upstream HTTP 403 can be temporary even with a valid account pairing.
internal sealed class PairingAccessException() : UnauthorizedAccessException(
    "This pairing only syncs data. Scan a fresh Docker QR to enable VRChat access.");

internal record Pairing(IPAddress? Host, int Port, byte[] Pin, string Token, string Account, bool SupportsMerge,
    bool IsServer = false, string? Domain = null)
{
    internal string Address => Domain ?? Host!.ToString();
    protected virtual SocketsHttpHandler CreateHandler() => new() { AllowAutoRedirect = false, UseCookies = false };

    internal static Pairing Parse(string code)
    {
        var parts = code.Trim().Split('|');
        if (parts.Length != 6 ||
            parts[3].Length != 64 || parts[4].Length != 64 || parts[5].Length is 0 or > 80 ||
            !System.Text.RegularExpressions.Regex.IsMatch(parts[5], @"\A[A-Za-z0-9_-]+\z") ||
            !System.Text.RegularExpressions.Regex.IsMatch(parts[4], @"\A[A-Fa-f0-9]+\z"))
            throw new FormatException("Copy the full pairing code from your PC or Docker server.");
        var pin = Convert.FromHexString(parts[3]);
        if (parts[0] == "vrcx4" && Protocol.IsDomain(parts[1]) && parts[2] == "443")
            return new(null, 443, pin, parts[4], parts[5], true, true, parts[1]);
        if (parts[0] is ("vrcx1" or "vrcx2" or "vrcx3") &&
            IPAddress.TryParse(parts[1], out var host) && Protocol.IsLan(host) &&
            int.TryParse(parts[2], out var port) && port is >= 1024 and <= 65535)
            return new(host, port, pin, parts[4], parts[5], parts[0] != "vrcx1", parts[0] == "vrcx3");
        throw new FormatException("Invalid VRCX pairing address.");
    }

    internal async Task RequestLogin(string userCode, CancellationToken ct)
    {
        if (!SupportsMerge || IsServer) throw new InvalidDataException("Use VRChat device approval for this server.");
        await Exchange(Library.Empty, ct, null, userCode);
    }

    internal Task<Library> SyncAsync(Library library, CancellationToken cancellation = default, DbConnection? db = null,
        bool desktop = false) => Exchange(library, cancellation, SupportsMerge ? db : null, null, desktop);

    private async Task<Library> Exchange(Library library, CancellationToken cancellation, DbConnection? db, string? userCode,
        bool desktop = false)
    {
        if (library.Data.Account.Length > 0 && library.Data.Account != Account)
            throw new InvalidDataException("Forget the previous account before switching.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        var ct = timeout.Token;
        using var link = await Connect(null, ct);
        var tls = link.Stream;
        var request = new Request(Token, Account, library.Pending, userCode, db != null, desktop, Revisions: db != null);
        await Protocol.Write(tls, JsonSerializer.SerializeToUtf8Bytes(request, SyncJson.Default.Request),
            Protocol.MaxRequest, ct);
        if (userCode != null || db != null)
        {
            var hello = JsonSerializer.Deserialize(await Protocol.Read(tls, 1024, ct), SyncJson.Default.Handshake);
            if (hello?.Account != Account) throw new InvalidDataException("Unexpected sync account.");
            if (userCode != null) return library;
            if (!Guid.TryParseExact(hello.Peer, "N", out _)) throw new InvalidDataException("Invalid PC identity.");
            await new DatabaseMerge(db!, Account, desktop, hello.Revisions).Client(tls, hello.Peer!, timeout);
        }
        var bytes = await Protocol.Read(tls, Protocol.MaxResponse, ct);
        var data = JsonSerializer.Deserialize(bytes, SyncJson.Default.Snapshot);
        if (data == null || data.Account != Account) throw new InvalidDataException("Unexpected sync account.");
        // A direct PC pairing or a library-only refresh cannot take over Feed recording.
        return library.Merge(data with { FeedTracking = IsServer && db != null && data.FeedTracking });
    }

    // Sync, API requests and events all use the same pinned, authenticated inner TLS transport.
    private sealed class Link : IDisposable
    {
        internal TcpClient? Client;
        internal ClientWebSocket? Socket;
        internal HttpMessageInvoker? Http;
        internal Stream Stream = null!;
        internal long LastUsed;
        public void Dispose()
        {
            Stream?.Dispose();
            Socket?.Dispose();
            Http?.Dispose();
            Client?.Dispose();
        }
    }

    private async Task<Link> Connect(string? channel, CancellationToken ct)
    {
        if (channel != null && !IsServer) throw new InvalidOperationException("Pair a Docker server first.");
        var link = new Link();
        try
        {
            Stream transport;
            if (Domain != null)
            {
                link.Socket = new ClientWebSocket();
                link.Http = new HttpMessageInvoker(CreateHandler());
                var uri = new UriBuilder("wss", Domain, 443, Protocol.SocketPath).Uri;
                await link.Socket.ConnectAsync(uri, link.Http, ct).ConfigureAwait(false);
                transport = WebSocketStream.Create(link.Socket, WebSocketMessageType.Binary, ownsWebSocket: false);
            }
            else
            {
                link.Client = new TcpClient { NoDelay = true };
                await link.Client.ConnectAsync(Host!, Port, ct).ConfigureAwait(false);
                transport = link.Client.GetStream();
            }
            var tls = new SslStream(transport, false, (_, cert, _, _) =>
                cert != null && CryptographicOperations.FixedTimeEquals(Pin, cert.GetCertHash(HashAlgorithmName.SHA256)));
            link.Stream = tls;
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = Address }, ct).ConfigureAwait(false);
            if (IsServer) link.Stream = new DownloadStream(tls, ConnectionPool.Downloads);
            if (channel != null)
            {
                var request = new Request(Token, Account, [], Channel: channel);
                await Protocol.Write(link.Stream, JsonSerializer.SerializeToUtf8Bytes(request, SyncJson.Default.Request),
                    Protocol.MaxRequest, ct).ConfigureAwait(false);
                var hello = JsonSerializer.Deserialize(await Protocol.Read(link.Stream, 1024, ct).ConfigureAwait(false),
                    SyncJson.Default.Handshake);
                if (hello?.Account == Account && hello.Peer == "sync-only")
                    throw new PairingAccessException();
                if (hello?.Account != Account || hello.Peer != channel)
                    throw new InvalidDataException("Update the paired VRCX Docker server.");
            }
            return link;
        }
        catch { link.Dispose(); throw; }
    }

    // Reuse connections for bursts of thumbnails and friend lookups. The pool belongs
    // to this exact pairing object and cannot cross an account or pairing change.
    private sealed class Pool
    {
        internal readonly DownloadMeter Downloads = new(static () => Environment.TickCount64 / 1000);
        internal readonly SemaphoreSlim Limit = new(4);
        internal readonly ConcurrentStack<Link> Idle = new();
    }
    private static readonly ConditionalWeakTable<Pairing, Pool> Pools = new();
    private Pool ConnectionPool => Pools.GetValue(this, static _ => new Pool());
    internal long[] DownloadHistory() => ConnectionPool.Downloads.Snapshot();

    internal async Task<ApiReply> CallAsync(string path, string method = "GET", string? body = null,
        CancellationToken ct = default, string? contentType = null, bool throwOnSyncOnly = false)
    {
        if (!IsServer) throw new InvalidOperationException("Pair a Docker server first.");
        var pool = ConnectionPool;
        await pool.Limit.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var call = new ApiCall(path, method.ToUpperInvariant(), body, contentType);
            var data = JsonSerializer.SerializeToUtf8Bytes(call, SyncJson.Default.ApiCall);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var token = timeout.Token;
            Link? link = null;
            while (pool.Idle.TryPop(out var cached))
            {
                if (Environment.TickCount64 - cached.LastUsed < 25000) { link = cached; break; }
                cached.Dispose();
            }
            while (true)
            {
                var reused = link != null;
                link ??= await Connect("api", token).ConfigureAwait(false);
                try
                {
                    await Protocol.Write(link.Stream, data, Protocol.MaxCall, token).ConfigureAwait(false);
                    var bytes = await Protocol.Read(link.Stream, Protocol.MaxReply, token).ConfigureAwait(false);
                    var reply = JsonSerializer.Deserialize(bytes, SyncJson.Default.ApiReply);
                    if (reply == null || reply.Status is < 100 or > 599 || reply.Body == null)
                        throw new InvalidDataException("Invalid Docker response.");
                    link.LastUsed = Environment.TickCount64;
                    pool.Idle.Push(link);
                    return reply.Bytes is { Length: 0 } ? reply with { Bytes = null } : reply;
                }
                catch (Exception ex) when (reused && call.Method == "GET" && !token.IsCancellationRequested &&
                    ex is IOException or WebSocketException or ObjectDisposedException)
                {
                    // Idle connection lost. Never retry a write with an unknown outcome.
                    link.Dispose();
                    link = null;
                }
                catch { link.Dispose(); throw; }
            }
        }
        catch (PairingAccessException) when (!throwOnSyncOnly)
        {
            return new ApiReply(403, """{"error":{"message":"Scan a fresh Docker QR to enable VRChat access.","status_code":403}}""");
        }
        finally { pool.Limit.Release(); }
    }

    internal async Task ListenAsync(Action<bool> connected, Action<string> receive, CancellationToken ct,
        Action<InstanceSnapshot>? timers = null, Action<bool>? serverConnected = null)
    {
        if (!IsServer) throw new InvalidOperationException("Pair a Docker server first.");
        bool? online = null;
        void SetOnline(bool value)
        {
            if (online == value) return;
            online = value;
            connected(value);
        }
        var delay = 2;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                using var link = await Connect("events", timeout.Token).ConfigureAwait(false);
                // The authenticated Docker link can stay up while VRChat reconnects.
                serverConnected?.Invoke(true);
                while (!ct.IsCancellationRequested)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(45));
                    var bytes = await Protocol.Read(link.Stream, Protocol.MaxEvent, timeout.Token).ConfigureAwait(false);
                    var frame = JsonSerializer.Deserialize(bytes, SyncJson.Default.ApiReply)
                        ?? throw new InvalidDataException("Invalid Docker event.");
                    SetOnline(frame.Status == 200);
                    if (frame.Status == 200 && frame.Timers is { People: not null } snapshot && snapshot.Account == Account)
                        timers?.Invoke(snapshot);
                    if (frame.Status == 200 && frame.Body.Length > 0) receive(frame.Body);
                    delay = 2;
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            finally
            {
                SetOnline(false);
                serverConnected?.Invoke(false);
            }
            await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
            delay = Math.Min(30, delay * 2);
        }
    }
}
