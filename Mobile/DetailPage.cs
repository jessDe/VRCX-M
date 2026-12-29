using System.Text.Json.Nodes;
using VRCX.Mobile.VRChat;
using static VRCX.Mobile.VRChat.Fields;

namespace VRCX.Mobile;

internal sealed partial class DetailPage : ContentPage
{
    private readonly Api api;
    private readonly Row source;
    private readonly Func<Task> expired;
    private readonly Func<Task> changed;
    private readonly VerticalStackLayout body = new() { Padding = 18, Spacing = 12 };
    private readonly Label feedback = Theme.Text("", 14, Theme.Mint);
    private JsonObject data;
    private bool loaded;
    private bool busy;
    private string ObjectId => Api.Id(source.Id);

    internal DetailPage(Api api, Row source, Func<Task> expired, Func<Task> changed)
    {
        this.api = api;
        this.source = source;
        this.expired = expired;
        this.changed = changed;
        data = source.Data;
        Title = source.Kind == Kind.Person ? "Profile" : source.Kind.ToString();
        BackgroundColor = Theme.Base;
        Content = new ScrollView { Content = body };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (loaded) return;
        loaded = true;
        await Run(Refresh);
    }

    private async Task Run(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        body.IsEnabled = false;
        try { await action(); }
        catch (ApiError ex) when (ex.Status == 401) { await expired(); }
        catch (Exception ex)
        {
            feedback.Text = MainPage.Explain(ex);
            if (Navigation.NavigationStack.LastOrDefault() == this)
                await DisplayAlertAsync("VRCX", MainPage.Explain(ex), "OK");
        }
        finally { body.IsEnabled = true; busy = false; }
    }

    private void Button(string caption, Func<Task> action, bool primary = false)
    {
        var button = Theme.Action(caption, primary);
        button.Clicked += async (_, _) => await Run(action);
        body.Add(button);
    }

    private void Note(string label, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        body.Add(Theme.Text(label, 13, Theme.Mint, true));
        body.Add(Theme.Text(value));
    }

    private async Task Refresh()
    {
        body.Clear();
        feedback.Text = "Loading…";
        body.Add(feedback);
        var row = source;
        if (row.Kind is Kind.Person or Kind.World or Kind.Avatar or Kind.Group)
        {
            if (row.Kind == Kind.Person && ObjectId == api.UserId)
            {
                await api.RefreshMe();
                data = api.Me;
            }
            else data = (await api.Send(Section.Endpoint(row.Kind, ObjectId))).AsObject();
            row = Row.From(row.Kind, data);
        }
        body.Clear();
        feedback.Text = "";
        if (row.Picture.Length > 0)
        {
            var image = new Image { HeightRequest = 180, Aspect = Aspect.AspectFill };
            image.SetBinding(Image.SourceProperty, new Binding(nameof(Row.Picture), source: row, converter: new Thumbnail(() => api)));
            body.Add(Theme.Card(image, 0));
        }
        body.Add(Theme.Text(row.Title, 26, bold: true));
        if (row.Detail.Length > 0) body.Add(Theme.Text(row.Detail, 15, Theme.Muted));
        body.Add(feedback);
        Note("About", data.First("bio", "description"));
        if (row.Kind is Kind.Person or Kind.World or Kind.Avatar)
            Button("PC memo", () => OpenMemo(row));
        switch (row.Kind)
        {
            case Kind.Person: Person(); break;
            case Kind.World: World(); break;
            case Kind.Avatar: Avatar(); break;
            case Kind.Group: Group(); break;
            case Kind.Event: Event(); break;
            case Kind.Instance: Location(row.Id); break;
            case Kind.Post: Link("Author", Kind.Person, data.Text("authorId")); break;
            case Kind.Notification:
            case Kind.Notice: Notification(); break;
            case Kind.Moderation:
                Link("View profile", Kind.Person, data.Text("targetUserId"));
                Button("Undo " + data.Text("type"), () => Change("Undo this moderation?", "auth/user/unplayermoderate", "PUT",
                    new() { ["moderated"] = data.Text("targetUserId"), ["type"] = data.Text("type") }, close: true));
                break;
        }
        if (row.Kind is Kind.World or Kind.Avatar or Kind.Group or Kind.Person)
        {
            var segment = row.Kind == Kind.Person ? "user" : row.Kind.ToString().ToLowerInvariant();
            var link = $"https://vrchat.com/home/{segment}/{ObjectId}";
            Button("Open in browser", async () => await Browser.Default.OpenAsync(link));
            Button("Share link", () => Share.Default.RequestAsync(new ShareTextRequest { Title = row.Title, Uri = link }));
        }
        Button("Copy ID", async () => { await Clipboard.Default.SetTextAsync(row.Id); feedback.Text = "ID copied."; });
        Button("Refresh", Refresh);
    }

