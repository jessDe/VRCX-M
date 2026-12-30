using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using VRCX.Server;
using VRCX.Server.VRChat;
using VRCX.Sync;

internal static class TestFeed
{
    private const string Root = "https://api.vrchat.cloud/api/1/file/file_";
    private const string First = Root + "first/1/file";
    private const string Second = Root + "second/1/file";

    private sealed class Fixture : HttpMessageHandler
    {
        public readonly List<string> Calls = [];
        public bool Busy;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "api.vrchat.cloud" || request.Method != HttpMethod.Get) throw new Exception("Unexpected host");
            var path = uri.PathAndQuery;
            Calls.Add(path);
            if (Busy) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            object result = path switch
            {
                "/api/1/auth/user/friends?n=50&offset=0&offline=false" => new[] {
                    new { id = "usr_friend", displayName = "Friend", bannerType = "avatarBanner", bannerUrl = First }
                },
                "/api/1/profile/usr_friend" => new { id = "usr_friend", bio = "hello", bioLinks = new[] { "https://example.com" } },
                "/api/1/file/file_icon" => new { ownerId = "usr_friend", tags = new[] { "icon" } },
                "/api/1/file/file_second" => new { ownerId = "usr_artist", name = "Avatar - Second - Image - 1" },
                "/api/1/file/file_third" => new { ownerId = "usr_artist", name = "Avatar - Thirdǃ - Image - 2" },
                "/api/1/file/file_first" => new { ownerId = "usr_artist", name = "Avatar - First - Image - 3" },
                _ => throw new Exception("Unexpected lookup: " + path)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(JsonSerializer.Serialize(result))
            });
        }
    }

    private static void Count(SqliteConnection db, string query, int expected)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM " + query;
        var actual = (long)cmd.ExecuteScalar()!;
        if (actual != expected) throw new Exception($"{query}: expected {expected}, got {actual}");
    }

    private static void CheckPresence(State state, SqliteConnection db)
    {
        var tracker = new Tracker(state);
        var start = new DateTime(2026, 12, 29, 10, 5, 0, DateTimeKind.Utc);
        void Event(int offset, string type, string id = "usr_travel", string location = "", string? online = null)
        {
            tracker.Record(JsonSerializer.Serialize(new
            {
                type, content = new { userId = id, location, user = new { displayName = "Test user", state = online } }
            }), start.AddSeconds(offset));
        }

        // Alternating Online and short disconnects in the same instance over
        // eight minutes should produce a single uninterrupted session.
        for (int i = 0; i <= 6; ++i)
        {
            Event(80 * i, "friend-online", location: "wrld_fish:123");
            Event(80 * i + 8, i % 2 == 0 ? "friend-active" : "friend-offline");
            tracker.Presence.Flush(start.AddSeconds(80 * i + 60));
        }
        Event(550, "friend-location", location: "wrld_fish:123");
        tracker.Presence.Flush(start.AddSeconds(750));
        Count(db, "usr1_feed_online_offline WHERE user_id='usr_travel'", 1);
        Event(760, "friend-offline");
        Event(770, "friend-update", online: "online");
        tracker.Presence.Flush(start.AddSeconds(960));
        Count(db, "usr1_feed_online_offline WHERE user_id='usr_travel'", 1);

        // A quiet stream, repeated signals and a server restart must not
        // postpone or lose the disconnect. A real new session must survive.
        Event(1000, "friend-active");
        Event(1050, "friend-offline");
        tracker = new Tracker(state);
        tracker.Presence.Flush(start.AddSeconds(1169));
        Count(db, "usr1_feed_online_offline WHERE user_id='usr_travel'", 1);
        tracker.Presence.Flush(start.AddSeconds(1170));
        tracker.Presence.Flush(start.AddSeconds(1171));
        Count(db, "usr1_feed_online_offline WHERE user_id='usr_travel' AND type='Offline'", 1);
        Event(1180, "friend-online");
        Event(1185, "friend-offline");
        Event(1356, "friend-online");
        Count(db, "usr1_feed_online_offline WHERE user_id='usr_travel' AND type='Offline'", 2);
        Count(db, "usr1_feed_online_offline WHERE user_id='usr_travel' AND type='Online'", 3);

        Event(1360, "friend-add", "usr_repeat");
        Event(1420, "friend-add", "usr_repeat");
        Event(1800, "friend-add", "usr_repeat");
        Event(1801, "friend-online", "usr_repeat");
        Event(1802, "friend-offline", "usr_repeat");
        Event(1803, "friend-delete", "usr_repeat");
        Event(1804, "friend-delete", "usr_repeat");
        Event(1805, "friend-add", "usr_repeat");
        tracker.Presence.Flush(start.AddSeconds(2030));
        Count(db, "usr1_feed_online_offline WHERE user_id='usr_repeat' AND type='Offline'", 0);
        Count(db, "usr1_friend_log_history WHERE user_id='usr_repeat' AND type='Friend'", 2);
        Count(db, "usr1_friend_log_history WHERE user_id='usr_repeat' AND type='Unfriend'", 1);
        Console.WriteLine("Passed short presence fluctuations, quiet expiry, restart, real reconnects and repeated friend events");
    }

    private static void InsertFriend(SqliteConnection db, string id, string type, int seconds, int expected)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO usr1_friend_log_history(user_id,type,created_at) VALUES(@id,@type,@at)";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@type", type);
        var at = new DateTime(2026, 12, 28, 22, 52, 0, DateTimeKind.Utc).AddSeconds(seconds);
        cmd.Parameters.AddWithValue("@at", at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
        if (cmd.ExecuteNonQuery() != expected) throw new Exception($"Unexpected relationship result for {id} {type} at {seconds}");
    }

    private static void ProfileChange(SqliteConnection db, string id, string type, int minutes, string from, string to, int expected)
    {
        var field = type == "TrustLevel" ? "trust_level" : "display_name";
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO usr1_friend_log_history(user_id,type,created_at,previous_{field},{field})
            VALUES(@id,@type,@at,@from,@to)
            """;
        var at = new DateTime(2026, 12, 29, 21, 34, 0, DateTimeKind.Utc).AddMinutes(minutes);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@type", type);
        cmd.Parameters.AddWithValue("@at", at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@from", from);
        cmd.Parameters.AddWithValue("@to", to);
        if (cmd.ExecuteNonQuery() != expected) throw new Exception($"Unexpected {type} result for {id} at {minutes}");
    }

    private static void CheckProfileChanges(State state, SqliteConnection db)
    {
        foreach (var type in new[] { "DisplayName", "TrustLevel" })
        {
            var other = type == "DisplayName" ? "TrustLevel" : "DisplayName";
            var id = "usr_" + type;
            ProfileChange(db, id, type, 0, "A", "B", 1);
            ProfileChange(db, id, other, 30, "A", "B", 1);
            ProfileChange(db, "usr_other_" + type, type, 60, "A", "B", 1);
            ProfileChange(db, id, type, 787, "A", "B", 0); // 21:34 and 10:41 the next day
            ProfileChange(db, id, type, -3000, "A", "B", 0);
            ProfileChange(db, id, type, 800, "B", "A", 1);
            ProfileChange(db, id, type, 801, "A", "B", 1);
            ProfileChange(db, id, type, 799, "A", "B", 0);
            ProfileChange(db, id, type, 802, "C", "B", 1);
            ProfileChange(db, id, type, 803, "C", "D", 1);
            Count(db, $"usr1_friend_log_history WHERE user_id='{id}' AND type='{type}'", 5);
        }

        // Simulate duplicate rows already present in an upgraded volume.
        ProfileChange(db, "usr_legacy", "Legacy", 0, "A", "B", 1);
        ProfileChange(db, "usr_legacy", "Legacy", 787, "A", "B", 1);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE usr1_friend_log_history SET type='DisplayName' WHERE user_id='usr_legacy'";
        cmd.ExecuteNonQuery();
        _ = new DatabaseMerge(db, state.Account);
        ProfileChange(db, "usr_legacy", "DisplayName", 2000, "A", "B", 0);
        Count(db, "usr1_friend_log_history WHERE user_id='usr_legacy'", 2);
        Console.WriteLine("Passed delayed profile observations, reverse imports, real reversals and preserved history");
    }

    internal static async Task Run(State state, SqliteConnection db)
    {
        var tracker = new Tracker(state);
        var fixture = new Fixture();
        using var api = new Api(fixture, new CookieContainer());
        var ct = CancellationToken.None;
        await tracker.Profiles.FriendsPage(api, false, 0, ct);
        if (!await tracker.Profiles.NextProfile(api, ct) || await tracker.Profiles.NextProfile(api, ct))
            throw new Exception("Profile refresh interval");
        if (await tracker.Profiles.NextAvatar(api, ct)) throw new Exception("Fetched unchanged baseline");
        Count(db, "usr1_feed_bio", 0);
        Count(db, "usr1_feed_avatar", 0);
        var now = DateTime.UtcNow;
        void Event(string type, object changes, string id = "usr_friend")
        {
            now = now.AddSeconds(1);
            tracker.Record(JsonSerializer.Serialize(new { type, content = new { userId = id, user = changes } }), now);
        }
        Event("friend-update", new { bio = "edited", bannerUrl = Second, status = "busy", statusDescription = "coding" });
        Event("friend-update", new { bio = "edited", bannerUrl = Second });
        Event("friend-location", new { bioLinks = Array.Empty<string>() });
        Event("friend-online", new { bio = "", iconUrl = Root + "icon/1/file" });
        Event("friend-active", new { iconUrl = Root + "third/1/file" });
        Event("friend-update", new { userId = "usr_fake", bio = (string?)null, iconUrl = "https://example.com/file_bad" });
        Event("friend-update", new { id = "usr_mismatch", bio = "not mine" });
        Event("user-update", new { bio = "not a friend event" });
        tracker.Profiles.SnapshotPage(new JsonArray(new JsonObject { ["id"]="usr_friend", ["bio"]="stale" }),
            now.AddMinutes(-1), now.AddSeconds(1));
        Count(db, "usr1_feed_status WHERE status_description='coding'", 1);
        Event("friend-update", new { statusDescription = "still here" });
        Event("friend-update", new { status = "busy" });
        Count(db, "usr1_feed_status WHERE user_id='usr_friend' AND status='busy' AND previous_status_description='coding' AND status_description='still here'", 1);
        Count(db, "usr1_feed_status WHERE user_id='usr_friend'", 2);
        Count(db, "usr1_feed_online_offline WHERE user_id='usr_friend' AND type='Offline'", 0);
        tracker.Presence.Flush(now.AddSeconds(170));
        Count(db, "usr1_feed_online_offline WHERE user_id='usr_friend' AND type='Offline'", 1);
        Count(db, "usr1_feed_bio", 3);
        Count(db, "usr1_feed_bio WHERE bio='edited' AND previous_bio='hello' AND bio_links=previous_bio_links", 1);
        Count(db, "usr1_feed_bio WHERE bio=previous_bio AND bio_links='[]' AND previous_bio_links!='[]'", 1);
        Count(db, "usr1_feed_bio WHERE bio='' AND previous_bio='edited'", 1);

        // A restart while avatar changes are queued must not lose any rows.
        state.Initialize();
        tracker = new Tracker(state);
        Event("friend-update", new { bio = "", iconUrl = Root + "third/1/file" });
        if (!await tracker.Profiles.NextAvatar(api, ct)) throw new Exception("Lost baseline");
        fixture.Busy = true;
        try { await tracker.Profiles.NextAvatar(api, ct); throw new Exception("Expected retry"); }
        catch (ApiError ex) when (ex.Status == 503) { }
        fixture.Busy = false;
        while (await tracker.Profiles.NextAvatar(api, ct)) { }
        Count(db, "usr1_feed_avatar", 2);
        Count(db, $"usr1_feed_avatar WHERE current_avatar_image_url='{Second}' AND previous_current_avatar_image_url='{First}' AND owner_id='usr_artist' AND avatar_name='Second'", 1);
        Count(db, $"usr1_feed_avatar WHERE avatar_name='Third!' AND previous_current_avatar_image_url='{Second}'", 1);
        Count(db, "usr1_feed_bio", 3);
        Event("friend-update", new { currentAvatarImageUrl = First, currentAvatarThumbnailImageUrl = First + "/thumb" });
        Event("friend-update", new { currentAvatarImageUrl = Second });
        while (await tracker.Profiles.NextAvatar(api, ct)) { }
        Count(db, "usr1_feed_avatar", 4);
        Count(db, $"usr1_feed_avatar WHERE previous_current_avatar_thumbnail_image_url='{First}/thumb'", 1);
        if (fixture.Calls.Count(x => x.EndsWith("file_second")) != 2) throw new Exception("Metadata cache failed");
        Event("friend-update", new { bannerUrl = Root + "pending/1/file" });
        Event("friend-delete", new { });
        Event("friend-add", new { bio = "new baseline" });
        Count(db, "tracker_avatars", 0);
        Count(db, "usr1_feed_bio", 3);
        Console.WriteLine("Passed profile refresh, partial messages, restarts, icon filtering, avatar order, retries and unfriend");

        // Exercise the same rules for all five Feed tables, including reverse
        // arrival order, distinct payloads and profile changes within one second.
        using (var tx = db.BeginTransaction())
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            foreach (var (suffix, fields, first, changed) in new[]
            {
                ("gps", "location", "'world_1'", "'world_2'"),
                ("avatar", "current_avatar_image_url", "'first'", "'second'"),
                ("status", "status,status_description", "'active','a'", "'active','b'"),
                ("bio", "bio,bio_links", "'same','[]'", "'same','[\"new\"]'"),
                ("online_offline", "type,location", "'Offline','private'", "'Online','private'")
            })
            {
                void Insert(string fraction, string values, int expected)
                {
                    cmd.CommandText = $"INSERT INTO usr1_feed_{suffix}(created_at,user_id,{fields}) " +
                        $"VALUES('2026-12-23T15:12:{fraction}Z','usr_window',{values})";
                    if (cmd.ExecuteNonQuery() != expected) throw new Exception($"Unexpected {suffix} result at {fraction}");
                }
                Insert("30.000", first, 1);
                Insert("28.000", first, 0);
                Insert("27.999", first, 1);
                Insert("30.050", first, 0);
                Insert("30.100", changed, 1);
                Insert("30.200", first, 1);
            }
            tx.Rollback();
        }
        Console.WriteLine("Passed two-second Feed boundaries and rapid changes on all Feed tables");
        CheckPresence(state, db);
        CheckProfileChanges(state, db);
        InsertFriend(db, "usr_bounds", "Friend", 180, 1);
        InsertFriend(db, "usr_bounds", "TrustLevel", 100, 1);
        InsertFriend(db, "usr_bounds", "Friend", 0, 0);
        InsertFriend(db, "usr_bounds", "Friend", 361, 1);
        InsertFriend(db, "usr_bounds", "Unfriend", 365, 1);
        InsertFriend(db, "usr_bounds", "Unfriend", 425, 0);
        InsertFriend(db, "usr_bounds", "Friend", 370, 1);
        InsertFriend(db, "usr_bounds", "Unfriend", 375, 1);
        InsertFriend(db, "usr_sync", "Friend", 0, 1);
        ProfileChange(db, "usr_profile_sync", "DisplayName", 0, "A", "B", 1);
        ProfileChange(db, "usr_profile_sync", "TrustLevel", 787, "C", "D", 1);

        // No sync listener or client database exists when these changes occur.
        Event("friend-update", new { displayName = "Before", tags = new[] { "system_trust_basic" } }, "usr_unattended");
        Event("friend-update", new { displayName = "After", tags = new[] { "system_trust_known" } }, "usr_unattended");
        Count(db, "usr1_friend_log_history WHERE user_id='usr_unattended'", 2);

        using var server = new SyncServer(IPAddress.Loopback, 0, state.Account, state.Connection,
            state.Certificate(), state.Read("token"), state.Host)
            { TracksFriendProfiles = true, IsFeedTracking = () => tracker.RecordingFeed };
        var peer = Pairing.Parse(server.Code) with { Host = IPAddress.Loopback };
        void ObserveLogin(SqliteConnection connection, string fraction)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO usr1_feed_online_offline(created_at,user_id,type,location)
                VALUES(@at,'usr_near','Online','private')
                """;
            cmd.Parameters.AddWithValue("@at", $"2026-12-23T15:12:28.{fraction}Z");
            cmd.ExecuteNonQuery();
        }
        ObserveLogin(db, "251");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (var desktop in new[] { false, true })
        {
            var dir = Directory.CreateTempSubdirectory("VRCX-feed-");
            try
            {
                var client = new State(dir.FullName, state.Account, state.Host);
                client.Initialize();
                using var replica = new SqliteConnection(client.Connection);
                replica.Open();
                ObserveLogin(replica, desktop ? "186" : "717");
                InsertFriend(replica, "usr_sync", "Friend", desktop ? 120 : 60, 1);
                ProfileChange(replica, "usr_profile_sync", "DisplayName", 787, "A", "B", 1);
                ProfileChange(replica, "usr_profile_sync", "TrustLevel", 0, "C", "D", 1);
                if (desktop)
                {
                    using var oldDirectory = replica.CreateCommand();
                    oldDirectory.CommandText = "INSERT INTO usr1_friend_log_current VALUES('usr_unattended','Before','New User',77)";
                    oldDirectory.ExecuteNonQuery();
                }
                tracker.Status = "connected";
                tracker.Profiles.Status = "running";
                if ((await peer.SyncAsync(Library.Empty, timeout.Token)).Data.FeedTracking)
                    throw new Exception("Library-only sync delegated recording");
                for (int pass = 0; pass < 3; ++pass)
                {
                    tracker.Status = pass == 1 ? "reconnecting" : "connected";
                    tracker.Profiles.Status = pass == 2 ? "rate limited, retrying" : "running";
                    var result = await peer.SyncAsync(Library.Empty, timeout.Token, replica, desktop);
                    if (result.Data.FeedTracking != (pass == 0) || (result.FeedUntil > 0) != (pass == 0))
                        throw new Exception("Feed recording did not follow tracker health");
                    Count(replica, "usr1_feed_online_offline WHERE user_id='usr_near'", 1);
                    Count(db, "usr1_feed_online_offline WHERE user_id='usr_near'", 1);
                    Count(replica, "usr1_friend_log_history WHERE user_id='usr_sync'", 1);
                    Count(db, "usr1_friend_log_history WHERE user_id='usr_sync'", 1);
                    Count(replica, "usr1_friend_log_history WHERE user_id='usr_profile_sync'", 2);
                    Count(db, "usr1_friend_log_history WHERE user_id='usr_profile_sync'", 2);
                    Count(replica, "usr1_friend_log_history WHERE user_id='usr_unattended'", 2);
                    Count(replica, "usr1_friend_log_history WHERE user_id='usr_unattended' AND type='DisplayName' AND previous_display_name='Before' AND display_name='After'", 1);
                    Count(replica, "usr1_friend_log_history WHERE user_id='usr_unattended' AND type='TrustLevel' AND previous_trust_level='New User' AND trust_level='User'", 1);
                    if (desktop)
                        Count(db, "usr1_friend_log_current WHERE user_id='usr_unattended' AND display_name='After' AND trust_level='User' AND friend_number=77", 1);
                    Count(replica, "usr1_feed_avatar", 4);
                    Count(replica, "usr1_feed_bio", 3);
                    Count(replica, "tracker_profiles", 0);
                    Count(replica, "tracker_avatars", 0);
                    Count(replica, "tracker_instances", 0);
                }
                Console.WriteLine("Passed repeated TLS sync for " + (desktop ? "PC" : "mobile"));
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                dir.Delete(true);
            }
        }
    }
}
