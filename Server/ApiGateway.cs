using System.Text.Json;
using System.Collections.Concurrent;
using System.Threading.Channels;
using VRCX.Server.VRChat;
using VRCX.Sync;

namespace VRCX.Server;

// The running tracker owns the only signed-in client and upstream pipeline.
// Pairing grants access to VRCX operations, never to the session cookie.
internal sealed class ApiGateway(State state)
{
    private readonly object gate = new();
    private readonly HashSet<Channel<ApiReply>> listeners = [];
    private readonly SemaphoreSlim capacity = new(8);
    private readonly ConcurrentDictionary<(Api, string), Lazy<Task<ApiReply>>> lookups = new();
    private Api? current;
    private bool online;

    private sealed class Attachment(ApiGateway gateway, Api api) : IDisposable
    {
        public void Dispose()
        {
            lock (gateway.gate)
            {
                if (gateway.current != api) return;
                gateway.current = null;
                gateway.Connected(false);
            }
        }
    }

    internal IDisposable Attach(Api api)
    {
        if (api.UserId != state.Account || api.Session.Length == 0) throw new InvalidDataException("Unexpected account.");
        lock (gate)
        {
            if (current != null) throw new InvalidOperationException();
            current = api;
            return new Attachment(this, api);
        }
    }

    internal void Connected(bool value)
    {
        lock (gate)
        {
            online = value && current != null;
            Broadcast(new ApiReply(online ? 200 : 503, ""));
        }
    }

    internal void Publish(string raw)
    {
        lock (gate)
        {
            if (!online || listeners.Count == 0 || current == null) return;
            if (ApiRelay.Event(raw, current.Session) is { } safe)
                Broadcast(new ApiReply(200, safe));
        }
    }

    private void Broadcast(ApiReply frame)
    {
        foreach (var channel in listeners)
            if (!channel.Writer.TryWrite(frame)) channel.Writer.TryComplete();
    }

    internal async Task Serve(string kind, Stream stream, CancellationToken ct)
    {
        if (kind == "events")
        {
            await ServeEvents(stream, ct);
            return;
        }
        if (kind != "api") return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (!ct.IsCancellationRequested)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var request = JsonSerializer.Deserialize(
                await Protocol.Read(stream, Protocol.MaxCall, timeout.Token), SyncJson.Default.ApiCall);
            if (request == null) return;
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            var reply = await Call(request, timeout.Token);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, SyncJson.Default.ApiReply);
            await Protocol.Write(stream, bytes, Protocol.MaxReply, timeout.Token);
        }
    }

    private async Task<ApiReply> Call(ApiCall call, CancellationToken ct)
    {
        await capacity.WaitAsync(ct);
        try
        {
            Api? api;
            lock (gate) api = current;
            if (api == null || api.UserId != state.Account || api.Session.Length == 0)
                return ApiRelay.Error(503, "Sign in on the Docker host with the login command.");
            var reply = await Execute(api, call, ct);
            lock (gate) return api == current ? reply : ApiRelay.Error(503, "The Docker session ended.");
        }
        catch (ApiError ex) { return ApiRelay.Error(ex.Status, "VRChat temporarily declined the request."); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or
            InvalidOperationException or FormatException or ArgumentException or OperationCanceledException)
        {
            return ApiRelay.Error(502, "Docker could not complete the VRChat request.");
        }
        finally { capacity.Release(); }
    }

    // Both apps often ask for the same thumbnail or profile at the same time.
    // Share only the in-flight GET. Never replay a mutation or cache stale data.
    private async Task<ApiReply> Execute(Api api, ApiCall call, CancellationToken ct)
    {
        if (call.Method != "GET" || string.IsNullOrEmpty(call.Path) || call.Body != null)
            return await ApiRelay.Execute(api, call, ct);
        var key = (api, call.Path);
        var pending = lookups.GetOrAdd(key, _ => new Lazy<Task<ApiReply>>(() => ApiRelay.Execute(api, call, ct)));
        try { return await pending.Value; }
        finally { lookups.TryRemove(new KeyValuePair<(Api, string), Lazy<Task<ApiReply>>>(key, pending)); }
    }

    private async Task ServeEvents(Stream stream, CancellationToken ct)
    {
        var channel = Channel.CreateBounded<ApiReply>(new BoundedChannelOptions(128)
        {
            SingleReader = true, AllowSynchronousContinuations = false
        });
        lock (gate)
        {
            listeners.Add(channel);
            channel.Writer.TryWrite(new ApiReply(online ? 200 : 503, ""));
        }
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ApiReply frame;
                using (var read = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    read.CancelAfter(TimeSpan.FromSeconds(15));
                    try { frame = await channel.Reader.ReadAsync(read.Token); }
                    catch (ChannelClosedException) { return; }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        lock (gate) frame = new ApiReply(online ? 200 : 503, "");
                    }
                }
                using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
                write.CancelAfter(TimeSpan.FromSeconds(10));
                await Protocol.Write(stream, JsonSerializer.SerializeToUtf8Bytes(frame, SyncJson.Default.ApiReply),
                    Protocol.MaxEvent, write.Token);
            }
        }
        finally
        {
            lock (gate) listeners.Remove(channel);
        }
    }
}
