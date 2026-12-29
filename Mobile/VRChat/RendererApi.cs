using System.Text.Json.Nodes;

namespace VRCX.Mobile.VRChat;

internal static class RendererApi
{
    private const string Prefix = "https://api.vrchat.cloud/api/1/";

    // A renderer never receives the session cookie or chooses where it is sent.
    internal static async Task<JsonObject> Request(Api api, JsonObject options, CancellationToken ct)
    {
        var url = options.Text("url");
        var method = options.Text("method");
        if (!url.StartsWith(Prefix, StringComparison.Ordinal) || method is not ("GET" or "POST" or "PUT" or "DELETE" or "PATCH")
            || options.Flag("uploadImage") || options.Flag("uploadFilePUT") || options.Flag("uploadImageLegacy"))
            return Error(403, "This request is unavailable on mobile.");
        var path = url[Prefix.Length..];
        var endpoint = path.Split('?')[0];
        if (endpoint.Length == 0 || endpoint.Contains("..") || endpoint.IndexOfAny(['%', '#', '\\']) >= 0 ||
            endpoint.Split('/')[0].Contains(':') ||
            endpoint.StartsWith('/') || endpoint.Equals("logout", StringComparison.OrdinalIgnoreCase) ||
            (endpoint.StartsWith("auth", StringComparison.OrdinalIgnoreCase) &&
             !endpoint.StartsWith("auth/user/", StringComparison.Ordinal) &&
             !(endpoint is "auth/user" or "auth/permissions" && method == "GET")))
            return Error(403, "Use the mobile sign-in screen for authentication.");

        var body = options.Text("body");
        try
        {
            var data = await api.Send(path, method, body.Length == 0 ? null : JsonNode.Parse(body)?.AsObject(), ct);
            if (endpoint == "auth/user" && data.Text("id") != api.UserId)
                throw new ApiError(401, "Session changed. Sign in again.");
            return new JsonObject { ["Item1"] = 200, ["Item2"] = data.ToJsonString() };
        }
        // The mobile boot sequence retries these reads in place. Tearing down
        // the view on every failure could restart the same boot indefinitely.
        catch (ApiError ex) when (ex.Status != 401 ||
            api.Server != null && method == "GET" && endpoint is ("config" or "auth/user/friends")
                && options.Flag("dockerStartup"))
        {
            return Error(ex.Status, ex.Message);
        }
    }

    private static JsonObject Error(int status, string message)
    {
        var error = new JsonObject { ["error"] = new JsonObject { ["status_code"] = status, ["message"] = message } };
        return new JsonObject { ["Item1"] = status, ["Item2"] = error.ToJsonString() };
    }
}
