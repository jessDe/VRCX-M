using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using VRCX.Server.VRChat;
using VRCX.Sync;

namespace VRCX.Server;

internal sealed class Tracker(State state)
{
    internal volatile string Status = "disabled";
    internal readonly ApiGateway Gateway = new(state);
    internal ProfileFeed Profiles => Gateway.Profiles;
    internal readonly PresenceFeed Presence = new(state);
    internal bool RecordingFeed => Status == "connected" && Profiles.Status == "running";
    private readonly SessionStore sessions = new(state);
    internal Func<Api> CreateApi { get; init; } = () => new Api();
    internal volatile string RenewalStatus = "off";

    internal static async Task Login(State state, bool useDevice, CancellationToken ct, bool remember = false)
    {
        var saved = new SessionStore(state).Read();
        if (saved is { Paused: false } && !(remember && saved.Remembered == null))
            throw new InvalidDataException("A tracking session is already saved. Check status or run logout before signing in again.");
        using var api = new Api();
        Credentials? credentials = null;
        if (useDevice) await LoginWithDevice(api, ct);
        else credentials = await LoginPrompt.SignIn(api, remember, ct);
        await SaveLogin(state, api, ct, credentials, saved);
        Console.WriteLine("Tracking authorized. Check status in a few seconds.");
        if (remember)
            Console.WriteLine(api.TrustedCookie != null ? "2FA cookie: saved." :
                "2FA cookie: not saved. VRChat may ask for a new code at the next sign-in.");
    }

    internal static async Task SaveLogin(State state, Api api, CancellationToken ct,
        Credentials? credentials = null, SavedSession? expected = null)
    {
        ct.ThrowIfCancellationRequested();
        if (api.UserId != state.Account || api.AuthCookie is not { } auth)
        {
            await Revoke(api, ct);
            throw new InvalidDataException("The signed-in account does not match VRCX_ACCOUNT. No session was saved.");
        }
        var store = new SessionStore(state);
        var session = new SavedSession(auth, credentials == null ? null : api.TrustedCookie,
            credentials == null ? null : store.Protect(credentials));
        if (!store.CompleteLogin(expected, session))
        {
            await Revoke(api, ct);
            throw new InvalidDataException("The saved login changed or was removed during sign-in. Run status before trying again.");
        }
    }

    internal static async Task Revoke(Api api, CancellationToken ct)
    {
        try { await api.Send("logout", "PUT", ct: ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { }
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
        var saved = new SessionStore(state).Remove();
        if (saved == null) return;
        using var api = new Api();
        try
        {
            await api.Restore(saved.Auth, ct);
            await api.Send("logout", "PUT", ct: ct);
        }
        catch (ApiError ex) when (ex.Status == 401) { }
        catch { throw new InvalidDataException("Local tracking stopped. VRChat could not confirm session revocation."); }
    }

    internal async Task Run(CancellationToken ct)
    {
        var recovery = new SessionRecovery(state, sessions);
        SavedSession? pending = null;
        var retry = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            SavedSession? saved;
            try
            {
                saved = sessions.Read();
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or IOException)
            {
                Status = "cannot read saved session, check volume and login";
                await Task.Delay(3000, ct);
                continue;
            }
            RenewalStatus = saved?.Remembered == null ? "off"
                : saved.Trusted is { Expired: true } ? "device verification expired" : "enabled";
            if (saved == null || saved.Paused)
            {
                Status = saved?.Phase switch
                {
                    LoginState.Verification => "new verification required, run login --remember",
                    LoginState.Credentials => "check credentials, run login --remember",
                    LoginState.WrongAccount => "account mismatch, check VRCX_ACCOUNT and run login",
                    LoginState.Expired => "expired, run login or login --remember",
                    _ => "waiting for login"
                };
                await Task.Delay(3000, ct);
                continue;
            }
            if (saved == pending && DateTimeOffset.UtcNow < retry)
            {
                await Task.Delay(3000, ct);
                continue;
            }
            if (saved.Phase == LoginState.Renew && saved.RetryAt > DateTimeOffset.UtcNow)
            {
                Status = $"automatic sign-in pending, retry after {saved.RetryAt:u}";
                await Task.Delay(3000, ct);
                continue;
            }

            using var api = CreateApi();
            try
            {
                if (saved.Phase == LoginState.Renew)
                {
                    Status = "renewing session";
                    await recovery.Renew(api, saved, ct);
                    continue;
                }
                Status = "connecting";
                saved = await recovery.Check(api, saved, true, ct);
                if (saved == null || sessions.Read() != saved) continue;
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
                    var nextCheck = DateTime.UtcNow.AddMinutes(15);
                    var earliest = DateTime.MinValue;
                    while (sessions.Read() == saved)
                    {
                        var now = DateTime.UtcNow;
                        if (ct.IsCancellationRequested)
                        {
                            recovery.SaveCookies(api, saved);
                            break;
                        }
                        if (api.Session.Length == 0 || now >= nextCheck || (now >= earliest && api.TakeSessionCheck()))
                        {
                            saved = await recovery.Check(api, saved, false, ct);
                            nextCheck = now.AddMinutes(15);
                            earliest = now.AddSeconds(30);
                        }
                        else saved = recovery.SaveCookies(api, saved);
                        if (saved == null || stream.IsCompleted || profiles.IsCompleted) break;
                        // The socket may remain quiet after the final disconnect.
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
                if (saved == null || ct.IsCancellationRequested || sessions.Read() != saved) continue;
                Status = "reconnecting";
                retry = DateTimeOffset.UtcNow.AddSeconds(30);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception)
            {
                Status = "unavailable, retrying";
                retry = DateTimeOffset.UtcNow.AddMinutes(1);
            }
            pending = saved;
            if (api.RetryAfter > retry) retry = api.RetryAfter;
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
        if (user != null && user is not JsonObject) return;
        // A re-add can carry only userId. Clear the prior removal marker so
        // the next live profile establishes a fresh baseline without a poll.
        if (type == "friend-add" && user == null) user = new JsonObject();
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
        var display = user?["displayName"] is JsonValue value && value.TryGetValue<string>(out var label) &&
            !string.IsNullOrWhiteSpace(label) ? label : "";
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
        if (type == "friend-delete") Profiles.Remove(cmd, utc);
        else if (user is JsonObject profile)
        {
            Profiles.Observe(cmd, profile, utc, added: type == "friend-add");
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
