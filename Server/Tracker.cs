using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using VRCX.Server.VRChat;
using VRCX.Sync;

namespace VRCX.Server;

internal sealed class Tracker(State state)
{
    internal volatile string Status = "disabled";
    internal readonly ApiGateway Gateway = new(state);
    internal readonly ProfileFeed Profiles = new(state);
    internal readonly PresenceFeed Presence = new(state);
    internal bool RecordingFeed => Status == "connected" && Profiles.Status == "running";
    private const string Session = "tracking.session";

    internal static async Task Login(State state, bool useDevice, CancellationToken ct)
    {
        if (state.Read(Session) != null)
            throw new InvalidDataException("A tracking session is already saved. Check status or run logout before signing in again.");
        using var api = new Api();
        if (useDevice) await LoginWithDevice(api, ct);
        else await LoginPrompt.SignIn(api, ct);
        await SaveLogin(state, api, ct);
        Console.WriteLine("Tracking authorized. Check status in a few seconds.");
    }

    internal static async Task SaveLogin(State state, Api api, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (api.UserId != state.Account || api.Session.Length == 0)
        {
            try { await api.Send("logout", "PUT", ct: ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            throw new InvalidDataException("The signed-in account does not match VRCX_ACCOUNT. No session was saved.");
        }
        state.Save(Session, api.Session, overwrite: false);
    }

    private static async Task LoginWithDevice(Api api, CancellationToken ct)
    {
        var device = await api.StartLogin(ct);
        Console.WriteLine("Sign in to your server account at https://vrchat.com/home/login in a browser first.");
        Console.WriteLine("Scan with your phone camera or copy the entire link into that same signed-in browser.");
        if (!Console.IsOutputRedirected) QrDisplay.Print(device.Link.AbsoluteUri);
        Console.WriteLine(device.Link.AbsoluteUri);
        Console.WriteLine($"Approve only if the code matches {device.Code}. Keep this terminal open.");
        Console.WriteLine("If you reach the Hello page, finish signing in and reopen the complete link in the same browser.");
        var interval = device.Interval;
        while (DateTimeOffset.UtcNow < device.Expires)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            try
            {
                if (await api.CheckLogin(device, ct)) return;
            }
            catch (ApiError ex) when (ex.Status == 429) { interval += 5; }
            catch (HttpRequestException) { Console.WriteLine("Waiting for VRChat to reconnect."); }
        }
        throw new InvalidDataException("Device approval expired. Run login-device again.");
    }

    internal static async Task Logout(State state, CancellationToken ct)
    {
        var cookie = state.Read(Session);
        File.Delete(state.FilePath(Session));
        if (cookie == null) return;
        using var api = new Api();
        try
        {
            await api.Restore(cookie, ct);
            await api.Send("logout", "PUT", ct: ct);
        }
        catch (ApiError ex) when (ex.Status == 401) { }
        catch { throw new InvalidDataException("Local tracking stopped. VRChat could not confirm session revocation."); }
    }

    internal async Task Run(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var cookie = state.Read(Session);
            if (cookie == null)
            {
                Status = "waiting for login";
                await Task.Delay(3000, ct);
                continue;
            }
            try
            {
                using var api = new Api();
                Status = "connecting";
                await api.Restore(cookie, ct);
                if (api.UserId != state.Account) throw new InvalidDataException();
                state.BeginInstanceSession();
                using var attachment = Gateway.Attach(api);
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var stream = Pipeline.Listen(api, connected =>
                {
                    Status = connected ? "connected" : "reconnecting";
                    Gateway.Connected(connected);
                }, connection.Token, raw =>
                {
                    Gateway.Publish(raw);
                    try { Record(raw, DateTime.UtcNow); }
                    catch (SqliteException) { Status = "event write failed"; }
                });
                var profiles = Profiles.Run(api, connection.Token);
                try
                {
                    while (!stream.IsCompleted && !profiles.IsCompleted && state.Read(Session) == cookie)
                    {
                        // The socket may remain quiet after the final disconnect.
                        var now = DateTime.UtcNow;
                        Presence.Flush(now);
                        if (Gateway.HasListeners) Gateway.SetInstanceTimes(InstanceTimers.Read(state, now));
                        await Task.WhenAny(stream, profiles, Task.Delay(3000, ct));
                    }
                }
                finally
                {
                    connection.Cancel();
                    try { await Task.WhenAll(stream, profiles); }
                    catch (OperationCanceledException) when (connection.IsCancellationRequested) { }
                }
                if (!ct.IsCancellationRequested && state.Read(Session) == cookie)
                    Status = "session rejected, run logout then login";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ApiError ex) when (ex.Status == 401) { Status = "expired, run logout then login"; }
            catch (Exception) { Status = "unavailable, retrying"; }
            for (int i = 0; i < 20 && state.Read(Session) == cookie; ++i) await Task.Delay(3000, ct);
        }
    }