    private async Task OpenMemo(Row row)
    {
        var state = await PhoneStore.Load();
        if (state.Code.Length == 0)
        {
            if (await DisplayAlertAsync("Pair your PC", "Connect to your PC library first, then reopen the memo.", "Pair", "Cancel"))
                await Navigation.PushAsync(new HomePage(api.UserId));
            return;
        }
        if (state.Library.Data.Account != api.UserId)
            throw new InvalidDataException("This PC library belongs to another account.");
        var kind = row.Kind == Kind.Person ? "Friend" : row.Kind.ToString();
        var item = state.Library.Data.Entries.Find(e => e.Kind == kind && e.Id == row.Id)
            ?? new VRCX.Sync.Entry(kind, row.Id, row.Title, row.Detail, "", "");
        var draft = state.Library.Pending.Find(e => e.Kind == kind && e.Id == row.Id);
        await Navigation.PushAsync(new MemoPage(item, draft, async edit =>
        {
            await state.SaveEdit(edit, item);
            feedback.Text = "Memo saved. Open PC to sync.";
        }));
    }

    private async Task Change(string question, string path, string method = "POST", JsonObject? payload = null,
        bool reload = false, bool close = false)
    {
        if (!await DisplayAlertAsync(question, source.Title, "Confirm", "Cancel")) return;
        await api.Send(path, method, payload);
        if (close && Navigation.NavigationStack.LastOrDefault() == this) await Navigation.PopAsync();
        else if (reload) await Refresh();
        feedback.Text = "Saved on VRChat.";
        await changed();
    }

    private Task Show(Row row) => Navigation.PushAsync(new DetailPage(api, row, expired, changed));

    private void Link(string title, Kind kind, string id)
    {
        if (id.Length > 0) Button(title, () => Show(new(kind, id, title, "", "", new())));
    }

    private void Related(string caption, Section page)
    {
        Button(caption, () => Navigation.PushAsync(new RelatedPage(api, page, Show, expired)));
    }

    private void Person()
    {
        Note("Last seen", LocalTime(data.First("last_activity", "last_login")));
        Note("Platform", data.Text("last_platform"));
        if (data["bioLinks"] is JsonArray links) Note("Links", string.Join("\n", links));
        if (data["tags"] is JsonArray tags)
        {
            var ranks = new[] { ("system_trust_veteran", "Trusted"), ("system_trust_trusted", "Known"),
                ("system_trust_known", "User"), ("system_trust_basic", "New user") };
            Note("Trust", ranks.FirstOrDefault(pair => tags.Any(t => t?.ToString() == pair.Item1)).Item2 ?? "Visitor");
        }
        if (ObjectId == api.UserId)
        {
            Note("Friends", Join(Count("onlineFriends", "online"), Count("activeFriends", "active"), Count("friends", "total")));
            Button("Change status", Status, true);
            Button("Status presets", Presets);
            Button("Edit bio", async () =>
            {
                var bio = await DisplayPromptAsync("Edit bio", "Your public VRChat bio", "Review", "Cancel",
                    initialValue: data.Text("bio"), maxLength: 512);
                if (bio != null) await Change("Publish this bio?", $"users/{ObjectId}", "PUT", new() { ["bio"] = bio }, reload: true);
            });
            Link("Current avatar", Kind.Avatar, data.Text("currentAvatar"));
            Link("Fallback avatar", Kind.Avatar, data.Text("fallbackAvatar"));
        }
        else
        {
            Note("Private VRChat note", data.Text("note"));
            Button("Edit VRChat note", async () =>
            {
                var text = await DisplayPromptAsync("Private note", "Only you can see this on VRChat. Clear the note to remove it.",
                    "Review", "Cancel", initialValue: data.Text("note"), maxLength: 256);
                if (text != null) await Change("Save your private note?", "userNotes", payload:
                    new() { ["targetUserId"] = ObjectId, ["note"] = text }, reload: true);
            });
            Button("Manage friendship", Friendship);
            if (data.Flag("isFriend") || (api.Me["friends"] is JsonArray friends && friends.Any(f => f?.ToString() == ObjectId)))
            {
                Button("Request invite", () => Change("Send an invite request?", $"requestInvite/{ObjectId}"));
                Button("Invite to my instance", () => Invite(ObjectId));
                Favorites("friend");
            }
            Button("Mute or block", Moderate);
            Related("Mutual friends", new("Mutual friends", Kind.Person, $"users/{ObjectId}/mutuals/friends"));
            Related("Mutual groups", new("Mutual groups", Kind.Group, $"users/{ObjectId}/mutuals/groups"));
        }
        Location(data.Text("location"));
        Related("Groups", new("Groups", Kind.Group, $"users/{ObjectId}/groups", Paged: false));
        Related("Created worlds", new("Created worlds", Kind.World, $"worlds?userId={ObjectId}"));
    }

