using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using VRCX.Server.VRChat;

namespace VRCX.Server;

internal sealed partial class ProfileFeed
{
    private sealed record Avatar(string Owner, string Name);
    private readonly Dictionary<string, Avatar?> files = new();

    // Only the ID goes to the existing authenticated VRChat API. Never fetch
    // image URLs supplied by a user, and never identify a custom icon as an avatar.
    private async Task<Avatar?> Lookup(Api api, string image, bool explicitAvatar, CancellationToken ct)
    {
        var file = FileId(image);
        if (files.TryGetValue(file, out var cached)) return cached;
        JsonNode data;
        try { data = await api.Send("file/" + Api.Id(file), ct: ct); }
        catch (ApiError ex) when (ex.Status is 400 or 403 or 404)
        {
            // A private file may have no readable metadata. Only an explicit
            // avatar field is sufficient evidence without a file response.
            return explicitAvatar ? new("", "") : null;
        }
        if (data is not JsonObject obj) return null;
        var owner = obj.Text("ownerId");
        var name = Regex.Match(obj.Text("name"), @"Avatar - (.*) - Image -", RegexOptions.IgnoreCase).Groups[1].Value;
        var icon = obj["tags"] is JsonArray tags && tags.Any(x => x?.ToString() == "icon");
        Avatar? info = !icon && ValidId(owner) ? new(owner, AvatarName(name)) : null;
        if (files.Count >= 2048) files.Clear();
        files[file] = info;
        return info;
    }

