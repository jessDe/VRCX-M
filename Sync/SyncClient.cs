#nullable enable
using System;
using System.Data.Common;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VRCX.Sync;

internal record Pairing(IPAddress Host, int Port, byte[] Pin, string Token, string Account, bool SupportsMerge, bool IsServer = false)
{
    internal static Pairing Parse(string code)
    {
        var parts = code.Trim().Split('|');
        if (parts.Length != 6 || parts[0] is not ("vrcx1" or "vrcx2" or "vrcx3") ||
            !IPAddress.TryParse(parts[1], out var host) || !Protocol.IsLan(host) ||
            !int.TryParse(parts[2], out var port) || port is < 1024 or > 65535 ||
            parts[3].Length != 64 || parts[4].Length != 64 || parts[5].Length is 0 or > 80 ||
            !System.Text.RegularExpressions.Regex.IsMatch(parts[5], @"\A[A-Za-z0-9_-]+\z") ||
            !System.Text.RegularExpressions.Regex.IsMatch(parts[4], @"\A[A-Fa-f0-9]+\z"))
            throw new FormatException("Copy the full pairing code from PC settings.");
        return new(host, port, Convert.FromHexString(parts[3]), parts[4], parts[5], parts[0] != "vrcx1", parts[0] == "vrcx3");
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
        using var client = new TcpClient();
        await client.ConnectAsync(Host, Port, ct);
        using var tls = new SslStream(client.GetStream(), false, (_, cert, _, _) =>
            cert != null && CryptographicOperations.FixedTimeEquals(Pin, cert.GetCertHash(HashAlgorithmName.SHA256)));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = Host.ToString() }, ct);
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
        return library.Merge(data);
    }
}
