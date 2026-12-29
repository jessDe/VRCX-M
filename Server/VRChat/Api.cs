using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VRCX.Server.VRChat;

internal sealed class ApiError(int status, string message) : Exception(message)
{
    internal int Status { get; } = status;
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

internal sealed class Api : IDisposable
{
    internal static readonly Uri Root = new("https://api.vrchat.cloud/api/1/");
    internal const string Agent = "VRCX-Server/1.1.0 (https://github.com/jessDe/VRCX-M)";
    private readonly HttpClient http;
    private readonly CookieContainer cookies;
    private string? approvedAccount;
    private long retryAfter;
    internal JsonObject Me { get; private set; } = new();
    internal string UserId => Me.Text("id");
    internal string Session => cookies.GetCookies(new Uri(Root, "auth/user"))["auth"]?.Value ?? "";

    // Keep approval, profile verification and subsequent requests on the same
    // managed cookie jar, isolated from the browser used to authorize the device.
    internal static SocketsHttpHandler CreateTransport() => new()
    {
        UseCookies = true, AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    internal Api() : this(CreateTransport()) { }
    internal Api(SocketsHttpHandler handler) : this(handler, handler.CookieContainer) { }

    internal Api(HttpMessageHandler transport, CookieContainer cookieJar)
    {
        cookies = cookieJar;
        http = new HttpClient(transport)
        {
            BaseAddress = Root, Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 12 * 1024 * 1024
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(Agent);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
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
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref retryAfter))
            throw new ApiError(429, "VRChat is limiting requests. Try again shortly.");
        var response = await http.SendAsync(request, ct).ConfigureAwait(false);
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
            : throw new ApiError(401, "This account needs another verification method. Run login-device.");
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

    internal async Task Restore(string token, CancellationToken ct)
    {
        cookies.Add(Root, new Cookie("auth", token, "/") { Secure = true });
        await RefreshMe(ct);
    }

    internal async Task RefreshMe(CancellationToken ct = default) =>
        SetUser((await Send("auth/user", ct: ct)).AsObject());

    private void SetUser(JsonObject user)
    {
        if (user.Text("id").Length == 0 || user["requiresTwoFactorAuth"] is JsonArray { Count: > 0 })
            throw new ApiError(401, "VRChat did not return a signed-in profile. Please sign in again.");
        if (Session.Length == 0)
            throw new ApiError(401, "VRChat cleared the session during account verification. Please sign in again.");
        Me = user;
    }

    public void Dispose() => http.Dispose();
}
