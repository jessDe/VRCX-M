using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using VRCX.Sync;

// Stand in for the Cloudflare edge without changing machine DNS or installing a trusted root.
internal sealed class TestTunnel : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 certificate;
    private readonly CancellationTokenSource stop = new();

    internal TestTunnel(int originPort)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=sync.example.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        certificate = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
        listener.Start();
        _ = Accept(originPort, stop.Token);
    }

    private async Task Accept(int port, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
                _ = Forward(await listener.AcceptTcpClientAsync(ct), port, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
    }

    private async Task Forward(TcpClient remote, int port, CancellationToken ct)
    {
        using var client = remote;
        using var origin = new TcpClient();
        using var tls = new SslStream(client.GetStream());
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct);
            await origin.ConnectAsync(IPAddress.Loopback, port, ct);
            var plain = origin.GetStream();
            await await Task.WhenAny(plain.CopyToAsync(tls, ct), tls.CopyToAsync(plain, ct));
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
    }

    internal Pairing Route(Pairing peer) => peer.Domain == "sync.example.com"
        ? new TestPeer(peer, (IPEndPoint)listener.LocalEndpoint, certificate)
        : throw new InvalidDataException("Expected disposable sync.example.com origin.");

    internal static async Task CheckRoute(int port)
    {
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        foreach (var (path, host, browser) in new[]
        {
            ("/", "sync.example.com", false),
            ("/vrcx/sync", "wrong.example.com", false),
            ("/vrcx/sync?unexpected=value", "sync.example.com", false),
            ("/vrcx/sync", "sync.example.com", true)
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}{path}");
            request.Headers.Host = host;
            request.Headers.Add("Connection", "Upgrade");
            request.Headers.Add("Upgrade", "websocket");
            request.Headers.Add("Sec-WebSocket-Version", "13");
            request.Headers.Add("Sec-WebSocket-Key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
            if (browser) request.Headers.Add("Origin", "https://example.com");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode != HttpStatusCode.NotFound) throw new Exception("Unexpected WebSocket route");
        }
        Console.WriteLine("Passed path, hostname, query and browser origin checks");
    }

    private record TestPeer : Pairing
    {
        private readonly IPEndPoint edge;
        private readonly X509Certificate2 certificate;
        internal TestPeer(Pairing peer, IPEndPoint edge, X509Certificate2 certificate) : base(peer)
        {
            this.edge = edge;
            this.certificate = certificate;
        }

        protected override SocketsHttpHandler CreateHandler()
        {
            var handler = base.CreateHandler();
            handler.UseProxy = false;
            handler.ConnectCallback = async (ctx, ct) =>
            {
                if (ctx.DnsEndPoint.Host != Domain || ctx.DnsEndPoint.Port != 443)
                    throw new InvalidDataException("Wrong WSS endpoint");
                var tcp = new TcpClient();
                await tcp.ConnectAsync(edge, ct);
                return tcp.GetStream();
            };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) => certificate.Equals(cert);
            return handler;
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        certificate.Dispose();
        stop.Dispose();
    }
}
