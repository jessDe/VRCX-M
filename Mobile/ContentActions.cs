using System.Text.Json.Nodes;
using VRCX.Mobile.VRChat;
using static VRCX.Mobile.VRChat.Fields;

namespace VRCX.Mobile;

internal sealed partial class DetailPage
{
    private static bool ValidLocation(string value) =>
        value.StartsWith("wrld_") && value.Contains(':') && value.Length < 1024 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || "_-:~().".Contains(c));

    private void Location(string location)
    {
        if (!ValidLocation(location)) return;
        var world = location.Split(':')[0];
        if (source.Kind != Kind.World) Link("View world", Kind.World, world);
        Button("Launch VRChat", () => GameLauncher.Show(this, api, location, data.Text("shortName"), default));
        Button("Invite myself to this instance", () => Change("Send yourself an invite?", $"invite/myself/to/{location}"));
        Button("Copy instance link", async () =>
        {
            await Clipboard.Default.SetTextAsync($"https://vrchat.com/home/launch?worldId={world}&instanceId={Uri.EscapeDataString(location[(world.Length + 1)..])}");
            feedback.Text = "Instance link copied. Only share it with intended guests.";
        });
    }

    private void World()
    {
        Note("World", Join(data.Text("visits") + " visits", data.Text("favorites") + " favorites",
            data.Text("capacity") + " capacity"));
        if (data["supportedPlatforms"] is JsonArray platforms) Note("Platforms", string.Join(", ", platforms));
        Note("Updated", LocalTime(data.First("updated_at", "updatedAt")));
        Link("Creator profile", Kind.Person, data.Text("authorId"));
        Favorites("world");
        Button("Launch VRChat", () => GameLauncher.Show(this, api, ObjectId, "", default));
        Button("Create an instance", CreateInstance);
        if (data["instances"] is not JsonArray instances) return;
        foreach (var item in instances.OfType<JsonArray>().Where(a => a.Count >= 2).Take(20))
        {
            var location = ObjectId + ":" + item[0];
            if (!ValidLocation(location)) continue;
            Button($"Instance {item[0]?.ToString().Split('~')[0]}   ·   {item[1]} online", async () =>
            {
                var info = (await api.Send($"instances/{location}")).AsObject();
                await Show(Row.From(Kind.Instance, info) with { Id = location });
            });
        }
    }

    private async Task CreateInstance()
    {
        var access = await DisplayActionSheetAsync("Access", "Cancel", null, "Invite only", "Friends", "Friends+", "Public");
        var type = access switch { "Invite only" => "private", "Friends" => "friends", "Friends+" => "hidden", "Public" => "public", _ => "" };
        if (type == "") return;
        var region = await DisplayActionSheetAsync("Region", "Cancel", null, "US West", "US East", "Europe", "Japan");
        var code = region switch { "US West" => "us", "US East" => "use", "Europe" => "eu", "Japan" => "jp", _ => "" };
        if (code == "" || !await DisplayAlertAsync("Create instance?", Join(source.Title, access, region), "Create", "Cancel")) return;
        var body = new JsonObject { ["type"] = type, ["worldId"] = ObjectId, ["region"] = code };
        if (type != "public") body["ownerId"] = api.UserId;
        var result = await api.Send("instances", "POST", body);
        await Show(Row.From(Kind.Instance, result.AsObject()));
    }

    private void Avatar()
    {
        Link("Creator profile", Kind.Person, data.Text("authorId"));
        Note("Updated", LocalTime(data.Text("updated_at")));
        if (data["unityPackages"] is JsonArray packages)
            Note("Platforms", string.Join(", ", packages.Select(p => p.Text("platform")).Distinct()));
        Button("Wear avatar", () => Change("Switch your VRChat avatar?", $"avatars/{ObjectId}/select", "PUT"), true);
        if (data["tags"] is JsonArray tags && tags.Any(tag => tag?.ToString() == "system_fallback"))
            Button("Use as fallback", () => Change("Set this as your fallback avatar?", $"avatars/{ObjectId}/selectfallback", "PUT"));
        Favorites("avatar");
    }

    private void Group()
    {
        Note("Rules", data.Text("rules"));
        Note("Membership", data["myMember"].Text("membershipStatus"));
        var member = data.Text("membershipStatus") == "member" || data["myMember"].Text("membershipStatus") == "member";
        if (member)
        {
            var represented = data["myMember"].Flag("isRepresenting") || source.Data.Flag("isRepresenting");
            var caption = represented ? "Stop representing group" : "Represent group";
            Button(caption, () => Change(caption + "?", $"groups/{ObjectId}/representation", "PUT",
                new() { ["isRepresenting"] = !represented }, close: true));
        }
        Button(member ? "Leave group" : "Join group", () => Change(member ? "Leave this group?" : "Join this group?",
            $"groups/{ObjectId}/" + (member ? "leave" : "join"), reload: true));
        Related("Group posts", new("Posts", Kind.Post, $"groups/{ObjectId}/posts"));
        Related("Group calendar", new("Events", Kind.Event, $"calendar/{ObjectId}"));
        Related("Group instances", new("Instances", Kind.Instance, $"users/{Api.Id(api.UserId)}/instances/groups/{ObjectId}", Paged: false));
        Link("Owner profile", Kind.Person, data.Text("ownerId"));
    }

    private void Event()
    {
        Note("Ends", LocalTime(data.Text("endsAt")));
        var group = data.Text("ownerId");
        if (group.Length == 0) return;
        Link("Organizer", Kind.Group, group);
        var following = data["userInterest"].Flag("isFollowing");
        Button(following ? "Unfollow event" : "Follow event", () => Change(
            following ? "Unfollow this event?" : "Follow this event?", $"calendar/{Api.Id(group)}/{ObjectId}/follow",
            payload: new() { ["isFollowing"] = !following }, close: true));
    }

    private void Notification()
    {
        var sender = data.Text("senderUserId");
        var type = data.Text("type");
        var sent = sender == api.UserId;
        if (!sent) Link("Sender profile", Kind.Person, sender);
        if (source.Kind == Kind.Notice)
        {
            Link("Open group", Kind.Group, data["data"].Text("groupId"));
            if (data["responses"] is JsonArray responses)
                foreach (var response in responses.OfType<JsonObject>())
                {
                    var text = response.First("text", "type");
                    if (text.Length == 0 || response.Text("type") == "") continue;
                    Button(text, () => Change(text + "?", $"notifications/{ObjectId}/respond", payload:
                        new() { ["responseType"] = response.Text("type"), ["responseData"] = response.Text("data") }, close: true));
                }
            if (!data.Flag("seen")) Button("Mark read", () => Change("Mark this update read?", $"notifications/{ObjectId}/see", close: true));
            if (data.Flag("canDelete")) Button("Dismiss", () => Change("Dismiss this update?", $"notifications/{ObjectId}", "DELETE", close: true));
            return;
        }
        var details = data["details"] as JsonObject;
        if (details == null && data.Text("details").StartsWith('{'))
        {
            try { details = JsonNode.Parse(data.Text("details")) as JsonObject; }
            catch (System.Text.Json.JsonException) { }
        }
        Note("Message", details.First("inviteMessage", "requestMessage", "responseMessage"));
        Note("World", details.Text("worldName"));
        if (sent) return;
        if (type == "invite") Location(details.First("worldId", "instanceId"));
        if (type == "requestInvite" && sender.Length > 0) Button("Send invite", () => Invite(sender));
        if (type == "friendRequest")
            Button("Accept friend request", () => Change("Accept friend request?", $"auth/user/notifications/{ObjectId}/accept", "PUT", close: true), true);
        if (!data.Flag("seen"))
            Button("Mark read", () => Change("Mark read?", $"auth/user/notifications/{ObjectId}/see", "PUT", close: true));
        Button("Dismiss", () => Change("Dismiss notification?", $"auth/user/notifications/{ObjectId}/hide", "PUT", close: true));
    }
}
