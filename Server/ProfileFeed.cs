using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using VRCX.Server.VRChat;
using VRCX.Sync;

namespace VRCX.Server;

// The socket sends partial objects. Keep just the observed fields, separately
// from the history shared with clients, so restarts and absent fields are safe.
internal sealed partial class ProfileFeed(State state)
{
    private readonly string prefix = DatabaseMerge.Prefix(state.Account);
    private volatile string session = Guid.NewGuid().ToString("N");
    internal volatile string Status = "waiting for login";

    private sealed class Snapshot
    {
        public string? Bio { get; set; }
        public string? Links { get; set; }
        public string? BannerType { get; set; }
        public string? Banner { get; set; }
        public string? Icon { get; set; }
        public string? Direct { get; set; }
        public string? Candidate { get; set; }
        public string? Name { get; set; }
        public string? TrustLevel { get; set; }
    }

    internal static bool ValidId(string id) => id.StartsWith("usr_", StringComparison.Ordinal)
        && id.Length is > 4 and <= 80 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static string? Field(JsonObject user, string name) =>
        user[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    private static string? LinkList(JsonObject user)
    {
        if (user["bioLinks"] is not JsonArray links || links.Any(x => x is not JsonValue v || !v.TryGetValue<string>(out _)))
            return null;
        return links.ToJsonString();
    }

    private static string FileId(string url) => Regex.Match(url, @"file_[0-9A-Za-z-]{1,100}").Value;

    private static string? Image(JsonObject user, string field)
    {
        var url = Field(user, field);
        if (url is null or "") return url;
        if (url.Length > 4096 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.UserInfo.Length != 0 || !uri.IsDefaultPort ||
            !(uri.Host.EndsWith(".vrchat.cloud", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".vrchat.com", StringComparison.OrdinalIgnoreCase) || uri.Host == "vrchat.com"))
            return null;
        var file = FileId(url);
        return file is "" or "file_0e8c4e32-7444-44ea-ade4-313c010d4bae" ? null : url;
    }

    // @id, @name and @at belong to the enclosing transaction. Deletion leaves
    // a timestamp so an older in-flight HTTP response cannot revive this user.
    internal void Remove(SqliteCommand cmd, DateTime utc)
    {
        cmd.Parameters.AddWithValue("@ticks", utc.Ticks);
        cmd.CommandText = """
            DELETE FROM tracker_avatars WHERE user_id=@id;
            INSERT OR REPLACE INTO tracker_profiles(user_id,snapshot,observed,session,refresh)
            VALUES(@id,'{}',@ticks,'',0)
            """;
        cmd.ExecuteNonQuery();
    }

    internal void Observe(SqliteCommand cmd, JsonObject user, DateTime utc,
        DateTime? requested = null, bool publicProfile = false, bool added = false)
    {
        if (user["isFriend"] is JsonValue flag && flag.TryGetValue<bool>(out var friend) && !friend) return;
        cmd.CommandText = "SELECT snapshot,observed,refresh,session FROM tracker_profiles WHERE user_id=@id";
        var s = new Snapshot();
        long refresh = 0;
        using (var row = cmd.ExecuteReader())
        {
            if (row.Read())
            {
                if (row.GetInt64(1) > (requested ?? utc).Ticks) return;
                if (row.GetString(3) == "" && requested == null && !added) return;
                if (publicProfile && row.GetString(3) != session) return;
                s = JsonSerializer.Deserialize<Snapshot>(row.GetString(0))!;
                refresh = row.GetInt64(2);
            }
            else if (publicProfile) return;
        }

        ObserveFriendLog(cmd, user, s, limited: requested.HasValue && !publicProfile);
        var bio = Field(user, "bio");
        var links = LinkList(user);
        // Missing and explicitly empty values have different meanings. Learning
        // a previously unknown field alone does not count as an edit.
        if ((bio != null && s.Bio != null && bio != s.Bio) ||
            (links != null && s.Links != null && links != s.Links))
        {
            cmd.Parameters.AddWithValue("@bio", bio ?? s.Bio ?? "");
            cmd.Parameters.AddWithValue("@oldBio", s.Bio ?? bio ?? "");
            cmd.Parameters.AddWithValue("@links", links ?? s.Links ?? "[]");
            cmd.Parameters.AddWithValue("@oldLinks", s.Links ?? links ?? "[]");
            cmd.CommandText = $"""
                INSERT INTO {prefix}_feed_bio(created_at,user_id,display_name,bio,previous_bio,bio_links,previous_bio_links)
                VALUES(@at,@id,@name,@bio,@oldBio,@links,@oldLinks)
                """;
            cmd.ExecuteNonQuery();
        }
        s.Bio = bio ?? s.Bio;
        s.Links = links ?? s.Links;
        if (publicProfile || (bio != null && links != null && s.TrustLevel != null && refresh == 0))
            refresh = utc.AddDays(1).Ticks;

        var banner = Image(user, "bannerUrl");
        var icon = Image(user, "iconUrl");
        var direct = Image(user, "currentAvatarImageUrl");
        var bannerType = Field(user, "bannerType") ?? s.BannerType;
        var useBanner = bannerType == "avatarBanner" && !string.IsNullOrEmpty(banner)
            && (banner != s.Banner || bannerType != s.BannerType);
        var useIcon = !string.IsNullOrEmpty(icon) && icon != s.Icon;
        var useDirect = !string.IsNullOrEmpty(direct) && direct != s.Direct;
        var candidate = useBanner ? banner : useDirect ? direct : useIcon ? icon : null;
        s.BannerType = bannerType;
        s.Banner = banner ?? s.Banner;
        s.Icon = icon ?? s.Icon;
        s.Direct = direct ?? s.Direct;
        if (candidate != null && candidate != s.Candidate)
        {
            var thumb = candidate == direct ? Image(user, "currentAvatarThumbnailImageUrl") : null;
            cmd.Parameters.AddWithValue("@url", candidate);
            cmd.Parameters.AddWithValue("@thumb", string.IsNullOrEmpty(thumb) ? candidate : thumb);
            cmd.Parameters.AddWithValue("@initial", s.Candidate == null);
            cmd.Parameters.AddWithValue("@explicit", useBanner || candidate == direct);
            // Preserve rapid changes in observation order. Metadata is resolved
            // outside this transaction, never while holding up the WebSocket.
            cmd.CommandText = """
                INSERT INTO tracker_avatars(user_id,display_name,created_at,image,thumbnail,initial,explicit_avatar)
                VALUES(@id,@name,@at,@url,@thumb,@initial,@explicit)
                """;
            cmd.ExecuteNonQuery();
            s.Candidate = candidate;
        }
        cmd.Parameters.AddWithValue("@snapshot", JsonSerializer.Serialize(s));
        cmd.Parameters.AddWithValue("@ticks", utc.Ticks);
        cmd.Parameters.AddWithValue("@session", session);
        cmd.Parameters.AddWithValue("@refresh", refresh);
        cmd.CommandText = """
            INSERT INTO tracker_profiles(user_id,snapshot,observed,session,refresh)
            VALUES(@id,@snapshot,@ticks,@session,@refresh)
            ON CONFLICT(user_id) DO UPDATE SET snapshot=excluded.snapshot,observed=excluded.observed,
                session=excluded.session,refresh=excluded.refresh
            """;
        cmd.ExecuteNonQuery();
    }
}
