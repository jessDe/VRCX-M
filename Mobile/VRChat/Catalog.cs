using System.Text.Json.Nodes;
using static VRCX.Mobile.VRChat.Fields;

namespace VRCX.Mobile.VRChat;

internal enum Kind { Person, World, Avatar, Group, Notification, Notice, Event, Post, Instance, Moderation, Note, Activity }

internal record Row(Kind Kind, string Id, string Title, string Detail, string Picture, JsonObject Data)
{
    internal string Initial => Title.Length == 0 ? "?" : System.Globalization.StringInfo.GetNextTextElement(Title).ToUpperInvariant();

    internal static Row From(Kind kind, JsonObject obj)
    {
        var id = obj.Text("id");
        var name = obj.First("displayName", "name", "title", "senderUsername", "targetDisplayName");
        var image = obj.First("userIcon", "iconUrl", "profilePicOverride", "currentAvatarThumbnailImageUrl",
            "currentAvatarImageUrl", "thumbnailImageUrl", "imageUrl", "ownerIconUrl");
        string detail;
        switch (kind)
        {
            case Kind.Person:
                var location = obj.Text("location");
                detail = Join(location switch
                {
                    "offline" => "Offline", "private" => "Private", "traveling" => "Traveling",
                    _ when location.StartsWith("wrld_") => "In world",
                    _ => obj.Text("state")
                }, obj.Text("status"), obj.Text("statusDescription"));
                break;
            case Kind.World:
                detail = Join(obj.Text("authorName"), obj.Text("occupants") is { Length: > 0 } n ? n + " online" : "",
                    obj.Text("releaseStatus"));
                break;
            case Kind.Avatar:
                detail = Join(obj.Text("authorName"), obj.Text("releaseStatus"), obj.Text("description"));
                break;
            case Kind.Group:
                id = obj.First("groupId", "id");
                detail = Join(obj.Text("shortCode"), obj.Text("memberCount") is { Length: > 0 } m ? m + " members" : "",
                    obj.Text("description"));
                break;
            case Kind.Instance:
                id = obj.First("location", "id");
                name = obj["world"].Text("name");
                image = obj["world"].Text("thumbnailImageUrl");
                detail = Join(obj.Text("region"), obj.Text("type"), obj.Text("n_users") + " in instance");
                break;
            case Kind.Event:
                detail = Join(LocalTime(obj.Text("startsAt")), obj.Text("ownerName"), obj.Text("category"));
                break;
            case Kind.Post:
                detail = Join(LocalTime(obj.Text("createdAt")), obj.Text("text"));
                break;
            case Kind.Note:
                id = obj.Text("targetUserId");
                name = obj["targetUser"].Text("displayName");
                detail = obj.Text("note");
                break;
            case Kind.Moderation:
                detail = Join(obj.Text("type"), LocalTime(obj.Text("created")));
                break;
            default:
                detail = Join(obj.Text("type"), obj.Text("message"), LocalTime(obj.First("created_at", "createdAt")));
                break;
        }
        if (name.Length == 0) name = obj.First("message", "type");
        return new(kind, id, name.Length > 0 ? name : id, detail, image, obj);
    }
}

internal record Section(string Label, Kind Kind, string Path, string Search = "", bool Paged = true)
{
    internal const int Size = 50;
    internal string Query(string term, int offset)
    {
        var parts = new List<string>();
        if (Paged) parts.Add($"n={Size}&offset={offset}");
        if (Search.Length > 0 && term.Length > 0) parts.Add($"{Search}={Uri.EscapeDataString(term)}");
        return Path + (parts.Count > 0 ? (Path.Contains('?') ? "&" : "?") + string.Join("&", parts) : "");
    }

    internal List<Row> Parse(JsonNode data)
    {
        var array = data as JsonArray;
        if (data is JsonObject page)
            array = (page["results"] ?? page["notifications"] ?? page["instances"] ?? page["posts"]) as JsonArray;
        if (array == null) throw new InvalidDataException("This list has an unexpected format.");
        return array.OfType<JsonObject>().Select(obj => Row.From(Kind, obj)).ToList();
    }

    internal static Section[] For(int tab, string user) => tab switch
    {
        0 => [
            new("Online", Kind.Person, "auth/user/friends?offline=false"),
            new("Offline", Kind.Person, "auth/user/friends?offline=true"),
            new("Feed", Kind.Activity, "", Paged: false),
            new("Notes", Kind.Note, "userNotes"),
            new("Moderation", Kind.Moderation, "auth/user/playermoderations", Paged: false)
        ],
        1 => [
            new("Worlds", Kind.World, "worlds", "search"),
            new("People", Kind.Person, "users", "search"),
            new("Groups", Kind.Group, "groups", "query"),
            new("Events", Kind.Event, "calendar"),
            new("Trending", Kind.World, "worlds?sort=heat&order=descending"),
            new("New worlds", Kind.World, "worlds?sort=publicationDate&order=descending")
        ],
        2 => [
            new("Worlds", Kind.World, "worlds/favorites", "search"),
            new("Avatars", Kind.Avatar, "avatars/favorites", "search"),
            new("Friends", Kind.Person, "favorites?type=friend"),
            new("Groups", Kind.Group, $"users/{Api.Id(user)}/groups", Paged: false),
            new("Instances", Kind.Instance, $"users/{Api.Id(user)}/instances/groups", Paged: false),
            new("Events", Kind.Event, "calendar/following"),
            new("My avatars", Kind.Avatar, "avatars?user=me&releaseStatus=all", "search"),
            new("My worlds", Kind.World, "worlds?user=me&releaseStatus=all", "search")
        ],
        _ => [
            new("Inbox", Kind.Notification, "auth/user/notifications"),
            new("Requests", Kind.Notification, "auth/user/notifications?type=friendRequest"),
            new("Invites", Kind.Notification, "auth/user/notifications?type=invite"),
            new("Updates", Kind.Notice, "notifications"),
            new("Sent", Kind.Notification, "auth/user/notifications?sent=true")
        ]
    };

    internal static Kind? FromId(string term) => term.Split('_')[0] switch
    {
        "usr" => Kind.Person, "wrld" => Kind.World, "grp" => Kind.Group, "avtr" => Kind.Avatar, _ => null
    };

    internal static string Endpoint(Kind kind, string id) => (kind switch
    {
        Kind.Person => "users/", Kind.Group => "groups/", Kind.World => "worlds/", Kind.Avatar => "avatars/",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    }) + Api.Id(id);
}
