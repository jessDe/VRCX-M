using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VRCX.Server.VRChat;

internal sealed class ApiError(int status, string message, bool needsCode = false) : Exception(message)
{
    internal int Status { get; } = status;
    internal bool NeedsCode { get; } = needsCode;
}

internal static class Fields
{
    internal static string Text(this JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value ? value.ToString() : "";

    internal static string First(this JsonNode? node, params string[] keys) =>
        keys.Select(node.Text).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";

    internal static bool Flag(this JsonNode? node, string key) =>
        string.Equals(node.Text(key), "true", StringComparison.OrdinalIgnoreCase);

    internal static string Join(params string[] values) =>
        string.Join("  ·  ", values.Where(s => !string.IsNullOrWhiteSpace(s)));

    internal static string LocalTime(string date) =>
        DateTimeOffset.TryParse(date, out var time) ? time.ToLocalTime().ToString("g") : date;
}

internal sealed record DeviceCode(string Secret, string Code, DateTimeOffset Expires, int Interval, Uri Link)
{
    internal static Uri ApprovalLink(string complete, string code, string secret)
    {
        // Only display the public verification URL. The polling secret stays in this process.
        if (Uri.TryCreate(complete, UriKind.Absolute, out var link) &&
            link.Scheme == Uri.UriSchemeHttps && link.Host == "vrchat.com" && link.IsDefaultPort &&
            link.UserInfo.Length == 0 && link.Fragment.Length == 0 &&
            link.AbsolutePath.StartsWith("/home/", StringComparison.Ordinal) &&
            System.Web.HttpUtility.ParseQueryString(link.Query)["code"] == code &&
            !Uri.UnescapeDataString(link.AbsoluteUri).Contains(secret, StringComparison.Ordinal))
            return link;
        return new Uri("https://vrchat.com/home/device?code=" + Uri.EscapeDataString(code) + "&source=app");
    }
}

internal enum LoginFactor { Email, Authenticator }

internal sealed record SavedCookie(string Value, DateTimeOffset? Expires = null, string Path = "/")
{
    internal bool Expired => Expires <= DateTimeOffset.UtcNow;
    public override string ToString() => "[private cookie]";
}

internal sealed class Api : IDisposable
{
    internal static readonly Uri Root = new("https://api.vrchat.cloud/api/1/");
    private static readonly Uri LoginUri = new(Root, "auth/user");
    internal const string Agent = "VRCX-Server/1.1.0 (https://github.com/jessDe/VRCX-M)";
    private readonly HttpClient http;
    private readonly CookieContainer cookies;
    private volatile CookieContainer auth = new(), trusted = new();
    private string? approvedAccount;
    private long retryAfter;
    private int checkSession;
    internal JsonObject Me { get; private set; } = new();
    internal string UserId => Me.Text("id");
    internal string Session => auth.GetCookies(LoginUri)["auth"]?.Value ?? "";
    internal SavedCookie? AuthCookie => ReadCookie(auth, "auth");
    internal SavedCookie? TrustedCookie => ReadCookie(trusted, "twoFactorAuth");
    internal DateTimeOffset RetryAfter => new(Interlocked.Read(ref retryAfter), TimeSpan.Zero);
    internal bool TakeSessionCheck() => Interlocked.Exchange(ref checkSession, 0) != 0;
    internal void RequestSessionCheck() => Interlocked.Exchange(ref checkSession, 1);

    internal static SocketsHttpHandler CreateTransport() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    internal Api() : this(CreateTransport()) { }
    internal Api(SocketsHttpHandler handler) : this(handler, handler.CookieContainer) { }