    // Only persist the fields used by VRCX. Never log the websocket URL or raw payload.
    internal void Record(string raw, DateTime utc)
    {
        var envelope = JsonNode.Parse(raw);
        var type = envelope.Text("type");
        if (type is not ("friend-online" or "friend-active" or "friend-offline" or "friend-location" or
            "friend-update" or "friend-add" or "friend-delete")) return;
        var content = envelope!["content"];
        if (content is JsonValue) content = JsonNode.Parse(content.ToString());
        if (content is not JsonObject obj) return;
        var user = obj["user"];
        var id = obj.Text("userId");
        if (id.Length == 0) id = user.Text("id");
        if (!ProfileFeed.ValidId(id) || id == state.Account || (user.Text("id") is { Length: > 0 } uid && uid != id)) return;
        var p = DatabaseMerge.Prefix(state.Account);
        using var db = new SqliteConnection(state.Connection);
        db.Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@at", utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
        var display = user.Text("displayName");
        if (display.Length == 0)
        {
            cmd.CommandText = $"SELECT display_name FROM {p}_friend_log_current WHERE user_id=@id";
            display = cmd.ExecuteScalar()?.ToString() ?? id;
        }
        cmd.Parameters.AddWithValue("@name", display);
        var location = obj.Text("location") is { Length: > 0 } place ? place : user.Text("location");
        cmd.Parameters.AddWithValue("@location", location);
        cmd.Parameters.AddWithValue("@world", obj["world"].Text("name"));
        Presence.Observe(cmd, type, location, user.Text("state"));
        InstanceTimers.Observe(state, cmd, utc, type, user as JsonObject,
            obj.ContainsKey("location") ? obj.Text("location") : null);
        if (display != id && type != "friend-delete")
        {
            cmd.CommandText = $"INSERT INTO {p}_friend_log_current(user_id,display_name) VALUES(@id,@name) ON CONFLICT(user_id) DO UPDATE SET display_name=excluded.display_name";
            cmd.ExecuteNonQuery();
        }
        if (type == "friend-delete") Profiles.Remove(cmd, utc);
        else if (user is JsonObject profile)
        {
            Profiles.Observe(cmd, profile, utc);
            // A single event can carry several changes. Preserve fields omitted
            // from partial updates, including a description-only edit.
            if (type is not ("friend-offline" or "friend-add") && profile.Text("status") != "offline" &&
                (profile.Text("status").Length > 0 || profile["statusDescription"] is JsonValue))
            {
                cmd.Parameters.AddWithValue("@status", profile.Text("status"));
                cmd.Parameters.AddWithValue("@desc", profile["statusDescription"] is JsonValue
                    ? profile.Text("statusDescription") : DBNull.Value);
                cmd.CommandText = $"""
                    WITH prior AS (
                        SELECT status,status_description FROM {p}_feed_status
                        WHERE user_id=@id ORDER BY created_at DESC,id DESC LIMIT 1
                    ), change AS (
                        SELECT coalesce(nullif(@status,''),status) current_status,
                               coalesce(@desc,status_description,'') description,
                               coalesce(status,'') old_status,coalesce(status_description,'') old_description
                        FROM (SELECT 1) LEFT JOIN prior
                    )
                    INSERT INTO {p}_feed_status(created_at,user_id,display_name,status,status_description,previous_status,previous_status_description)
                    SELECT @at,@id,@name,current_status,description,old_status,old_description FROM change
                    WHERE current_status IS NOT NULL AND (current_status<>old_status OR description<>old_description)
                    """;
                cmd.ExecuteNonQuery();
            }
        }
        switch (type)
        {
            case "friend-online":
            case "friend-active":
            case "friend-offline":
            case "friend-update":
                tx.Commit();
                return;
            case "friend-location":
                if (location is "" or "traveling" or "offline") { tx.Commit(); return; }
                cmd.CommandText = $"""
                    INSERT INTO {p}_feed_gps(created_at,user_id,display_name,location,world_name,previous_location,time,group_name)
                    SELECT @at,@id,@name,@location,@world,coalesce(previous,''),0,''
                    FROM (SELECT (SELECT location FROM {p}_feed_gps WHERE user_id=@id ORDER BY created_at DESC,id DESC LIMIT 1) previous)
                    WHERE previous IS NOT @location
                    """;
                break;
            default:
                cmd.Parameters.AddWithValue("@type", type == "friend-add" ? "Friend" : "Unfriend");
                if (type == "friend-delete")
                {
                    cmd.CommandText = $"DELETE FROM {p}_friend_log_current WHERE user_id=@id";
                    cmd.ExecuteNonQuery();
                }
                cmd.CommandText = $"""
                    INSERT INTO {p}_friend_log_history(created_at,user_id,display_name,type)
                    SELECT @at,@id,@name,@type
                    WHERE (SELECT type FROM {p}_friend_log_history
                           WHERE user_id=@id AND type IN ('Friend','Unfriend')
                           ORDER BY created_at DESC,id DESC LIMIT 1) IS NOT @type
                    """;
                break;
        }
        cmd.ExecuteNonQuery();
        tx.Commit();
    }
}
