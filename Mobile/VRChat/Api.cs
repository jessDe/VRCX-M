using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using VRCX.Sync;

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

internal sealed class Api : IDisposable
{
    private static readonly Uri Root = new("https://api.vrchat.cloud/api/1/");
    internal const string Agent = "VRCX-Mobile/1.5.0 (https://github.com/jessDe/VRCX-M)";
    internal Pairing? Server { get; }
    internal PairedImageCache? Images { get; }
    private readonly HttpClient http;
    private readonly CookieContainer cookies;
    private string? approvedAccount;
    private DateTimeOffset retryAfter;
    internal JsonObject Me { get; private set; } = new();
    internal string UserId => Me.Text("id");
    internal string Session => cookies.GetCookies(new Uri(Root, "auth/user"))["auth"]?.Value ?? "";

    // Keep approval, profile verification and subsequent requests on the same
    // managed cookie jar, independent of iOS browser and native HTTP storage.
    internal static SocketsHttpHandler CreateTransport() => new()
    {
        UseCookies = true, AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    internal Api() : this(CreateTransport()) { }
    internal Api(Pairing server) : this(new DockerTransport(server), new CookieContainer())
    {
        if (!server.IsServer) throw new InvalidDataException("A Docker pairing is required.");
        Server = server;
        Images = new(server, () => new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(FileSystem.CacheDirectory, "paired-images.sqlite"), DefaultTimeout = 1
        }.ToString()), 128 * PairedImageCache.MiB);
    }

    // Docker owns the VRChat session. This client has no direct transport to
    // fall back to, even if a request times out or the server goes offline.
    private sealed class DockerTransport(Pairing server) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            try
            {
                var result = await server.CallAsync(request.RequestUri!.AbsoluteUri, request.Method.Method, body, ct,
                    request.Content?.Headers.ContentType?.ToString(), throwOnSyncOnly: true);
                var response = new HttpResponseMessage((HttpStatusCode)result.Status)
                {
                    Content = result.Bytes is { Length: > 0 } bytes
                        ? new ByteArrayContent(bytes)
                        : new StringContent(result.Body, Encoding.UTF8, "application/json")
                };
                if (result.Bytes is { Length: > 0 } && MediaTypeHeaderValue.TryParse(result.ContentType, out var type))
                    response.Content.Headers.ContentType = type;
                return response;
            }
            catch (PairingAccessException) { throw; }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                throw new ApiError(503, "Can’t reach Docker. Check your connection and server availability.");
            }
        }
    }

    internal static bool IsImageUrl(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo == "" &&
        uri.Host is "api.vrchat.cloud" or "files.vrchat.cloud" or "assets.vrchat.com" or "d348imysud55la.cloudfront.net";

    internal async Task<(byte[] Data, string Mime)> ServerImage(Uri uri, CancellationToken ct)
    {
        if (Images == null || UserId.Length == 0 || !IsImageUrl(uri))
            throw new InvalidDataException("Unsupported image address.");
        var url = uri.GetLeftPart(UriPartial.Query);
        var image = await Images.Get(url, () => DownloadImage(url), ct).ConfigureAwait(false);
        return (image.Bytes!, image.ContentType!);
    }

    private async Task<ApiReply> DownloadImage(string url)
    {
        using var response = await http.GetAsync(url).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var type = response.Content.Headers.ContentType?.MediaType;
        if (type is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif" or "image/avif"))
            throw new HttpRequestException("Unsupported image format.");
        return new((int)response.StatusCode, "", type, await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
    }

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

    internal async Task<JsonNode> Send(string path, string method = "GET", JsonObject? body = null,
        CancellationToken ct = default)
    {
        var uri = new Uri(Root, path);
        if (!Root.IsBaseOf(uri) || uri.UserInfo.Length != 0) throw new InvalidOperationException();
        if (DateTimeOffset.UtcNow < retryAfter) throw new ApiError(429, "VRChat is limiting requests. Try again shortly.");
        using var request = new HttpRequestMessage(new HttpMethod(method), uri);
        if (method != "GET")
            request.Content = new StringContent(body?.ToJsonString() ?? "{}", Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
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
                401 when Server != null => "Docker needs a valid VRChat session. Check the server’s tracking login.",
                503 when Server != null => "Docker can’t reach the VRChat account right now. Check the server’s tracking status.",
                403 when Server != null && method == "GET" && path == "auth/user" =>
                    "VRChat denied the profile request. Check the Docker server’s tracking login.",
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
        if (Server != null) throw new InvalidOperationException();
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
        if (Server != null) throw new InvalidOperationException();
        cookies.Add(Root, new Cookie("auth", token, "/") { Secure = true });
        await RefreshMe(ct);
    }

    internal async Task RefreshMe(CancellationToken ct = default)
    {
        var profile = await Send("auth/user", ct: ct);
        if (profile is not JsonObject user)
            throw new InvalidDataException("VRChat did not return a valid profile.");
        SetUser(user);
    }

    private void SetUser(JsonObject user)
    {
        if (user.Text("id").Length == 0)
            throw new ApiError(401, Server != null ? "Docker did not return a signed-in VRChat profile."
                : "VRChat did not return a signed-in profile. Please sign in again.");
        if (Server != null && user.Text("id") != Server.Account)
            throw new ApiError(401, "The Docker profile does not match the paired account.");
        if (Server == null && Session.Length == 0)
            throw new ApiError(401, "VRChat cleared the session during account verification. Please sign in again.");
        Me = user;
    }

    public void Dispose() => http.Dispose();
}
