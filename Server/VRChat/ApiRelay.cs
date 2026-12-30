using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using VRCX.Sync;

namespace VRCX.Server.VRChat;

// Only paired clients reach this adapter. Never accept arbitrary upstream origins,
// client-supplied cookies/headers or requests to issue or revoke login credentials.
internal static class ApiRelay
{
    private static readonly HttpClient Media = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 12 * 1024 * 1024 };

    internal static ApiReply Error(int status, string message) =>
        new(status, JsonSerializer.Serialize(new { error = new { message, status_code = status } }), "application/json");

    private static bool Https(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    private static bool MediaUri(Uri uri) => Https(uri) &&
        uri.IdnHost is "files.vrchat.cloud" or "assets.vrchat.com" or "d348imysud55la.cloudfront.net";

    private static string? MediaFormat(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8 && data[0] == 137 && data[1..].StartsWith("PNG\r\n\x1a\n"u8)) return "image/png";
        if (data.Length >= 3 && data[0] == 255 && data[1] == 216 && data[2] == 255) return "image/jpeg";
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) return "image/gif";
        if (data.StartsWith("RIFF"u8) && data.Length >= 12 && data.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        if (data.Length >= 12 && (data[4..].StartsWith("ftypavif"u8) || data[4..].StartsWith("ftypavis"u8))) return "image/avif";
        if (data.StartsWith("OggS"u8)) return "audio/ogg";
        return null;
    }

    // The legacy image workflow issues a short-lived URL for a specific file
    // and signature. Keep that URL on the server and let the client use it once.
    private sealed record Upload(Uri Target, string Mime, long Until);
    private static readonly ConditionalWeakTable<Api, Dictionary<string, Upload>> Uploads = new();

    private static bool PrepareUpload(Api api, string kind, JsonObject result)
    {
        if (!Uri.TryCreate(result.Text("url"), UriKind.Absolute, out var url) || !Https(url) ||
            !url.IdnHost.EndsWith(".amazonaws.com", StringComparison.Ordinal) || url.Query.Length == 0) return false;
        var pending = Uploads.GetOrCreateValue(api);
        lock (pending)
        {
            foreach (var key in pending.Where(x => x.Value.Until <= Environment.TickCount64).Select(x => x.Key).ToList())
                pending.Remove(key);
            if (pending.Count >= 24) return false;
            var path = "vrcx-upload/" + Guid.NewGuid().ToString("N");
            pending.Add(path, new(url, kind == "file" ? "image/png" : "application/x-rsync-signature",
                Environment.TickCount64 + 120000));
            result["url"] = new Uri(Api.Root, path).AbsoluteUri;
            return true;
        }
    }

    private static async Task<ApiReply> UploadFile(Api api, string path, ApiCall call, CancellationToken ct)
    {
        var pending = Uploads.GetOrCreateValue(api);
        Upload? upload;
        lock (pending)
        {
            if (!pending.Remove(path, out upload) || upload.Until <= Environment.TickCount64 ||
                call.Method != "PUT" || call.ContentType != upload.Mime || string.IsNullOrEmpty(call.Body))
                return Error(403, "Start a new file upload.");
        }
        var bytes = Convert.FromBase64String(call.Body);
        if (bytes.Length > 10 * 1024 * 1024) return Error(413, "Upload exceeds 10 MiB.");
        using var request = new HttpRequestMessage(HttpMethod.Put, upload.Target) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(upload.Mime);
        // S3 Content-MD5 is the checksum required by this upload protocol.
        request.Content.Headers.ContentMD5 = MD5.HashData(bytes);
        using var response = await Media.SendAsync(request, ct);
        return response.IsSuccessStatusCode ? new(200, "") : Error(502, "VRChat file upload failed.");
    }

    private static bool Allowed(string path, string method, string account)
    {
        var segments = path.TrimEnd('/').Split('/');
        if (segments.Any(s => s.Length == 0 || s is "." or ".." || s.Contains('\\') || s.Contains('%') ||
            s.Contains('/') || s.Any(char.IsControl))) return false;
        var read = method == "GET";
        if (segments[0] == "auth")
        {
            if (segments.Length == 2) return read && segments[1] is "user" or "permissions";
            return segments.Length >= 3 && segments[1] == "user" && segments[2] is
                "friends" or "notifications" or "playermoderations" or "unplayermoderate" or
                "avatarmoderations" or "favoritelimits" or "accountStanding";
        }
        if (segments[0] == "users")
        {
            if (segments.Length == 1) return read;
            if (segments.Length == 2) return read || (segments[1] == account && method == "PUT");
            return segments[2] is "addTags" or "removeTags" or "badges" or "boop" or "feedback" or
                "clientConfig" or "groups" or "instances" or "mutuals" || segments.Length >= 4 && segments[3] == "persist";
        }
        if (segments[0] == "user")
            return segments.Length >= 3 && (segments[2] is "friendRequest" or "friendStatus" or "inventory" ||
                read && segments[2] == "economy");
        if (segments[0] is "config" or "economy" or "image" or "infoPush" or "listing" or "visits")
            return read;
        return segments[0] is "analysis" or "avatarStyles" or "avatars" or "calendar" or "cosmetics" or
            "favorite" or "favorites" or "file" or "files" or "groups" or "instanceCategories" or
            "instanceOptions" or "instanceVibes" or "instances" or "inventory" or "invite" or "message" or
            "moderationReports" or "notifications" or "prints" or "profile" or "props" or "requestInvite" or
            "reward" or "userNotes" or "worlds";
    }

    private static bool Secret(string key) => key.ToLowerInvariant() is "auth" or "authtoken" or "token"
        or "password" or "currentpassword" or "newpassword" or "twofactorauth" or "accesstoken" or
        "refreshtoken" or "sessioncookie" or "cookie" or "authorization";

    private static void Strip(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(x => x.Key).Where(Secret).ToArray()) obj.Remove(key);
            foreach (var child in obj) Strip(child.Value);
        }
        else if (node is JsonArray array)
            foreach (var value in array) Strip(value);
    }

    internal static bool Sensitive(string text, string session, string? trusted) =>
        session.Length == 0 || text.Contains(session, StringComparison.Ordinal) ||
        (trusted != null && text.Contains(trusted, StringComparison.Ordinal));

    private static bool Sensitive(byte[] bytes, string session, string? trusted) =>
        session.Length == 0 || bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(session)) >= 0 ||
        (trusted != null && bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(trusted)) >= 0);

    internal static string? Event(string raw, string session, string? trusted = null)
    {
        if (raw.Length > 512 * 1024 || Sensitive(raw, session, trusted)) return null;
        try
        {
            var envelope = JsonNode.Parse(raw);
            if (envelope.Text("type") is not ("notification" or "notification-v2" or "notification-v2-delete" or
                "notification-v2-update" or "see-notification" or "hide-notification" or "response-notification" or
                "friend-add" or "friend-delete" or "friend-online" or "friend-active" or "friend-offline" or
                "friend-update" or "friend-location" or "user-update" or "user-location" or "group-joined" or
                "group-left" or "group-role-updated" or "group-member-updated" or "instance-queue-joined" or
                "instance-queue-position" or "instance-queue-ready" or "instance-queue-left" or "content-refresh" or
                "instance-closed" or "economy-update")) return null;
            if (envelope!["content"] is JsonValue content && content.TryGetValue<string>(out var text) &&
                text.TrimStart().StartsWith('{'))
            {
                var body = JsonNode.Parse(text);
                Strip(body);
                envelope["content"] = body?.ToJsonString();
            }
            Strip(envelope);
            var safe = envelope.ToJsonString();
            return Sensitive(safe, session, trusted) ? null : safe;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { return null; }
    }

    internal static async Task<ApiReply> Execute(Api api, ApiCall call, CancellationToken ct,
        MediaCache? cache = null, HttpClient? downloads = null)
    {
        var denied = Error(403, "This operation is unavailable through Docker.");
        if (call.Method is not ("GET" or "POST" or "PUT" or "DELETE" or "PATCH") ||
            string.IsNullOrWhiteSpace(call.Path) || call.Path.Length > 8192 ||
            call.Path.Contains('\\') || call.Path.Any(char.IsControl) ||
            !Uri.TryCreate(Api.Root, call.Path, out var uri) || !Https(uri)) return denied;
        var media = MediaUri(uri);
        var statusPage = uri.IdnHost == "status.vrchat.com" && uri.PathAndQuery is
            "/api/v2/status.json" or "/api/v2/summary.json";
        if ((media || statusPage) && call.Method != "GET") return denied;
        var path = "";
        if (!media && !statusPage)
        {
            if (uri.IdnHost != Api.Root.Host || !uri.AbsolutePath.StartsWith(Api.Root.AbsolutePath, StringComparison.Ordinal))
                return denied;
            var raw = uri.AbsolutePath[Api.Root.AbsolutePath.Length..];
            if (raw.Contains("%2f", StringComparison.OrdinalIgnoreCase)) return denied;
            path = Uri.UnescapeDataString(raw);
            if (path.StartsWith("vrcx-upload/", StringComparison.Ordinal))
                return await UploadFile(api, path, call, ct);
            if (!Allowed(path, call.Method, api.UserId)) return denied;
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            if (query.AllKeys.Any(key => key != null && Secret(key))) return denied;
        }

        // Check the route and session before reading local bytes. Key a CDN
        // redirect by the original, versioned VRChat URL, never by its target.
        var source = uri;
        if (call.Method != "GET" || call.Body != null ||
            !(media || path.StartsWith("file/", StringComparison.Ordinal) || path.StartsWith("image/", StringComparison.Ordinal)))
            cache = null;
        if (cache?.Read(source) is { } cached && MediaFormat(cached) is { } format)
        {
            if (Sensitive(cached, api.Session, api.TrustedCookie?.Value))
                return Error(502, "VRChat returned an invalid session response.");
            return new(200, "", format, cached);
        }

        for (var hop = 0; hop <= 3; hop++)
        {
            using var request = new HttpRequestMessage(new HttpMethod(call.Method), uri);
            if (media || statusPage) request.Headers.UserAgent.ParseAdd(Api.Agent);
            if (call.Method != "GET" && !string.IsNullOrEmpty(call.Body))
            {
                if (call.ContentType?.StartsWith("multipart/form-data;", StringComparison.OrdinalIgnoreCase) == true)
                {
                    if (path.Split('/') is not (["file", "image"] or ["prints"] or ["invite" or "requestInvite", _, "photo"]
                        or ["invite", _, "response", "photo"] or ["groups", _, "nameplate", "image"]) || call.Method != "POST" ||
                        !MediaTypeHeaderValue.TryParse(call.ContentType, out var type) ||
                        !type.Parameters.Any(p => p.Name.Equals("boundary", StringComparison.OrdinalIgnoreCase))) return denied;
                    var bytes = Convert.FromBase64String(call.Body);
                    if (bytes.Length > 10 * 1024 * 1024) return Error(413, "Upload exceeds 10 MiB.");
                    request.Content = new ByteArrayContent(bytes);
                    request.Content.Headers.ContentType = type;
                }
                else
                {
                    if (call.Body.Length > 2 * 1024 * 1024) return Error(413, "Request too large.");
                    var json = JsonNode.Parse(call.Body);
                    if (json is JsonObject obj && obj.Any(kv => Secret(kv.Key) ||
                        kv.Key.Equals("email", StringComparison.OrdinalIgnoreCase))) return denied;
                    request.Content = new StringContent(call.Body, Encoding.UTF8, "application/json");
                }
            }

            var session = api.Session;
            var trusted = api.TrustedCookie?.Value;
            using var response = media || statusPage
                ? await (downloads ?? Media).SendAsync(request, ct)
                : await api.SendAuthenticated(request, ct);
            var status = (int)response.StatusCode;
            if (!media && !statusPage && status == 401)
                return Error(503, "Docker is checking the VRChat session. Try again shortly.");
            if (status is >= 300 and < 400)
            {
                // A verified API file may redirect to a CDN. Never forward cookies or
                // redirect a write, and validate every hop before opening the connection.
                if (call.Method != "GET" || response.Headers.Location is not { } target ||
                    !Uri.TryCreate(uri, target, out var next) || !MediaUri(next)) return denied;
                if (response.Headers.CacheControl is { NoStore: true } or { NoCache: true }) cache = null;
                uri = next;
                media = true;
                continue;
            }
            var mime = response.Content.Headers.ContentType?.MediaType;
            // An API response may rotate a cookie and echo either value.
            var current = api.Session;
            var device = api.TrustedCookie?.Value;
            var changed = session != current || trusted != device;
            if (response.IsSuccessStatusCode && (media || mime?.StartsWith("image/") == true ||
                mime is "application/octet-stream" or "audio/ogg"))
            {
                if (mime is "text/html" or "image/svg+xml") return denied;
                var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                if (Sensitive(bytes, session, trusted) || (changed && Sensitive(bytes, current, device)))
                    return Error(502, "VRChat returned an invalid session response.");
                var detected = MediaFormat(bytes);
                if (detected != null) cache?.Store(source, bytes, response);
                return new(status, "", detected ?? mime ?? "application/octet-stream", bytes);
            }
            var data = await response.Content.ReadAsStringAsync(ct);
            if (data.Length == 0) return new(status, "", mime);
            if (Sensitive(data, session, trusted) || (changed && Sensitive(data, current, device)))
                return Error(502, "VRChat returned an invalid session response.");
            if (!response.IsSuccessStatusCode && mime != "application/json")
                return Error(status, "VRChat declined the request.");
            if (data.TrimStart().StartsWith('<')) return Error(502, "Unexpected response from VRChat.");
            if (data.TrimStart().StartsWith('{') || data.TrimStart().StartsWith('['))
            {
                var result = JsonNode.Parse(data);
                if (response.IsSuccessStatusCode && path.Split('/') is ["file", _, _, "file" or "signature", "start"] parts &&
                    (result is not JsonObject target || !PrepareUpload(api, parts[3], target))) return denied;
                if (path.TrimEnd('/') == "auth/user" && status == 200 &&
                    (result.Text("id") != api.UserId || result?["requiresTwoFactorAuth"] is JsonArray { Count: > 0 }))
                {
                    api.RequestSessionCheck();
                    return Error(503, "Check the VRChat login on the Docker host.");
                }
                Strip(result);
                data = result!.ToJsonString();
                if (Sensitive(data, session, trusted) || (changed && Sensitive(data, current, device)))
                    return Error(502, "VRChat returned an invalid session response.");
            }
            return new(status, data, mime);
        }
        return denied;
    }
}
