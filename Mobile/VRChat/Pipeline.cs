using System.Net.WebSockets;
using System.Text.Json.Nodes;
using VRCX.Sync;

namespace VRCX.Mobile.VRChat;

internal record FeedEvent(string Type, string UserId, string Name, string Message, string Time)
{
    internal static FeedEvent? Parse(ReadOnlySpan<byte> bytes)
    {
        var message = JsonNode.Parse(bytes);
        var type = message.Text("type");
        if (type is not ("friend-online" or "friend-offline" or "friend-active" or "friend-location" or
            "friend-update" or "friend-add" or "friend-delete" or "notification" or "notification-v2")) return null;
        var content = message!["content"];
        var data = content is JsonValue ? JsonNode.Parse(content.ToString()) : content;
        if (data is not JsonObject obj) return null;
        var user = obj["user"];
        var id = obj.First("userId", "senderUserId");
        var name = user.Text("displayName");
        var detail = type switch
        {
            "friend-online" => "Came online",
            "friend-active" => "Opened VRChat",
            "friend-offline" => "Went offline",
            "friend-add" => "Became friends",
            "friend-delete" => "Friendship ended",
            "friend-update" => Fields.Join("Profile updated", user.Text("statusDescription")),
            "friend-location" => Fields.Join("Changed world", obj["world"].Text("name")),
            _ => obj.First("title", "message", "type")
        };
        return new(type, id.Length > 0 ? id : user.Text("id"), name.Length > 0 ? name :
            obj.First("senderUsername", "displayName"), detail, DateTime.Now.ToShortTimeString());
    }
}

internal static class Pipeline
{
    // One foreground connection. Events are never written to logs or the sync database.
    internal static async Task Listen(Api api, Action<FeedEvent> receive, Action<bool> connected, CancellationToken ct,
        Action<string>? forward = null, Action<InstanceSnapshot>? timers = null)
    {
        if (api.Server is { } server)
        {
            await server.ListenAsync(connected, raw =>
            {
                forward?.Invoke(raw);
                try
                {
                    if (FeedEvent.Parse(System.Text.Encoding.UTF8.GetBytes(raw)) is { } item) receive(item);
                }
                catch (System.Text.Json.JsonException) { }
            }, ct, timers);
            return;
        }
        var delay = 5;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var auth = await api.Send("auth", ct: ct).ConfigureAwait(false);
                var token = auth.Text("token");
                if (!auth.Flag("ok") || token.Length == 0) return;
                using var socket = new ClientWebSocket();
                socket.Options.SetRequestHeader("User-Agent", Api.Agent);
                await socket.ConnectAsync(new Uri("wss://pipeline.vrchat.cloud/?auth=" + Uri.EscapeDataString(token)), ct)
                    .ConfigureAwait(false);
                connected(true);
                delay = 5;
                var buffer = new byte[16384];
                using var stream = new MemoryStream();
                while (socket.State == WebSocketState.Open)
                {
                    var part = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                    if (part.MessageType == WebSocketMessageType.Close) break;
                    if (stream.Length + part.Count > 1024 * 1024) break;
                    stream.Write(buffer, 0, part.Count);
                    if (!part.EndOfMessage) continue;
                    try
                    {
                        if (part.MessageType == WebSocketMessageType.Text)
                            forward?.Invoke(System.Text.Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length));
                        if (FeedEvent.Parse(stream.GetBuffer().AsSpan(0, (int)stream.Length)) is { } item) receive(item);
                    }
                    catch (System.Text.Json.JsonException) { }
                    stream.SetLength(0);
                }
            }
            catch (ApiError ex) when (ex.Status == 401) { return; }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            finally { connected(false); }
            await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
            delay = Math.Min(120, delay * 2);
        }
    }
}
