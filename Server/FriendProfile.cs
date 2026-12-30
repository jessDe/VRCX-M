using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace VRCX.Server;

internal sealed partial class ProfileFeed
{
    // Match computeTrustLevel in src/shared/utils/userTransforms.js. Public
    // profiles supply trustTags. A limited friend list can omit all ranks,
    // so its empty tags are not evidence of a change to Visitor.
    private static string? TrustLevel(JsonObject user, bool limited)
    {
        var explicitTrust = user.ContainsKey("trustTags");
        if (user[explicitTrust ? "trustTags" : "tags"] is not JsonArray tags) return null;
        var rank = 0;
        foreach (var tag in tags)
        {
            if (tag is not JsonValue value || !value.TryGetValue<string>(out var text) ||
                string.IsNullOrWhiteSpace(text)) return null;
            rank = Math.Max(rank, text switch
            {
                "system_trust_veteran" => 4,
                "system_trust_trusted" => 3,
                "system_trust_known" => 2,
                "system_trust_basic" => 1,
                _ => 0
            });
        }
        return rank switch
        {
            4 => "Trusted User",
            3 => "Known User",
            2 => "User",
            1 => "New User",
            _ => limited && !explicitTrust ? null : "Visitor"
        };
    }

    private void ObserveFriendLog(SqliteCommand cmd, JsonObject user, Snapshot snapshot, bool limited)
    {
        // The PC uploads its cached directory during sync. Use only Docker's
        // own previous observation to decide whether anything changed.
        var previousName = snapshot.Name;
        var previousTrust = snapshot.TrustLevel;
        var name = Field(user, "displayName");
        if (!string.IsNullOrWhiteSpace(name)) snapshot.Name = name;
        snapshot.TrustLevel = TrustLevel(user, limited) ?? previousTrust;
        if (snapshot.Name != null) cmd.Parameters["@name"].Value = snapshot.Name;
        if (snapshot.Name == null && snapshot.TrustLevel == null) return;

        cmd.Parameters.AddWithValue("@profileName", (object?)snapshot.Name ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@rank", (object?)snapshot.TrustLevel ?? DBNull.Value);
        cmd.CommandText = $"""
            INSERT INTO {prefix}_friend_log_current(user_id,display_name,trust_level)
            VALUES(@id,@profileName,@rank)
            ON CONFLICT(user_id) DO UPDATE SET
                display_name=coalesce(excluded.display_name,display_name),
                trust_level=coalesce(excluded.trust_level,trust_level)
            WHERE (excluded.display_name IS NOT NULL AND display_name IS NOT excluded.display_name)
               OR (excluded.trust_level IS NOT NULL AND trust_level IS NOT excluded.trust_level)
            """;
        cmd.ExecuteNonQuery();

        if (previousName != null && previousName != snapshot.Name)
        {
            cmd.Parameters.AddWithValue("@oldName", previousName);
            cmd.CommandText = $"""
                INSERT INTO {prefix}_friend_log_history
                    (created_at,type,user_id,display_name,previous_display_name,friend_number)
                SELECT @at,'DisplayName',@id,@name,@oldName,coalesce(friend_number,0)
                FROM {prefix}_friend_log_current WHERE user_id=@id
                """;
            cmd.ExecuteNonQuery();
        }
        if (previousTrust != null && previousTrust != snapshot.TrustLevel)
        {
            cmd.Parameters.AddWithValue("@oldRank", previousTrust);
            cmd.CommandText = $"""
                INSERT INTO {prefix}_friend_log_history
                    (created_at,type,user_id,display_name,trust_level,previous_trust_level,friend_number)
                SELECT @at,'TrustLevel',@id,coalesce(display_name,@name),@rank,@oldRank,coalesce(friend_number,0)
                FROM {prefix}_friend_log_current WHERE user_id=@id
                """;
            cmd.ExecuteNonQuery();
        }
    }
}
