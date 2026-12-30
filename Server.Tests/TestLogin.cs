using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using VRCX.Server;
using VRCX.Server.VRChat;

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
        app.MapGet("/api/1/config", (HttpContext ctx) =>
            ctx.Request.Headers.ContainsKey("Authorization") ? Results.StatusCode(500) : Results.Json(new { }));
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

        const string username = "tést +@local", password = "p%:/? 雪", code = "012345";
        const string encoded = "t%C3%A9st%20%2B%40local:p%25%3A%2F%3F%20%E9%9B%AA";
        var basic = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(encoded));
        var scenario = "device";
        int attempts = 0, verifications = 0, profiles = 0, revocations = 0;
        app.MapPut("/api/1/logout", (HttpContext ctx) =>
        {
            if (ctx.Request.Headers.ContainsKey("Authorization") || ctx.Request.Cookies["auth"] != "local-session")
                return Results.Unauthorized();
            revocations++;
            return Results.Ok();
        });
        app.MapGet("/api/1/auth/user", (HttpContext ctx) =>
        {
            if (!ctx.Request.Headers.ContainsKey("Authorization"))
            {
                profiles++;
                if (ctx.Request.Cookies["auth"] != "local-session") return Results.Unauthorized();
                if (ctx.Request.Cookies.ContainsKey("twoFactorAuth")) return Results.StatusCode(500);
                return Results.Json(new { id = "usr_verified" });
            }
            attempts++;
            if (ctx.Request.Headers.Authorization != basic || ctx.Request.QueryString.HasValue)
                return Results.StatusCode(500);
            if (int.TryParse(scenario, out var status))
                return Results.Json(new { error = $"{username} {password} {code} {basic}" }, statusCode: status);
            if (scenario == "renew")
            {
                if (ctx.Request.Headers.Cookie.ToString() != "twoFactorAuth=remembered-device")
                    return Results.StatusCode(500);
                ctx.Response.Headers.Append("Set-Cookie", "auth=renewed-session; Path=/; Secure; HttpOnly");
                ctx.Response.Headers.Append("Set-Cookie", "twoFactorAuth=updated-device; Max-Age=3600; Path=/; Secure; HttpOnly");
                return Results.Json(new { id = "usr_verified" });
            }
            if (scenario == "missing-cookie") return Results.Json(new { id = "usr_verified" });
            var cookie = scenario == "plain" ? "local-session" : "pending";
            ctx.Response.Headers.Append("Set-Cookie", $"auth={cookie}; Path=/; Secure; HttpOnly");
            if (scenario == "plain") return Results.Json(new { id = "usr_verified" });
            var factors = scenario switch
            {
                "email" => new[] { "emailOtp" },
                "unsupported" => new[] { "unknown" },
                _ => new[] { "totp", "otp" }
            };
            return Results.Json(new { requiresTwoFactorAuth = factors });
        });
        app.MapPost("/api/1/auth/twofactorauth/{method}/verify", async (HttpContext ctx, string method) =>
        {
            verifications++;
            var body = await ctx.Request.ReadFromJsonAsync<JsonElement>();
            if (ctx.Request.Headers.ContainsKey("Authorization") || ctx.Request.Cookies["auth"] != "pending" ||
                ctx.Request.QueryString.HasValue || method != (scenario == "email" ? "emailotp" : "totp") ||
                body.EnumerateObject().Count() != 1 || body.GetProperty("code").GetString() != code)
                return Results.StatusCode(500);
            if (scenario == "rejected") return Results.Json(new { verified = false });
            ctx.Response.Headers.Append("Set-Cookie", "auth=local-session; Path=/; Secure; HttpOnly");
            if (scenario == "remember")
                ctx.Response.Headers.Append("Set-Cookie", "twoFactorAuth=remembered-device; Domain=.vrchat.cloud; Max-Age=3600; Path=/; Secure; HttpOnly");
            return Results.Json(new { verified = true });
        });
        app.MapGet("/api/1/auth", (HttpContext ctx) =>
        {
            // Compare the entire header so a stale cookie with the same name cannot hide behind the new one.
            if (ctx.Request.Headers.ContainsKey("Authorization")) return Results.StatusCode(500);
            var rotation = ctx.Request.Headers.Cookie.ToString() switch
            {
                "auth=local-session" => "auth=domain-session; Domain=.vrchat.cloud; Max-Age=3600",
                "auth=domain-session" => "auth=host-session; Max-Age=3600",
                "auth=host-session" => "auth=; Max-Age=0",
                _ => null
            };
            if (rotation == null) return Results.StatusCode(500);
            ctx.Response.Headers.Append("Set-Cookie", rotation + "; Path=/; Secure; HttpOnly");
            return rotation.StartsWith("auth=;") ? Results.Unauthorized() : Results.Json(new { ok = true });
        });
        await app.StartAsync();
        try
        {
            var port = new Uri(app.Urls.Single()).Port;
            Api NewClient()
            {
                var handler = Api.CreateTransport();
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
                return new Api(handler);
            }
            using var client = NewClient();
            var device = await client.StartLogin(default);
            if (!device.Link.Query.Contains("lang=en") || !await client.CheckLogin(device, default) ||
                client.Session != "local-session" || client.UserId != "usr_verified")
                throw new Exception("Managed cookie handoff failed");
            Console.WriteLine("Passed HTTPS device approval, multiple cookies and verified profile");

            async Task<SavedCookie?> Check(string name, LoginFactor? factor = null, bool success = true)
            {
                scenario = name;
                attempts = verifications = profiles = 0;
                using var login = NewClient();
                SavedCookie? remembered = null;
                int prompts = 0;
                try
                {
                    await login.LoginWithPassword(username, password, requested =>
                    {
                        if (requested != factor || ++prompts != 1) throw new Exception($"Unexpected prompt: {name}");
                        return code;
                    }, default);
                    if (!success || login.UserId != "usr_verified" || login.Session != "local-session" ||
                        (factor != null && profiles != 1)) throw new Exception($"Unexpected sign-in result: {name}");
                    var folder = Directory.CreateTempSubdirectory("VRCX-login-");
                    try
                    {
                        var state = new State(folder.FullName, login.UserId, IPAddress.Loopback);
                        var remember = name == "remember";
                        await Tracker.SaveLogin(state, login, default, remember ? new(username, password) : null);
                        var saved = new SessionStore(state).Read();
                        var payload = state.Read("tracking.session");
                        if (folder.GetFiles().Length != 2 || !File.Exists(state.FilePath("tracking.lock")) ||
                            saved?.Auth.Value != "local-session" || saved.Trusted != (remember ? login.TrustedCookie : null) ||
                            (saved.Remembered != null) != remember ||
                            payload == null || new[] { username, password, code, basic }.Any(value =>
                                payload.Contains(JsonSerializer.Serialize(value), StringComparison.Ordinal)))
                            throw new Exception("Unexpected persisted login data");
                        remembered = saved.Trusted;
                        using var restarted = NewClient();
                        await restarted.Restore(saved.Auth, default);
                        if (restarted.UserId != login.UserId) throw new Exception($"Session did not survive restart: {name}");
                        try
                        {
                            await Tracker.Login(state, false, default);
                            throw new Exception("Permitted a new login over an existing session");
                        }
                        catch (InvalidDataException ex) when (ex.Message.Contains("already saved")) { }
                    }
                    finally { folder.Delete(true); }
                }
                catch (ApiError ex) when (!success)
                {
                    if (new[] { username, password, code, basic, "pending" }.Any(ex.Message.Contains) ||
                        login.UserId.Length != 0 || ex.Status == 500 || (name == "rejected" && profiles != 0) ||
                        (int.TryParse(name, out var status) && status != ex.Status))
                        throw new Exception($"Unexpected sign-in error: {name}");
                }
                if (attempts != 1 || prompts != (factor == null ? 0 : 1) || verifications != prompts)
                    throw new Exception($"Incorrect number of credential or code submissions: {name}");
                return remembered;
            }
            await Check("plain");
            await Check("email", LoginFactor.Email);
            await Check("authenticator", LoginFactor.Authenticator);
            await Check("rejected", LoginFactor.Authenticator, false);
            foreach (var failure in new[] { "401", "403", "429", "missing-cookie", "unsupported" })
                await Check(failure, success: false);

            var remembered = await Check("remember", LoginFactor.Authenticator);
            if (remembered is not { Value: "remembered-device", Expired: false, Expires: not null } trusted)
                throw new Exception("Verification lost the remembered-device cookie or its expiry");
            using var expired = NewClient();
            var stale = trusted with { Expires = DateTimeOffset.UtcNow.AddMinutes(-1) };
            expired.UseTrustedCookie(stale);
            var before = profiles;
            try
            {
                await expired.Restore(stale, default);
                throw new Exception("Restored an expired session");
            }
            catch (ApiError ex) when (ex.Status == 401) { }
            if (expired.TrustedCookie != null || profiles != before)
                throw new Exception("Retained expired device trust or sent an expired session");
            scenario = "renew";
            using var renewed = NewClient();
            renewed.UseTrustedCookie(trusted);
            await renewed.LoginWithPassword(username, password, _ => throw new Exception("Unexpected second code"), default);
            if (attempts != 2 || verifications != 1 || renewed.UserId != "usr_verified" ||
                renewed.Session != "renewed-session" || renewed.TrustedCookie?.Value != "updated-device")
                throw new Exception("Remembered-device sign-in failed to rotate both cookies");

            using var active = NewClient();
            await active.Restore("local-session", default);
            foreach (var expected in new[] { "domain-session", "host-session" })
            {
                await active.Send("auth");
                if (active.Session != expected || active.AuthCookie is not { Expires: not null, Expired: false })
                    throw new Exception("Lost session rotation or expiry across cookie scopes");
            }
            if (active.TakeSessionCheck()) throw new Exception("Successful rotation triggered a session check");
            try
            {
                await active.Send("auth");
                throw new Exception("Failed to report the rejected API call");
            }
            catch (ApiError ex) when (ex.Status == 401) { }
            if (active.Session.Length != 0 || !active.TakeSessionCheck() || active.TakeSessionCheck())
                throw new Exception("Session deletion should request exactly one check and leave no stale cookie");
            Console.WriteLine("Passed remembered-device login, cookie scope changes, expiry and session rejection");

            var other = Directory.CreateTempSubdirectory("VRCX-wrong-login-");
            try
            {
                using var wrong = NewClient();
                scenario = "email";
                await wrong.LoginWithPassword(username, password, _ => code, default);
                try
                {
                    await Tracker.SaveLogin(new State(other.FullName, "usr_other", IPAddress.Loopback), wrong, default);
                    throw new Exception("Saved another account's session");
                }
                catch (InvalidDataException) when (revocations == 1 && other.GetFiles().Length == 0) { }
            }
            finally { other.Delete(true); }
            Console.WriteLine("Passed HTTPS password login, both code methods, cookie rotation and rejected sign-ins");
        }
        finally { await app.StopAsync(); }
    }
}
