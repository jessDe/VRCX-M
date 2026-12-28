#nullable enable
using System;
using System.Data.Common;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VRCX.Sync;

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
        using var client = Domain == null ? new TcpClient() : null;
        using var socket = Domain != null ? new ClientWebSocket() : null;
        using var http = Domain != null ? new HttpMessageInvoker(CreateHandler()) : null;
        Stream transport;
        if (Domain != null)
        {
            var uri = new UriBuilder("wss", Domain, 443, Protocol.SocketPath).Uri;
            await socket!.ConnectAsync(uri, http!, ct);
            transport = WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: false);
        }
        else
        {
            await client!.ConnectAsync(Host!, Port, ct);
            transport = client.GetStream();
        }
        // The proxy terminates WSS. Authenticate the paired server inside it before sending any secrets.
        using var tls = new SslStream(transport, false, (_, cert, _, _) =>
            cert != null && CryptographicOperations.FixedTimeEquals(Pin, cert.GetCertHash(HashAlgorithmName.SHA256)));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = Address }, ct);
        var request = new Request(Token, Account, library.Pending, userCode, db != null, desktop);
        await Protocol.Write(tls, JsonSerializer.SerializeToUtf8Bytes(request, SyncJson.Default.Request),
            Protocol.MaxRequest, ct);
        if (userCode != null || db != null)
        {
            var hello = JsonSerializer.Deserialize(await Protocol.Read(tls, 1024, ct), SyncJson.Default.Handshake);
            if (hello?.Account != Account) throw new InvalidDataException("Unexpected sync account.");
            if (userCode != null) return library;
            if (!Guid.TryParseExact(hello.Peer, "N", out _)) throw new InvalidDataException("Invalid PC identity.");
            await new DatabaseMerge(db!, Account, desktop).Client(tls, hello.Peer!, timeout);
        }
        var bytes = await Protocol.Read(tls, Protocol.MaxResponse, ct);
        var data = JsonSerializer.Deserialize(bytes, SyncJson.Default.Snapshot);
        if (data == null || data.Account != Account) throw new InvalidDataException("Unexpected sync account.");
        // A direct PC pairing or a library-only refresh cannot take over Feed recording.
        return library.Merge(data with { FeedTracking = IsServer && db != null && data.FeedTracking });
    }
}