    internal Api(HttpMessageHandler transport, CookieContainer cookieJar)
    {
        // Handle cookies below so a remembered device is used only for password login.
        if (transport is SocketsHttpHandler handler) handler.UseCookies = false;
        cookies = cookieJar;
        http = new HttpClient(transport)
        {
            BaseAddress = Root, Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 12 * 1024 * 1024
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(Agent);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private static SavedCookie? ReadCookie(CookieContainer jar, string name)
    {
        var cookie = jar.GetCookies(LoginUri)[name];
        if (cookie == null || cookie.Value.Length == 0) return null;
        return new(cookie.Value, cookie.Expires == DateTime.MinValue ? null : cookie.Expires.ToUniversalTime(), cookie.Path);
    }

    private static CookieContainer RestoreCookie(string name, SavedCookie saved)
    {
        var jar = new CookieContainer();
        if (!saved.Expired && !string.IsNullOrEmpty(saved.Value))
            jar.Add(LoginUri, new Cookie(name, saved.Value, saved.Path)
            {
                Secure = true, Expires = saved.Expires?.UtcDateTime ?? DateTime.MinValue
            });
        return jar;
    }

    internal void UseTrustedCookie(SavedCookie cookie) => trusted = RestoreCookie("twoFactorAuth", cookie);

    private void AcceptCookies(Uri origin, HttpResponseMessage response, CookieContainer sentAuth, CookieContainer sentTrust)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var headers)) return;
        CookieContainer? nextAuth = null, nextTrust = null;
        // Split combined headers before assigning a jar. A second cookie must
        // never ride along in the first cookie's scope.
        foreach (var header in Microsoft.Net.Http.Headers.SetCookieHeaderValue.ParseList(headers.ToList()))
        {
            var name = header.Name.Value;
            try
            {
                // Replace a credential as one unit. VRChat can change its scope
                // from host-only to .vrchat.cloud or clear it with Max-Age=0.
                // Keeping both scopes in the same jar could send stale duplicates.
                if (name is "auth" or "twoFactorAuth")
                {
                    var replacement = new CookieContainer();
                    replacement.SetCookies(origin, header.ToString());
                    if (name == "auth") nextAuth = replacement;
                    else nextTrust = replacement;
                }
                else cookies.SetCookies(origin, header.ToString());
            }
            catch (CookieException) { } // Ignore invalid upstream cookies without logging their values.
        }
        // A late 401 from another request using the previous session must
        // not erase cookies rotated while that request was in flight.
        if (nextAuth != null) Interlocked.CompareExchange(ref auth, nextAuth, sentAuth);
        if (nextTrust != null) Interlocked.CompareExchange(ref trusted, nextTrust, sentTrust);
    }

