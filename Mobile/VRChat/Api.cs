using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VRCX.Mobile.VRChat;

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

internal sealed record DeviceCode(string Secret, string Code, DateTimeOffset Expires, int Interval)
{
    internal Uri Link => new("https://vrchat.com/home/device?source=app&code=" + Uri.EscapeDataString(Code));
}

internal sealed class Api : IDisposable
{
    private static readonly Uri Root = new("https://api.vrchat.cloud/api/1/");
    internal const string Agent = "VRCX-Mobile/1.2.0 (https://github.com/jessDe/VRCX-M)";
    private readonly HttpClient http;
    private readonly CookieContainer cookies = new();
    private DateTimeOffset retryAfter;
    internal JsonObject Me { get; private set; } = new();
    internal string UserId => Me.Text("id");
    internal string Session => cookies.GetCookies(new Uri(Root, "auth/user"))["auth"]?.Value ?? "";

    internal Api(HttpMessageHandler? transport = null)
    {
        http = new HttpClient(transport ?? new HttpClientHandler
        {
            UseCookies = false, AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        })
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

    internal async Task<JsonNode> Send(string path, string method = "GET", JsonObject? body = null,
        CancellationToken ct = default)
    {
        var uri = new Uri(Root, path);
        if (!Root.IsBaseOf(uri) || uri.UserInfo.Length != 0) throw new InvalidOperationException();
        if (DateTimeOffset.UtcNow < retryAfter) throw new ApiError(429, "VRChat is limiting requests. Try again shortly.");
        using var request = new HttpRequestMessage(new HttpMethod(method), uri);
        var header = cookies.GetCookieHeader(uri);
        if (header != "") request.Headers.Add("Cookie", header);
        if (method != "GET")
            request.Content = new StringContent(body?.ToJsonString() ?? "{}", Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (var value in values) cookies.SetCookies(uri, value);
        var raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            if (path == "auth/device/status" && status == 400)
            {
                if (raw.Contains("authorization_pending")) return new JsonObject { ["status"] = "pending" };
                if (raw.Contains("slow_down")) return new JsonObject { ["status"] = "slow_down" };
            }
            if (status == 429) retryAfter = response.Headers.RetryAfter?.Date ??
                DateTimeOffset.UtcNow.Add(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));
            throw new ApiError(status, status switch
            {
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

    internal async Task<DeviceCode> StartLogin(CancellationToken ct)
    {
        await Send("config", ct: ct);
        var device = await Send("auth/device/code", "POST", ct: ct);
        var code = Id(device.Text("userCode"));
        var secret = device.Text("deviceCode");
        if (secret.Length == 0) throw new InvalidDataException("VRChat did not return a device code.");
        int.TryParse(device.Text("interval"), out var interval);
        int.TryParse(device.Text("expiresIn"), out var seconds);
        return new(secret, code, DateTimeOffset.UtcNow.AddSeconds(seconds > 0 ? seconds : 300), Math.Max(interval, 5));
    }

    internal async Task<bool> CheckLogin(DeviceCode device, CancellationToken ct)
    {
        var data = await Send("auth/device/status", "POST", new() { ["deviceCode"] = device.Secret }, ct);
        if (data["user"] is JsonObject user)
        {
            SetUser(user);
            return true;
        }
        if (data.Text("status") == "slow_down") throw new ApiError(429, "Please wait before checking again.");
        if (data.Text("status") is "denied" or "expired" or "access_denied")
            throw new ApiError(400, "Sign-in declined or expired. Start a new sign-in.");
        return false;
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
        if (user.Text("id").Length == 0 || Session.Length == 0)
            throw new ApiError(401, "VRChat did not return a valid session. Please sign in again.");
        Me = user;
    }

    public void Dispose() => http.Dispose();
}
