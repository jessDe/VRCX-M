using System.Text.Json.Nodes;
using VRCX.Mobile.VRChat;
using VRCX.Sync;

namespace VRCX.Mobile;

internal sealed partial class MainPage
{
    private readonly List<Row> rows = [];
    private readonly List<(DateTimeOffset At, Row Row, bool Synced)> feed = [];
    private readonly Dictionary<string, string> known = [];
    private readonly Label connection = Theme.Text("○ Connecting", 12, Theme.Mint, true);
    private readonly Label summary = Theme.Text("", 13, Theme.Muted);
    private readonly Label heading = Theme.Text("Friends", 25, bold: true);
    private readonly HorizontalStackLayout chips = new() { Spacing = 7 };
    private readonly ScrollView chipStrip = new() { Orientation = ScrollOrientation.Horizontal, HorizontalScrollBarVisibility = ScrollBarVisibility.Never };
    private readonly Button more = Theme.Action("Load more");
    private readonly Button profile = Theme.Action("Me");
    private readonly Button reload = Theme.Action("Refresh");
    private readonly Button[] tabs = new[] { "Friends", "Explore", "Saved", "Inbox", "PC" }
        .Select(name => Theme.Action(name)).ToArray();
    private readonly SearchBar search = new()
    {
        PlaceholderColor = Theme.Muted, TextColor = Theme.Ink, CancelButtonColor = Theme.Mint,
        BackgroundColor = Colors.Transparent, IsSpellCheckEnabled = false
    };
    private readonly CollectionView list = new()
    {
        SelectionMode = SelectionMode.Single,
        ItemsLayout = new LinearItemsLayout(ItemsLayoutOrientation.Vertical) { ItemSpacing = 8 }
    };
    private CancellationTokenSource? loading;
    private Section? section;
    private int tab;
    private int offset;
    private string query = "";
    private Grid? hub;
    private bool opening;

