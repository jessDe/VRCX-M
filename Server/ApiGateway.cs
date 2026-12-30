using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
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
    private InstanceTime[]? instances;

    internal bool HasListeners
    {
        get { lock (gate) return online && listeners.Count > 0; }
    }

    private ApiReply TimerFrame(InstanceTime[] people) =>
        new(200, "", Timers: new InstanceSnapshot(state.Account, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), people));

    // The full-account event channel is the only destination for live locations.
    // The clock ticks locally. A new snapshot is needed only on attach or change.
    internal void SetInstanceTimes(InstanceTime[] people)
    {
        lock (gate)
        {
            if (!online || current == null || listeners.Count == 0) return;
            // The account channel must never expose a credential embedded in an
            // upstream field, even when that field looks like a valid tag.
            var secret = current.Session;
            if (secret.Length == 0) return;
            var trusted = current.TrustedCookie?.Value;
            people = people.Where(p => !ApiRelay.Sensitive(p.Location, secret, trusted) &&
                !ApiRelay.Sensitive(p.UserId, secret, trusted)).ToArray();
            if (instances != null && instances.SequenceEqual(people)) return;
            instances = people;
            Broadcast(TimerFrame(people));
        }
    }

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
            if (!online) instances = null;
            Broadcast(new ApiReply(online ? 200 : 503, ""));
        }
    }

    internal void Publish(string raw)
    {
        lock (gate)
        {
            if (!online || listeners.Count == 0 || current == null) return;
            if (ApiRelay.Event(raw, current.Session, current.TrustedCookie?.Value) is { } safe)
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
        var pending = lookups.GetOrAdd(key, _ => new Lazy<Task<ApiReply>>(() => Read(api, call, ct)));
        try { return await pending.Value; }
        finally { lookups.TryRemove(new KeyValuePair<(Api, string), Lazy<Task<ApiReply>>>(key, pending)); }
    }

    // A client refresh can confirm a join missed during an upstream reconnect.
    // Only observe the server's own authenticated friends response, once per GET.
    private async Task<ApiReply> Read(Api api, ApiCall call, CancellationToken ct)
    {
        var requested = DateTime.UtcNow;
        var session = state.InstanceSession;
        var reply = await ApiRelay.Execute(api, call, ct);
        if (reply.Status != 200 || reply.Bytes != null || !Uri.TryCreate(Api.Root, call.Path, out var uri) ||
            uri.IdnHost != Api.Root.IdnHost || uri.AbsolutePath != Api.Root.AbsolutePath + "auth/user/friends")
            return reply;
        lock (gate) if (current != api) return reply;
        try
        {
            if (JsonNode.Parse(reply.Body) is not JsonArray friends) return reply;
            bool offline = System.Web.HttpUtility.ParseQueryString(uri.Query)["offline"] == "true";
            using var db = new SqliteConnection(state.Connection);
            db.Open();
            using var tx = db.BeginTransaction();
            var now = DateTime.UtcNow;
            foreach (var friend in friends.OfType<JsonObject>())
            {
                var id = friend.Text("id");
                if (!ProfileFeed.ValidId(id) || id == state.Account) continue;
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.Parameters.AddWithValue("@id", id);
                InstanceTimers.Observe(state, cmd, now, offline ? "friend-offline" : null, friend, requested: requested);
            }
            if (session == state.InstanceSession) tx.Commit();
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or InvalidOperationException)
        {
            // A timer write failure must not discard a valid friend list.
        }
        return reply;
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
            if (online && instances != null) channel.Writer.TryWrite(TimerFrame(instances));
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
            lock (gate)
            {
                listeners.Remove(channel);
                if (listeners.Count == 0) instances = null;
            }
        }
    }
}
