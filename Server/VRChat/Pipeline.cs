using System.Net.WebSockets;

namespace VRCX.Server.VRChat;

internal static class Pipeline
{
    // The tracker stores selected events and never logs raw socket messages.
    internal static async Task Listen(Api api, Action<bool> connected, CancellationToken ct,
        Action<string> forward)
    {
        var delay = 5;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var auth = await api.Send("auth", ct: ct).ConfigureAwait(false);
                var token = auth.Text("token");
                if (!auth.Flag("ok") || token.Length == 0) return;
                using var socket = new ClientWebSocket();
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
                socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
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
                            forward.Invoke(System.Text.Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length));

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