    private void BuildHub()
    {
        if (hub != null) { Content = hub; return; }
        WireControls();
        var grid = new Grid
        {
            RowDefinitions = { new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto),
                new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) },
            RowSpacing = 10, Padding = new Thickness(16, 10, 16, 8)
        };
        var nav = new Grid { ColumnSpacing = 4 };
        foreach (var button in tabs)
        {
            nav.ColumnDefinitions.Add(new(GridLength.Star));
            nav.Add(button, nav.ColumnDefinitions.Count - 1);
        }
        var identity = new VerticalStackLayout { Spacing = 1 };
        identity.Add(heading);
        identity.Add(connection);
        grid.Add(Theme.Line(identity, new HorizontalStackLayout { Spacing = 6, Children = { reload, profile } }));
        grid.Add(Theme.Card(search, 1), 0, 1);
        grid.Add(chipStrip, 0, 2);
        grid.Add(summary, 0, 3);
        grid.Add(list, 0, 4);
        grid.Add(nav, 0, 5);
        Content = hub = grid;
    }

    private void WireControls()
    {
        chipStrip.Content = chips;
        more.Clicked += async (_, _) => await Load(true);
        more.Margin = new Thickness(0, 10);
        list.Footer = more;
        profile.Clicked += async (_, _) =>
        {
            if (active == null) return;
            string[] actions = active.Images == null
                ? ["My profile", "VRChat status", "PC library", "Use PC interface"]
                : ["My profile", "VRChat status", "PC library", "Image cache", "Use PC interface"];
            var action = await DisplayActionSheetAsync(active.Me.Text("displayName"), "Cancel", "Sign out", actions);
            if (active == null) return;
            if (action == "Image cache" && active.Images is { } images)
            {
                await EditImageCache(images);
                return;
            }
            if (action == "Use PC interface")
            {
                loading?.Cancel();
                var api = active;
                try { await api.RefreshMe(); }
                catch (ApiError ex) when (ex.Status == 401) { if (active == api) await Logout(true); return; }
                catch (Exception ex) { summary.Text = Explain(ex); return; }
                if (active == api) ShowSharedClient(api);
                return;
            }
            if (action == "My profile") await Open(Row.From(Kind.Person, active.Me));
            if (action == "Sign out") await Logout();
            if (action == "PC library") await SelectTab(4);
            if (action == "VRChat status")
            {
                try { await Browser.Default.OpenAsync("https://status.vrchat.com/"); }
                catch { summary.Text = "Open status.vrchat.com in your browser."; }
            }
        };
        for (var i = 0; i < tabs.Length; i++)
        {
            var index = i;
            var button = tabs[i];
            button.Padding = new Thickness(2, 8);
            button.FontSize = 12;
            button.MinimumWidthRequest = 0;
            button.Clicked += async (_, _) => await SelectTab(index);
        }
        list.SelectionChanged += async (_, args) =>
        {
            if (args.CurrentSelection.FirstOrDefault() is not Row row) return;
            list.SelectedItem = null;
            await Open(row);
        };
        reload.Clicked += async (_, _) => await Load();
        search.SearchButtonPressed += async (_, _) =>
        {
            var term = search.Text?.Trim() ?? "";
            if (term.Contains('_') && Section.FromId(term) is { } kind)
                await Open(new(kind, term, term, "", "", new()));
            else if (section?.Search.Length > 0) await Load();
        };
        search.TextChanged += (_, e) =>
        {
            if (section?.Search.Length == 0) Filter();
            else if (string.IsNullOrEmpty(e.NewTextValue) && query.Length > 0) _ = Load();
        };
    }

    private async Task EditImageCache(PairedImageCache images)
    {
        try
        {
            var usage = await images.Settings();
            if (active?.Images != images) return;
            var used = usage.UsedBytes is > 0 and < PairedImageCache.MiB
                ? $"{Math.Ceiling(usage.UsedBytes / 1024d)} KiB"
                : $"{usage.UsedBytes / (double)PairedImageCache.MiB:F1} MiB";
            var text = await DisplayPromptAsync("Local image cache",
                $"{used} stored on this device. Enter a limit in MiB. Use 0 to pause disk caching. " +
                "Older images are removed only when a new image needs space.",
                "Save", "Cancel", keyboard: Keyboard.Numeric, initialValue: usage.LimitMiB.ToString());
            if (text == null || active?.Images != images) return;
            if (!int.TryParse(text, out var value) || value is < 0 or > PairedImageCache.MaxLimitMiB)
            {
                await DisplayAlertAsync("Image cache", $"Enter a whole number from 0 to {PairedImageCache.MaxLimitMiB} MiB.", "OK");
                return;
            }
            await images.Settings(value);
        }
        catch (Exception) { await DisplayAlertAsync("Image cache", "Couldn’t access the local cache. Try again.", "OK"); }
    }

    private View CreateRow()
    {
        var title = Theme.Text("", 16, bold: true);
        title.LineBreakMode = LineBreakMode.TailTruncation;
        title.SetBinding(Label.TextProperty, nameof(Row.Title));
        var detail = Theme.Text("", 13, Theme.Muted);
        detail.MaxLines = 2;
        detail.LineBreakMode = LineBreakMode.TailTruncation;
        detail.SetBinding(Label.TextProperty, nameof(Row.Detail));
        var initials = Theme.Text("", 18, Theme.Mint, true);
        initials.HorizontalTextAlignment = TextAlignment.Center;
        initials.SetBinding(Label.TextProperty, nameof(Row.Initial));
        var image = new Image { Aspect = Aspect.AspectFill, HeightRequest = 50, WidthRequest = 50 };
        image.SetBinding(Image.SourceProperty, nameof(Row.Picture), converter: new Thumbnail(() => active));
        var photo = Theme.Card(new Grid { Children = { initials, image } }, 0);
        photo.BackgroundColor = Theme.Base;
        photo.HeightRequest = photo.WidthRequest = 50;
        var grid = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, ColumnSpacing = 12 };
        grid.Add(photo);
        grid.Add(new VerticalStackLayout { VerticalOptions = LayoutOptions.Center, Spacing = 3, Children = { title, detail } }, 1);
        return Theme.Card(grid, 12);
    }

    private async Task SelectTab(int index)
    {
        if (active == null || opening) return;
        if (index == 4)
        {
            await Navigation.PushAsync(new HomePage(active.UserId));
            return;
        }
        tab = index;
        if (index == 3) tabs[3].Text = "Inbox";
        heading.Text = tabs[tab].Text;
        for (var i = 0; i < tabs.Length; i++)
        {
            tabs[i].BackgroundColor = i == index ? Theme.Mint : Theme.Panel;
            tabs[i].TextColor = i == index ? Theme.Base : Theme.Ink;
        }
        var options = Section.For(tab, active.UserId);
        chips.Clear();
        foreach (var option in options)
        {
            var button = Theme.Action(option.Label);
            button.Clicked += async (_, _) => await Choose(option);
            chips.Add(button);
        }
        _ = chipStrip.ScrollToAsync(0, 0, false);
        await Choose(options[0]);
    }

    private async Task Choose(Section choice)
    {
        section = choice;
        query = "";
        search.Text = "";
        search.Placeholder = choice.Search.Length > 0 ? $"Search {choice.Label.ToLowerInvariant()} or enter an ID" : "Filter loaded records or enter an ID";
        foreach (var chip in chips.Children.OfType<Button>())
            chip.TextColor = chip.Text == choice.Label ? Theme.Mint : Theme.Muted;
        await Load();
    }

    private async Task Load(bool append = false)
    {
        if (active is not { } api || section is not { } page) return;
        loading?.Cancel();
        var ct = (loading = new()).Token;
        more.IsVisible = false;
        if (!append)
        {
            rows.Clear();
            list.ItemsSource = null;
            offset = 0;
            query = page.Search.Length > 0 ? search.Text?.Trim() ?? "" : "";
        }
        summary.TextColor = Theme.Muted;
        if (page.Kind == Kind.Activity) { Filter(); return; }
        if (query == "" && page.Search.Length > 0 && page.Kind is Kind.Person or Kind.Group)
        {
            summary.Text = "Enter a name and press Search, or paste a VRChat ID.";
            return;
        }
        summary.Text = "Loading…";
        try
        {
            var data = await api.Send(page.Query(query, offset), ct: ct);
            if (ct.IsCancellationRequested) return;
            var batch = page.Parse(data);
            offset += batch.Count;
            foreach (var item in batch)
            {
                var row = item;
                if (page.Path == "favorites?type=friend")
                {
                    var id = item.Data.Text("favoriteId");
                    row = item with { Id = id, Title = known.GetValueOrDefault(id, id),
                        Detail = item.Data["tags"] is JsonArray tags ? string.Join(", ", tags) : "Favorite friend" };
                }
                else if (row.Kind == Kind.Person) known[row.Id] = row.Title;
                if (row.Id.Length > 0 && !rows.Any(existing => existing.Id == row.Id)) rows.Add(row);
            }
            more.IsVisible = page.Paged && batch.Count >= Section.Size;
            Filter();
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            if (ex is ApiError { Status: 401 }) { await Logout(true); return; }
            summary.TextColor = Theme.Amber;
            summary.Text = Explain(ex);
            more.IsVisible = append;
        }
    }

    private void Filter()
    {
        var isFeed = section?.Kind == Kind.Activity;
        IEnumerable<Row> source = isFeed ? feed.Select(item => item.Row) : rows;
        var term = section?.Search.Length == 0 ? search.Text?.Trim() ?? "" : "";
        var matches = source.Where(row => (row.Title + " " + row.Detail + " " + row.Id)
            .Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        list.ItemsSource = matches;
        summary.Text = matches.Count == 0 ? (isFeed ? "Friend activity will appear here while VRCX is open." : "No results")
            : $"{matches.Count:N0}  ·  {section?.Label}   /   {active?.Me.Text("displayName")}";
    }

    // The fallback UI receives the same raw pipeline as the shared interface.
    // Only show presence and friendship changes after Docker has confirmed them.
    private void RefreshDockerActivity(VRCX.Sync.Snapshot snapshot)
    {
        var users = snapshot.Entries.Where(x => x.Kind == "Friend")
            .GroupBy(x => x.Name).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().Id);
        feed.RemoveAll(x => x.Synced);
        foreach (var item in snapshot.Recent)
        {
            if (item.Event is not ("Online" or "Offline" or "Friend" or "Unfriend") ||
                !DateTimeOffset.TryParse(item.Date, out var time)) continue;
            var detail = Fields.Join(time.ToLocalTime().ToString("g"), item.Event);
            feed.Add((time, new Row(Kind.Activity, users.GetValueOrDefault(item.Name, ""), item.Name, detail, "", new()), true));
        }
        feed.Sort((a, b) => b.At.CompareTo(a.At));
        if (feed.Count > 200) feed.RemoveRange(200, feed.Count - 200);
        if (section?.Kind == Kind.Activity) Filter();
    }

    private void Receive(FeedEvent item)
    {
        var name = item.Name.Length > 0 ? item.Name : known.GetValueOrDefault(item.UserId, "VRChat");
        if (item.Name.Length > 0 && item.UserId.Length > 0) known[item.UserId] = item.Name;
        if (active?.Server == null || item.Type is not ("friend-online" or "friend-offline" or "friend-active"
            or "friend-add" or "friend-delete"))
        {
            feed.Insert(0, (DateTimeOffset.Now,
                new Row(Kind.Activity, item.UserId, name, Fields.Join(item.Time, item.Message), "", new()), false));
            if (feed.Count > 200) feed.RemoveAt(feed.Count - 1);
        }
        if (item.Type.StartsWith("notification") && tab != 3) tabs[3].Text = "Inbox •";
        if (section?.Kind == Kind.Activity) Filter();
        if (tab == 0 && section?.Kind == Kind.Person && item.Type is "friend-online" or "friend-offline" or "friend-active" or "friend-delete")
        {
            var offline = section.Label == "Offline";
            rows.RemoveAll(r => r.Id == item.UserId);
            if (item.Type != "friend-delete" && offline == (item.Type == "friend-offline"))
                rows.Insert(0, new(Kind.Person, item.UserId, name, item.Message, "", new()));
            Filter();
        }
    }

    private async Task Open(Row row)
    {
        if (opening || active == null) return;
        opening = true;
        try
        {
            if (row.Kind is Kind.Activity or Kind.Note)
            {
                if (!row.Id.StartsWith("usr_")) return;
                row = row with { Kind = Kind.Person };
            }
            var api = active;
            var detail = new DetailPage(api, row, () => active == api ? Logout(true) : Task.CompletedTask,
                () => active == api ? Load() : Task.CompletedTask);
            await Navigation.PushAsync(detail);
        }
        finally { opening = false; }
    }
}

internal sealed class Thumbnail(Func<Api?> current) : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
    {
        if (value is not string text || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || !Api.IsImageUrl(uri)) return null;
        return ImageSource.FromStream(async ct =>
        {
            try
            {
                if (current() is not { } api) return Stream.Null;
                var bytes = api.Server != null
                    ? (await api.ServerImage(uri, ct)).Data
                    : await Images.GetByteArrayAsync(uri, ct);
                return new MemoryStream(bytes, writable: false);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ApiError
                or ObjectDisposedException or VRCX.Sync.PairingAccessException)
            {
                return Stream.Null;
            }
        });
    }

    // Image redirects must never carry the authenticated API session.
    private static readonly HttpClient Images = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { UseCookies = false, MaxConnectionsPerServer = 4 })
        {
            Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 8 * 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(Api.Agent);
        return client;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}
