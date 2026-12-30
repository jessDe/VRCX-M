using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using VRCX.Server;
using VRCX.Server.VRChat;

internal static class TestFriendProfiles
{
    private const string Id = "usr_friend";
    private sealed class Fixture : HttpMessageHandler
    {
        internal bool Changed { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = request.RequestUri!.PathAndQuery switch
            {
                "/api/1/auth/user/friends?n=50&offset=0&offline=true" =>
                    """[{"id":"usr_friend","displayName":"Alice","tags":[]}]""",
                "/api/1/profile/usr_friend" when Changed =>
                    """{"id":"usr_friend","displayName":"Bea","trustTags":["system_trust_veteran"]}""",
                "/api/1/profile/usr_friend" =>
                    """{"id":"usr_friend","trustTags":["system_trust_basic"],"currentAvatarTags":["system_trust_veteran"]}""",
                _ => throw new Exception("Unexpected friend profile request")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    internal static async Task Run()
    {
        var dir = Directory.CreateTempSubdirectory("VRCX-friend-profiles-");
        try
        {
            var state = new State(dir.FullName, "usr_collector", IPAddress.Loopback);
            state.Initialize();
            var tracker = new Tracker(state);
            using var db = new SqliteConnection(state.Connection);
            db.Open();
            using var cmd = db.CreateCommand();
            void Expect(int count, string where = "type IN ('DisplayName','TrustLevel')")
            {
                cmd.CommandText = $"SELECT COUNT(*) FROM usrcollector_friend_log_history WHERE {where}";
                if ((long)cmd.ExecuteScalar()! != count) throw new Exception($"Expected {count} profile changes for {where}");
            }

            // A pre-upgrade profile has no rank. Queue it even if its bio was just refreshed.
            cmd.CommandText = """
                INSERT INTO tracker_profiles(user_id,snapshot,observed,session,refresh)
                VALUES ('usr_friend','{"Name":"Alice"}',0,'old',9223372036854775807)
                """;
            cmd.ExecuteNonQuery();
            state.Initialize();
            // Docker fetches both pages without a client. Empty limited tags are
            // inconclusive. The public profile supplies the initial trust rank.
            var fixture = new Fixture();
            using var api = new Api(fixture, new CookieContainer());
            if (await tracker.Profiles.FriendsPage(api, true, 0, default) != 1 ||
                !await tracker.Profiles.NextProfile(api, default))
                throw new Exception("Missing background friend fetch");
            Expect(0);
            cmd.CommandText = """
                INSERT OR REPLACE INTO usrcollector_friend_log_current(user_id,display_name,trust_level,friend_number)
                VALUES ('usr_friend','Alice','New User',42)
                """;
            cmd.ExecuteNonQuery();

            // No client or socket activity. Only the scheduled refresh sees the
            // change. Later delivery of the same fields must not add more rows.
            fixture.Changed = true;
            cmd.CommandText = "UPDATE tracker_profiles SET refresh=0";
            cmd.ExecuteNonQuery();
            if (!await tracker.Profiles.NextProfile(api, default) ||
                await tracker.Profiles.NextProfile(api, default))
                throw new Exception("Unexpected background profile refresh schedule");
            Expect(2);
            var start = DateTime.UtcNow;
            void Event(int offset, object user, string type = "friend-update") =>
                tracker.Record(JsonSerializer.Serialize(new { type, content = new { userId = Id, user } }), start.AddSeconds(offset));
            void Page(int sent, int received, object user, bool profile = false) =>
                tracker.Profiles.SnapshotPage(new JsonArray(JsonSerializer.SerializeToNode(user)),
                    start.AddSeconds(sent), start.AddSeconds(received), profile);

            var updated = new { id = Id, displayName = "Bea", tags = new[] { "system_trust_basic", "system_trust_known",
                "system_trust_trusted", "system_trust_veteran" } };
            Event(2, updated);
            Expect(1, "type='DisplayName' AND previous_display_name='Alice' AND display_name='Bea' AND friend_number=42");
            Expect(1, "type='TrustLevel' AND display_name='Bea' AND previous_trust_level='New User' AND trust_level='Trusted User' AND friend_number=42");
            Page(1, 3, new { id = Id, displayName = "Stale", trustTags = new[] { "system_trust_basic" } }, true);
            Event(4, new { id = Id, displayName = "", tags = new object[] { "system_trust_known", 3 } });
            Event(5, new { id = Id, tags = "system_trust_basic" });
            Event(6, new { id = Id, status = "active" });
            Page(7, 8, new { id = Id, tags = Array.Empty<string>() });
            Expect(2);

            // An older PC can overwrite the offline directory while syncing.
            cmd.CommandText = "UPDATE usrcollector_friend_log_current SET display_name='Alice',trust_level='Visitor'";
            cmd.ExecuteNonQuery();
            state.Initialize();
            tracker = new Tracker(state);
            Event(9, new { displayName = "Beatrice" });
            Expect(1, "type='DisplayName' AND previous_display_name='Bea' AND display_name='Beatrice'");
            Event(10, new { tags = new[] { "system_trust_trusted", "system_trust_known" } });
            Event(11, new { tags = new[] { "system_trust_known", "system_trust_basic" } });
            Event(12, new { id = Id, displayName = "Beatrice", tags = Array.Empty<string>() });
            Event(13, new { tags = new[] { "system_trust_basic" } });
            Page(14, 15, new { id = Id, trustTags = Array.Empty<string>() }, true);
            Expect(1, "previous_trust_level='Trusted User' AND trust_level='Known User'");
            Expect(1, "previous_trust_level='Known User' AND trust_level='User'");
            Expect(1, "previous_trust_level='User' AND trust_level='Visitor'");
            Expect(1, "previous_trust_level='Visitor' AND trust_level='New User'");
            Expect(1, "previous_trust_level='New User' AND trust_level='Visitor'");
            Expect(8);

            Event(16, new { }, "friend-delete");
            Page(15, 17, new { id = Id, displayName = "Late" });
            Event(18, new { id = Id, displayName = "Cara", tags = new[] { "system_trust_known" } }, "friend-add");
            Expect(8);
            Page(19, 20, new { id = Id, displayName = "Dee" });
            Expect(1, "type='DisplayName' AND previous_display_name='Cara' AND display_name='Dee'");
            Expect(9);
            Event(21, new { }, "friend-delete");
            Event(22, new { displayName = "Late" });
            tracker.Record(JsonSerializer.Serialize(new { type = "friend-add", content = new { userId = Id } }),
                start.AddSeconds(23));
            Event(24, new { displayName = "Eva" });
            Event(25, new { displayName = "Not a friend", isFriend = false });
            Event(26, new { displayName = "Fern" });
            Expect(1, "type='DisplayName' AND previous_display_name='Eva' AND display_name='Fern'");
            Expect(10);
            Console.WriteLine("Passed Docker profile history, rank precedence, partial data, restarts and re-friending");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(true);
        }
    }
}
