using System.Globalization;
using Microsoft.Data.Sqlite;
using VRCX.Sync;

namespace VRCX.Server;

// Match the client's pendingOfflineDelay. A short change from in-game to
// active/offline and back is common during travel and socket reconnects.
internal sealed class PresenceFeed
{
    internal const int DelaySeconds = 170;
    private readonly string connection;
    private readonly string history;

    internal PresenceFeed(State state)
    {
        connection = state.Connection;
        history = DatabaseMerge.Prefix(state.Account) + "_feed_online_offline";
        using var db = new SqliteConnection(connection);
        db.Open();
        using var cmd = db.CreateCommand();
        // Local to the server's single-account volume. Pending rows survive a
        // restart, but only confirmed transitions enter the synced history.
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS tracker_pending_offline(
                user_id TEXT PRIMARY KEY, due TEXT NOT NULL, display_name TEXT, location TEXT, world_name TEXT
            )
            """;
        cmd.ExecuteNonQuery();
    }

    internal void Flush(DateTime utc)
    {
        using var db = new SqliteConnection(connection);
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("@at", utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        cmd.CommandText = "SELECT 1 FROM tracker_pending_offline WHERE due<=@at LIMIT 1";
        if (cmd.ExecuteScalar() == null) return;
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        ConfirmDue(cmd);
        tx.Commit();
    }

    private void ConfirmDue(SqliteCommand cmd)
    {
        cmd.CommandText = $"""
            INSERT INTO {history}(created_at,user_id,display_name,type,location,world_name,time,group_name)
            SELECT p.due,p.user_id,p.display_name,'Offline',p.location,p.world_name,0,''
            FROM tracker_pending_offline p
            WHERE p.due<=@at AND (SELECT type FROM {history} WHERE user_id=p.user_id
                ORDER BY created_at DESC,id DESC LIMIT 1) IS NOT 'Offline';
            DELETE FROM tracker_pending_offline WHERE due<=@at;
            """;
        cmd.ExecuteNonQuery();
    }

    // Called in the same transaction as the event. Repeated disconnects leave
    // the first deadline intact. A new Online after the deadline must not
    // erase a real Offline just because the next timer tick has not run yet.
    internal void Observe(SqliteCommand cmd, string type, string location, string userState)
    {
        if (type is "friend-active" or "friend-offline")
        {
            cmd.Parameters.AddWithValue("@active", type == "friend-active" ? 1 : 0);
            cmd.CommandText = $"""
                INSERT OR IGNORE INTO tracker_pending_offline(user_id,due,display_name,location,world_name)
                SELECT @id,strftime('%Y-%m-%dT%H:%M:%fZ',@at,'+{DelaySeconds} seconds'),@name,@location,@world
                WHERE coalesce((SELECT type FROM {history} WHERE user_id=@id
                    ORDER BY created_at DESC,id DESC LIMIT 1), CASE WHEN @active=1 THEN 'Offline' ELSE 'Online' END)='Online'
                """;
            cmd.ExecuteNonQuery();
            return;
        }

        var inGame = location is "private" or "traveling" || location.StartsWith("wrld_", StringComparison.Ordinal);
        if (type is not ("friend-online" or "friend-delete") && !inGame && userState != "online") return;
        ConfirmDue(cmd);
        cmd.CommandText = "DELETE FROM tracker_pending_offline WHERE user_id=@id";
        cmd.ExecuteNonQuery();
        if (type != "friend-online") return;
        cmd.CommandText = $"""
            INSERT INTO {history}(created_at,user_id,display_name,type,location,world_name,time,group_name)
            SELECT @at,@id,@name,'Online',@location,@world,0,''
            WHERE (SELECT type FROM {history} WHERE user_id=@id ORDER BY created_at DESC,id DESC LIMIT 1) IS NOT 'Online'
            """;
        cmd.ExecuteNonQuery();
    }
}