    internal static string Id(string value)
    {
        if (value.Length is 0 or > 128 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new InvalidDataException("This record does not have a usable ID.");
        return value;
    }

    internal Task<JsonNode> Send(string path, string method = "GET", JsonObject? body = null,
        CancellationToken ct = default) => SendRequest(path, method, body, ct);

    internal async Task<HttpResponseMessage> SendAuthenticated(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri == null || !Root.IsBaseOf(request.RequestUri) || request.RequestUri.UserInfo.Length != 0)
            throw new InvalidOperationException();
        if (DateTimeOffset.UtcNow < RetryAfter)
            throw new ApiError(429, "VRChat is limiting requests. Try again shortly.");
        var uri = request.RequestUri;
        var login = uri == LoginUri && request.Headers.Authorization?.Scheme == "Basic";
        var sentAuth = auth;
        var sentTrust = trusted;
        var header = string.Join("; ", new[] { (login ? sentTrust : sentAuth).GetCookieHeader(uri),
            cookies.GetCookieHeader(uri) }.Where(s => s.Length > 0));
        if (header.Length > 0) request.Headers.Add("Cookie", header);
        var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        AcceptCookies(uri, response, sentAuth, sentTrust);
        if (response.StatusCode == HttpStatusCode.Unauthorized && UserId.Length > 0)
            RequestSessionCheck();
        if ((int)response.StatusCode == 429) Interlocked.Exchange(ref retryAfter, (response.Headers.RetryAfter?.Date ??
            DateTimeOffset.UtcNow.Add(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1))).UtcTicks);
        return response;
    }

    private async Task<JsonNode> SendRequest(string path, string method, JsonObject? body, CancellationToken ct,
        AuthenticationHeaderValue? login = null)
    {
        var uri = new Uri(Root, path);
        using var request = new HttpRequestMessage(new HttpMethod(method), uri);
        request.Headers.Authorization = login;
        if (method != "GET")
            request.Content = new StringContent(body?.ToJsonString() ?? "{}", Encoding.UTF8, "application/json");
        using var response = await SendAuthenticated(request, ct).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            if (path == "auth/device/status" && status == 400)
            {
                if (raw.Contains("authorization_pending")) return new JsonObject { ["status"] = "pending" };
                if (raw.Contains("slow_down")) return new JsonObject { ["status"] = "slow_down" };
            }
            throw new ApiError(status, status switch
            {
                401 or 403 when login != null => "VRChat declined sign-in. Check your username and password.",
                400 or 401 or 403 when path.StartsWith("auth/twofactorauth/") =>
                    "VRChat rejected the one-time code. Run login again with a fresh code.",
                401 => "Your VRChat session has expired. Sign in again.",
                403 => "You don’t have permission for this action.",
                404 => "This item is no longer available.",
                429 => "VRChat is limiting requests. Try again shortly.",
                _ when path.StartsWith("auth/device/") => "VRChat could not authorize this device. Start a new sign-in.",
                _ => $"VRChat could not complete this request (HTTP {status})."
            });
        }
        if (string.IsNullOrWhiteSpace(raw)) return new JsonObject();
        try { return JsonNode.Parse(raw) ?? new JsonObject(); }
        catch (JsonException) when (method != "GET" && !raw.TrimStart().StartsWith('<')) { return new JsonObject(); }
    }

    internal Task LoginWithPassword(string username, string password, Func<LoginFactor, string> readCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username) || password.Length == 0)
            throw new InvalidDataException("A VRChat username and password are required.");
        // Scope Basic credentials to this one request. Verification and subsequent
        // requests use the session cookie, including any rotation during 2FA.
        var credentials = Uri.EscapeDataString(username) + ":" + Uri.EscapeDataString(password);
        var header = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(credentials)));
        return FinishLogin(SendRequest("auth/user", "GET", null, ct, header), readCode, ct);
    }

    private async Task FinishLogin(Task<JsonNode> signIn, Func<LoginFactor, string> readCode, CancellationToken ct)
    {
        var result = await signIn;
        if (Session.Length == 0)
            throw new ApiError(401, "VRChat did not return a session. Run login again.");
        if (result["requiresTwoFactorAuth"] is not JsonArray { Count: > 0 } factors)
        {
            SetUser(result.AsObject());
            return;
        }

        var factor = factors.Any(x => x?.ToString() == "emailOtp") ? LoginFactor.Email
            : factors.Any(x => x?.ToString() == "totp") ? LoginFactor.Authenticator
            : throw new ApiError(401, "This account needs another verification method. Run login-device.", needsCode: true);
        ct.ThrowIfCancellationRequested();
        var code = readCode(factor).Trim();
        if (code.Length != 6 || !code.All(char.IsAsciiDigit))
            throw new InvalidDataException("Enter a six-digit one-time code. Run login again.");
        var method = factor == LoginFactor.Email ? "emailotp" : "totp";
        var check = await Send($"auth/twofactorauth/{method}/verify", "POST", new() { ["code"] = code }, ct);
        if (check["verified"] is not JsonValue verified || !verified.TryGetValue<bool>(out var ok) || !ok)
            throw new ApiError(401, "VRChat did not verify the one-time code. Run login again with a fresh code.");
        await RefreshMe(ct);
    }

    internal async Task<DeviceCode> StartLogin(CancellationToken ct)
    {
        await Send("config", ct: ct);
        var device = await Send("auth/device/code", "POST", ct: ct);
        var code = Id(device.Text("userCode"));
        var secret = device.Text("deviceCode");
        if (secret.Length == 0) throw new InvalidDataException("VRChat did not return a device code.");
        int.TryParse(device.Text("interval"), out var interval);
        int.TryParse(device.Text("expiresIn"), out var seconds);
        var link = DeviceCode.ApprovalLink(device.Text("verificationUrlComplete"), code, secret);
        return new(secret, code, DateTimeOffset.UtcNow.AddSeconds(seconds > 0 ? seconds : 300), Math.Max(interval, 5), link);
    }

    internal async Task<bool> CheckLogin(DeviceCode device, CancellationToken ct)
    {
        // Device codes are single-use. Retry only the profile request after approval.
        if (approvedAccount == null)
        {
            var data = await Send("auth/device/status", "POST", new() { ["deviceCode"] = device.Secret }, ct);
            if (data.Text("status") == "slow_down") throw new ApiError(429, "Please wait before checking again.");
            if (data.Text("status") is "denied" or "expired" or "access_denied")
                throw new ApiError(400, "Sign-in declined or expired. Start a new sign-in.");
            if (data["user"] is not JsonObject && data.Text("status") != "approved")
                return false;
            if (Session.Length == 0)
                throw new ApiError(401, "Device approved, but no VRChat session cookie was received. Start a new sign-in.");
            approvedAccount = data["user"].Text("id");
        }
        var profile = (await Send("auth/user", ct: ct)).AsObject();
        if (approvedAccount.Length > 0 && profile.Text("id") != approvedAccount)
            throw new ApiError(401, "VRChat returned a different account after approval. Start a new sign-in.");
        SetUser(profile);
        return true;
    }

    internal Task Restore(string token, CancellationToken ct) => Restore(new SavedCookie(token), ct);

    internal async Task Restore(SavedCookie cookie, CancellationToken ct)
    {
        auth = RestoreCookie("auth", cookie);
        if (Session.Length == 0) throw new ApiError(401, "The saved VRChat session is missing or expired.");
        await RefreshMe(ct);
    }

    internal async Task RefreshMe(CancellationToken ct = default) =>
        SetUser((await Send("auth/user", ct: ct)).AsObject());

    private void SetUser(JsonObject user)
    {
        if (user["requiresTwoFactorAuth"] is JsonArray { Count: > 0 })
            throw new ApiError(401, "VRChat requires a new one-time code. Run login again.", needsCode: true);
        if (user.Text("id").Length == 0)
            throw new ApiError(502, "VRChat did not return a valid profile.");
        if (Session.Length == 0)
            throw new ApiError(401, "VRChat cleared the session during account verification. Please sign in again.");
        Me = user;
    }

    public void Dispose() => http.Dispose();
}