    // Keep avatar names consistent with the desktop client's replaceBioSymbols.
    private static string AvatarName(string raw)
    {
        const string symbols = "＠＃＄％＆＝＋⁄＼˸‚？ǃ＂≺≻․＾｛｝［］（）｜∗";
        const string ascii = "@#$%&=+/\\:,?!\"<>.^{}[]()|*";
        for (var i = 0; i < symbols.Length; ++i) raw = raw.Replace(symbols[i], ascii[i]);
        return Regex.Replace(raw, " +", " ").TrimEnd();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(state.Connection);
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    internal async Task<bool> NextAvatar(Api api, CancellationToken ct)
    {
        long seq;
        string image;
        bool initial, explicitAvatar;
        using (var db = Open())
        using (var cmd = db.CreateCommand())
        {
            // Validate the initial image only if there is a later one to compare.
            // A large friend list should not produce hundreds of file requests at login.
            cmd.CommandText = """
                SELECT seq,image,initial,explicit_avatar FROM tracker_avatars a
                WHERE initial=0 OR EXISTS (SELECT 1 FROM tracker_avatars b WHERE b.user_id=a.user_id AND b.seq>a.seq)
                ORDER BY seq LIMIT 1
                """;
            using var row = cmd.ExecuteReader();
            if (!row.Read()) return false;
            seq = row.GetInt64(0);
            image = row.GetString(1);
            initial = row.GetBoolean(2);
            explicitAvatar = row.GetBoolean(3);
        }

        var info = initial && explicitAvatar ? null : await Lookup(api, image, explicitAvatar, ct);
        ct.ThrowIfCancellationRequested();
        using var target = Open();
        using var tx = target.BeginTransaction();
        using var write = target.CreateCommand();
        write.Transaction = tx;
        write.Parameters.AddWithValue("@seq", seq);
        if (info != null || (initial && explicitAvatar))
        {
            // Re-read the exact queued row inside the transaction. An unfriend
            // during the request cancels it, even if they were added again.
            write.Parameters.AddWithValue("@owner", info?.Owner ?? "");
            write.Parameters.AddWithValue("@avatar", info?.Name ?? "");
            write.CommandText = $"""
                INSERT INTO {prefix}_feed_avatar(created_at,user_id,display_name,owner_id,avatar_name,
                    current_avatar_image_url,current_avatar_thumbnail_image_url,
                    previous_current_avatar_image_url,previous_current_avatar_thumbnail_image_url)
                SELECT a.created_at,a.user_id,a.display_name,@owner,@avatar,
                       a.image,a.thumbnail,coalesce(p.image,''),coalesce(p.thumbnail,'')
                FROM tracker_avatars a JOIN tracker_profiles p USING(user_id)
                WHERE a.seq=@seq AND a.initial=0 AND p.image IS NOT a.image;
                UPDATE tracker_profiles SET (image,thumbnail)=
                    (SELECT image,thumbnail FROM tracker_avatars WHERE seq=@seq)
                    WHERE user_id=(SELECT user_id FROM tracker_avatars WHERE seq=@seq);
                """;
            write.ExecuteNonQuery();
        }
        write.CommandText = "DELETE FROM tracker_avatars WHERE seq=@seq";
        write.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal void SnapshotPage(JsonArray users, DateTime requested, DateTime utc, bool publicProfile = false,
        bool offline = false, string? expectedSession = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (var user in users.OfType<JsonObject>())
        {
            var id = user.Text("id");
            if (!ValidId(id) || id == state.Account) continue;
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@at", utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("@name", user.Text("displayName") is { Length: > 0 } name ? name : id);
            if (!publicProfile)
                InstanceTimers.Observe(state, cmd, utc, offline ? "friend-offline" : null, user, requested: requested);
            Observe(cmd, user, utc, requested, publicProfile);
        }
        if (expectedSession == null || expectedSession == state.InstanceSession) tx.Commit();
    }

    internal async Task<bool> NextProfile(Api api, CancellationToken ct)
    {
        string id;
        var requested = DateTime.UtcNow;
        using (var db = Open())
        using (var cmd = db.CreateCommand())
        {
            cmd.Parameters.AddWithValue("@session", session);
            cmd.Parameters.AddWithValue("@now", requested.Ticks);
            cmd.CommandText = """
                SELECT user_id FROM tracker_profiles WHERE session=@session AND refresh<=@now
                ORDER BY refresh LIMIT 1
                """;
            if (cmd.ExecuteScalar() is not string user) return false;
            id = user;
            // Do not repeatedly hit a private or unavailable profile on each tick.
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@retry", requested.AddMinutes(30).Ticks);
            cmd.CommandText = "UPDATE tracker_profiles SET refresh=@retry WHERE user_id=@id";
            cmd.ExecuteNonQuery();
        }
        try
        {
            var profile = await api.Send("profile/" + Api.Id(id), ct: ct);
            if (profile is JsonObject user && user.Text("id") == id)
                SnapshotPage(new JsonArray(user), requested, DateTime.UtcNow, true);
        }
        catch (ApiError ex) when (ex.Status is 403 or 404) { }
        return true;
    }

    internal async Task<int> FriendsPage(Api api, bool offline, int offset, CancellationToken ct)
    {
        var requested = DateTime.UtcNow;
        var path = $"auth/user/friends?n=50&offset={offset}&offline={(offline ? "true" : "false")}";
        if (await api.Send(path, ct: ct) is not JsonArray list) throw new InvalidDataException();
        SnapshotPage(list, requested, DateTime.UtcNow, offline: offline);
        return list.Count;
    }

    internal async Task Run(Api api, CancellationToken ct)
    {
        files.Clear();
        var offline = false;
        int offset = 0, tick = 0;
        var nextList = DateTime.MinValue;
        Status = "starting";
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var delay = 2;
                try
                {
                    // One paced HTTP worker. Alternate metadata with list pages and
                    // daily profile refreshes so a busy queue cannot starve the others.
                    tick++;
                    var avatarDone = tick % 2 == 0 && await NextAvatar(api, ct);
                    if (!avatarDone && DateTime.UtcNow >= nextList)
                    {
                        // Only refresh profiles observed in the current friend list
                        // or in live friend events, never the PC's cached directory.
                        if (!offline && offset == 0) session = Guid.NewGuid().ToString("N");
                        var count = await FriendsPage(api, offline, offset, ct);
                        offset += count;
                        if (count < 50 || offset > 7500)
                        {
                            offset = 0;
                            if (offline) nextList = DateTime.UtcNow.AddHours(6);
                            offline = !offline;
                        }
                    }
                    else if (!avatarDone && !await NextProfile(api, ct) && tick % 2 != 0)
                        await NextAvatar(api, ct);
                    Status = "running";
                }
                catch (ApiError ex) when (ex.Status == 429) { Status = "rate limited, retrying"; delay = 60; }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    Status = "lookup failed, retrying";
                    delay = 15;
                }
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            }
        }
        finally { Status = "stopped"; }
    }
}
