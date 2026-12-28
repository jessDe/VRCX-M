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

        using var server = new SyncServer(IPAddress.Loopback, 0, state.Account, state.Connection,
            state.Certificate(), state.Read("token"), state.Host) { IsFeedTracking = () => tracker.RecordingFeed };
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
                    Count(replica, "usr1_feed_avatar", 4);
                    Count(replica, "usr1_feed_bio", 3);
                    Count(replica, "tracker_profiles", 0);
                    Count(replica, "tracker_avatars", 0);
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
