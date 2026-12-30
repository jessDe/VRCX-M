using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using VRCX.Server.VRChat;
using VRCX.Sync;

namespace VRCX.Server;

// Keep first observation times separate from Feed history. A synced GPS row
// can belong to a previous visit, or come from a client with a different clock.
internal static class InstanceTimers
{
    // The existing friend-list refresh runs every six hours. Allow one missed
    // refresh, but never carry an old observation across an extended outage.
    private static readonly long Lifetime = TimeSpan.FromHours(12).Ticks;

    private static bool Visible(string? tag) => tag is { Length: <= 1024 } &&
        Regex.IsMatch(tag, @"\Awrld_[A-Za-z0-9_-]+:[A-Za-z0-9_-]+(?:~[A-Za-z0-9_-]+(?:\([A-Za-z0-9_-]+\))?)*\z");

    // The caller has validated @id and holds the event or friend-page transaction.
    internal static void Observe(State state, SqliteCommand cmd, DateTime utc, string? type,
        JsonObject? user, string? location = null, DateTime? requested = null)
    {
        if (location == null && user?.ContainsKey("location") == true) location = user.Text("location");
        var removed = type == "friend-delete" ||
            user?["isFriend"] is JsonValue flag && flag.TryGetValue<bool>(out var friend) && !friend;
        var pause = type is "friend-offline" or "friend-active" ||
            user.Text("state") is "offline" or "active" ||
            location is "offline" or "offline:offline" or "traveling" or "traveling:traveling";
        // Partial profile updates omit the location. Never infer an arrival from
        // a traveling destination, online status, or a cached public profile.
        if (!removed && !pause && location == null && type != "friend-add") return;

        var now = new DateTimeOffset(utc).ToUnixTimeMilliseconds();
        var visible = !removed && !pause && Visible(location);
        var tag = visible ? location! : "";
        var since = visible ? now : 0L;
        var until = 0L;
        cmd.CommandText = "SELECT location,since,observed,pending_until,removed FROM tracker_instances WHERE user_id=@id";
        using (var row = cmd.ExecuteReader())
        {
            if (row.Read())
            {
                var previous = row.GetInt64(2);
                // A page requested before an event must not resurrect a prior
                // location. Unfriend tombstones also block delayed socket edits.
                if (previous > utc.Ticks || requested.HasValue && previous >= requested.Value.Ticks) return;
                if (row.GetBoolean(4) && !removed && type != "friend-add" && !requested.HasValue) return;
                var deadline = row.GetInt64(3);
                if (!removed && previous >= utc.Ticks - Lifetime && (deadline == 0 || deadline > now))
                {
                    if (pause && location is not ("private" or "private:private"))
                    {
                        // Hide immediately. Preserve only a candidate for a short
                        // reconnect, without extending it on repeated disconnects.
                        tag = row.GetString(0);
                        until = deadline == 0 ? now + PresenceFeed.DelaySeconds * 1000 : deadline;
                    }
                    if (tag.Length > 0 && tag == row.GetString(0)) since = row.GetInt64(1);
                }
            }
        }

        cmd.Parameters.AddWithValue("@instance", tag);
        cmd.Parameters.AddWithValue("@since", since);
        cmd.Parameters.AddWithValue("@observed", utc.Ticks);
        cmd.Parameters.AddWithValue("@confirmed", visible ? state.InstanceSession : "");
        cmd.Parameters.AddWithValue("@until", until);
        cmd.Parameters.AddWithValue("@removed", removed);
        cmd.CommandText = """
            INSERT OR REPLACE INTO tracker_instances(user_id,location,since,observed,session,pending_until,removed)
            VALUES(@id,@instance,@since,@observed,@confirmed,@until,@removed)
            """;
        cmd.ExecuteNonQuery();
    }

    internal static InstanceTime[] Read(State state, DateTime utc)
    {
        using var db = new SqliteConnection(state.Connection);
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("@session", state.InstanceSession);
        cmd.Parameters.AddWithValue("@cutoff", utc.Ticks - Lifetime);
        cmd.Parameters.AddWithValue("@now", new DateTimeOffset(utc).ToUnixTimeMilliseconds());
        cmd.CommandText = """
            SELECT user_id,location,since FROM tracker_instances
            WHERE session=@session AND session<>'' AND observed>=@cutoff AND since BETWEEN 1 AND @now
            ORDER BY user_id
            """;
        using var rows = cmd.ExecuteReader();
        var times = new List<InstanceTime>();
        while (rows.Read())
        {
            var id = rows.GetString(0);
            var tag = rows.GetString(1);
            if (id != state.Account && ProfileFeed.ValidId(id) && Visible(tag))
                times.Add(new(id, tag, rows.GetInt64(2)));
        }
        return times.ToArray();
    }
}
