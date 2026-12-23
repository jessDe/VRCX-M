using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using VRCX.Mobile.VRChat;

// Exercise the real HTTP cookie transport over loopback. Nothing is sent to VRChat.
internal static class TestLogin
{
    internal static async Task Run()
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(cert)));
        await using var app = builder.Build();
        app.MapGet("/api/1/config", () => Results.Json(new { }));
        app.MapPost("/api/1/auth/device/code", () => Results.Json(new
        {
            deviceCode = "dc_local", userCode = "TEST1234",
            verificationUrlComplete = "https://vrchat.com/home/device?code=TEST1234&source=app&lang=en"
        }));
        app.MapPost("/api/1/auth/device/status", (HttpContext ctx) =>
        {
            ctx.Response.Headers.Append("Set-Cookie", "auth=local-session; Domain=.vrchat.cloud; Path=/; Secure; HttpOnly; SameSite=Lax");
            ctx.Response.Headers.Append("Set-Cookie", "other=value; Path=/api/1; Secure; HttpOnly");
            return Results.Json(new { user = new { displayName = "Partial" } });
        });
        app.MapGet("/api/1/auth/user", (HttpContext ctx) =>
            ctx.Request.Cookies["auth"] == "local-session" ? Results.Json(new { id = "usr_verified" }) : Results.Unauthorized());
        await app.StartAsync();
        try
        {
            var port = new Uri(app.Urls.Single()).Port;
            using var handler = Api.CreateTransport();
            handler.UseProxy = false;
            handler.SslOptions.RemoteCertificateValidationCallback = (_, peer, _, _) => cert.Equals(peer);
            handler.ConnectCallback = async (ctx, ct) =>
            {
                if (ctx.DnsEndPoint.Host != "api.vrchat.cloud" || ctx.DnsEndPoint.Port != 443)
                    throw new InvalidOperationException("Unexpected API endpoint");
                var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
                return tcp.GetStream();
            };
            using var client = new Api(handler);
            var device = await client.StartLogin(default);
            if (!device.Link.Query.Contains("lang=en") || !await client.CheckLogin(device, default) ||
                client.Session != "local-session" || client.UserId != "usr_verified")
                throw new Exception("Managed cookie handoff failed");
            Console.WriteLine("Passed HTTPS device approval, multiple cookies and verified profile");
        }
        finally { await app.StopAsync(); }
    }
}
