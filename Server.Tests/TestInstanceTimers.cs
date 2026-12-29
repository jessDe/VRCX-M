using System.Text.Json;
using System.Text.Json.Nodes;
using VRCX.Server;
using VRCX.Sync;

internal static class TestInstanceTimers
{
    internal static void Run(State state)
    {
        state.BeginInstanceSession();
        var tracker = new Tracker(state);
        const string alice = "usr_alice", bob = "usr_bob";
        const string first = "wrld_x:12~hidden(usr_owner)~region(eu)", second = "wrld_x:13~private(usr_owner)";
        var start = new DateTime(2026, 12, 31, 18, 30, 0, 123, DateTimeKind.Utc);
        DateTime At(int seconds) => start.AddSeconds(seconds);
        InstanceTime Timer(string id, string tag, int seconds) =>
            new(id, tag, new DateTimeOffset(At(seconds)).ToUnixTimeMilliseconds());

        void Check(int seconds, params InstanceTime[] expected)
        {
            var actual = InstanceTimers.Read(state, At(seconds));
            if (!actual.SequenceEqual(expected))
                throw new Exception($"Unexpected instance timers at {seconds}s: {string.Join(", ", actual.AsEnumerable())}");
        }

        void Event(int offset, string type, object content) =>
            tracker.Record(JsonSerializer.Serialize(new { type, content = JsonSerializer.Serialize(content) }), At(offset));
        void Location(int offset, string tag) =>
            Event(offset, "friend-location", new { userId = alice, location = tag, travelingToLocation = first });
        void Page(int requested, int received, string tag, bool profile = false, bool offline = false) =>
            tracker.Profiles.SnapshotPage(new JsonArray(new JsonObject { ["id"] = alice, ["location"] = tag }),
                At(requested), At(received), profile, offline);

        // A list can establish the first observation without a pipeline event.
        // Ignore partial updates, public profiles, invalid IDs and self.
        Page(0, 1, first);
        Event(2, "friend-update", new { userId = alice, user = new { displayName = "Alice" } });
        Event(3, "friend-online", new { userId = alice, location = first });
        Event(4, "friend-location", new { userId = alice, user = new { id = bob }, location = second });
        Event(5, "friend-location", new { userId = state.Account, location = second });
        Event(6, "friend-location", new { userId = "not-a-friend-id", location = second });
        Page(7, 8, second, profile: true);
        Check(8, Timer(alice, first, 1));
        Location(10, second);
        Page(9, 11, first);
        Event(12, "friend-online", new { user = new { id = bob, location = first } });
        Check(13, Timer(alice, second, 10), Timer(bob, first, 12));

        // On restart only publish reconfirmed locations, keeping their clocks.
        state.Initialize();
        tracker = new Tracker(state);
        Check(14);
        Page(15, 16, second);
        Check(17, Timer(alice, second, 10));
        Location(18, "traveling");
        Check(19);
        Location(20, second);
        Check(21, Timer(alice, second, 10));
        Event(22, "friend-offline", new { userId = alice });
        Check(23);
        Location(24, second);
        Check(25, Timer(alice, second, 10));

        // A repeated signal must not extend the disconnect grace period.
        Event(30, "friend-active", new { userId = alice });
        Event(100, "friend-offline", new { userId = alice });
        Location(200, second);
        Check(201, Timer(alice, second, 200));
        Page(202, 203, second, offline: true);
        Check(204);
        Location(400, second);
        Check(401, Timer(alice, second, 400));
        Event(402, "friend-active", new { userId = alice, location = "private" });
        Check(403);
        Location(404, second);
        Check(405, Timer(alice, second, 404));

        foreach (var hidden in new[] { "private", "private:private", "wrld_x", "wrld_x:", "wrld_x:12\n",
            "wrld_x:12?auth=bad", "wrld_x:" + new string('1', 1024) })
        {
            Location(410, hidden);
            Check(411);
        }
        Location(412, first);
        Check(413, Timer(alice, first, 412));
        Event(420, "friend-delete", new { userId = alice });
        Page(419, 421, first);
        Location(422, first);
        Check(423);
        Event(424, "friend-add", new { userId = alice, user = new { id = alice, location = first } });
        Check(425, Timer(alice, first, 424));
        Check(50000);
        Location(50001, first);
        Check(50002, Timer(alice, first, 50001));
        Console.WriteLine("Passed Docker instance timers, friend pages, moves, restarts, privacy and disconnects");
    }
}