    private string Count(string key, string label) => data[key] is JsonArray values ? $"{values.Count} {label}" : "";

    private async Task Status()
    {
        var options = new[] { "active", "join me", "ask me", "busy" };
        var choice = await DisplayActionSheetAsync("Social status", "Cancel", null, options);
        if (!options.Contains(choice)) return;
        var description = await DisplayPromptAsync("Status message", "Shown to other users", "Review", "Cancel",
            initialValue: data.Text("statusDescription"), maxLength: 32);
        if (description != null) await Change("Update your status?", $"users/{ObjectId}", "PUT",
            new() { ["status"] = choice, ["statusDescription"] = description }, reload: true);
    }

    private async Task Presets()
    {
        var key = "vrcx.presets." + api.UserId;
        var saved = JsonNode.Parse(await SecureStorage.Default.GetAsync(key) ?? "[]")!.AsArray();
        var labels = saved.Select((p, index) => $"{index + 1}. {Join(p.Text("status"), p.Text("statusDescription"))}").ToArray();
        var options = labels.Append("Save current status").ToArray();
        var selected = await DisplayActionSheetAsync("Status presets on this phone", "Cancel", null, options);
        if (selected == "Save current status")
        {
            if (saved.Count >= 12) { feedback.Text = "Remove a preset before adding another."; return; }
            saved.Add(new JsonObject { ["status"] = data.Text("status"), ["statusDescription"] = data.Text("statusDescription") });
        }
        else
        {
            var index = Array.IndexOf(labels, selected);
            if (index < 0) return;
            var choice = await DisplayActionSheetAsync(labels[index], "Cancel", "Delete preset", "Apply");
            if (choice == "Apply")
            {
                await Change("Apply this status?", $"users/{ObjectId}", "PUT", saved[index]!.AsObject(), reload: true);
                return;
            }
            if (choice != "Delete preset") return;
            saved.RemoveAt(index);
        }
        await SecureStorage.Default.SetAsync(key, saved.ToJsonString());
        feedback.Text = "Presets updated.";
    }

    private async Task Friendship()
    {
        var state = await api.Send($"user/{ObjectId}/friendStatus");
        if (state.Flag("isFriend")) await Change("Remove this friend?", $"auth/user/friends/{ObjectId}", "DELETE", reload: true);
        else if (state.Flag("outgoingRequest")) await Change("Cancel your request?", $"user/{ObjectId}/friendRequest", "DELETE");
        else if (state.Flag("incomingRequest")) feedback.Text = "Open Inbox → Requests to accept or decline.";
        else await Change("Send a friend request?", $"user/{ObjectId}/friendRequest");
    }

    private async Task Moderate()
    {
        var action = await DisplayActionSheetAsync("Manage user", "Cancel", "Block", "Mute", "Unmute", "Unblock");
        if (action is not ("Block" or "Mute" or "Unmute" or "Unblock")) return;
        var remove = action.StartsWith("Un");
        await Change(action + " this user?", remove ? "auth/user/unplayermoderate" : "auth/user/playermoderations",
            remove ? "PUT" : "POST", new() { ["moderated"] = ObjectId,
                ["type"] = action.EndsWith("lock") ? "block" : "mute" });
    }

    private async Task Invite(string receiver)
    {
        await api.RefreshMe();
        var location = api.Me.Text("location");
        if (!ValidLocation(location)) { feedback.Text = "Join an instance in VRChat first."; return; }
        var world = await api.Send(Section.Endpoint(Kind.World, location.Split(':')[0]));
        await Change($"Invite to {world.Text("name")}?", $"invite/{Api.Id(receiver)}", payload: new()
            { ["instanceId"] = location, ["worldId"] = location, ["worldName"] = world.Text("name") });
    }

    private void Favorites(string type)
    {
        Button("Manage favorites", async () =>
        {
            var groups = (await api.Send($"favorite/groups?type={type}&n=100")).AsArray()
                .OfType<JsonObject>().Where(g => g.Text("type") == type && g.Text("ownerId") == api.UserId).ToArray();
            var labels = groups.Select(g => Join(g.Text("displayName"), g.Text("name"))).ToArray();
            var choice = await DisplayActionSheetAsync("Choose a favorite group", "Cancel", "Remove favorite", labels);
            if (choice == "Remove favorite") await Change("Remove from favorites?", $"favorites/{ObjectId}", "DELETE");
            else if (Array.IndexOf(labels, choice) is var index && index >= 0)
                await Change($"Add to {choice}?", "favorites", payload: new()
                    { ["type"] = type, ["favoriteId"] = ObjectId, ["tags"] = new JsonArray(groups[index].Text("name")) });
        });
    }
}
