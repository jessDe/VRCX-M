using VRCX.Sync;
using Item = VRCX.Sync.Entry;

namespace VRCX.Mobile;

internal sealed class HomePage : ContentPage
{
    private sealed record Row(string Name, string Subtitle, string Badge, Item? Item);

    private readonly Label status = Theme.Text("Opening library…", 13, Theme.Muted);
    private readonly Label count = Theme.Text("", 13, Theme.Muted, true);
    private readonly Button sync = Theme.Action("Sync", true);
    private readonly Button settings = Theme.Action("PC");
    private readonly SearchBar search = new()
    {
        Placeholder = "Search names, groups and memos", TextColor = Theme.Ink,
        PlaceholderColor = Theme.Muted, CancelButtonColor = Theme.Mint, BackgroundColor = Colors.Transparent
    };
    private readonly CollectionView list = new()
    {
        SelectionMode = SelectionMode.Single,
        ItemsLayout = new LinearItemsLayout(ItemsLayoutOrientation.Vertical) { ItemSpacing = 8 },
        EmptyView = Theme.Text("No matching records", 15, Theme.Muted),
        ItemTemplate = new DataTemplate(CreateRow)
    };
    private readonly HorizontalStackLayout filters = new() { Spacing = 7 };
    private readonly Grid library = new()
    {
        RowDefinitions = { new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto),
            new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Star) },
        RowSpacing = 12, Padding = new Thickness(18, 12, 18, 0)
    };
    private PhoneState state = PhoneState.Empty;
    private string selected = "People";
    private bool busy;
    private bool loaded;
    private bool failedLoad;
    private IDispatcherTimer? timer;
    private CancellationTokenSource? exchange;

    private readonly string? account;

    internal HomePage(string? account = null)
    {
        this.account = account;
        Title = "PC library";
        BackgroundColor = Theme.Base;
        SafeAreaEdges = SafeAreaEdges.All;
        library.Add(Theme.Line(Theme.Text("Library", 24, bold: true),
            new HorizontalStackLayout { Spacing = 8, Children = { settings, sync } }));
        library.Add(status, 0, 1);
        library.Add(Theme.Card(search, 2), 0, 2);
        library.Add(new ScrollView { Orientation = ScrollOrientation.Horizontal, Content = filters,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Never }, 0, 3);
        library.Add(count, 0, 4);
        library.Add(list, 0, 5);
        Content = library;
        foreach (var name in new[] { "People", "Worlds", "Avatars", "Favorites", "Memos", "Pending", "Activity" })
        {
            var button = Theme.Action(name);
            button.Clicked += (_, _) => { selected = name; Render(); };
            filters.Add(button);
        }
        search.TextChanged += (_, _) => Render();
        sync.Clicked += async (_, _) => await Sync(state.Code);
        settings.Clicked += (_, _) => ShowPairing();
        list.SelectionChanged += async (_, args) =>
        {
            if (args.CurrentSelection.FirstOrDefault() is not Row row) return;
            list.SelectedItem = null;
            if (busy || row.Item == null) return;
            await Navigation.PushAsync(new MemoPage(row.Item, Draft(row.Item), SaveEdit));
        };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (!loaded)
        {
            SetBusy(true);
            try { state = await PhoneStore.Load(); }
            catch { failedLoad = true; }
            finally { SetBusy(false); }
            loaded = true;
            if (account != null && state.Code.Length > 0 && state.Library.Data.Account != account)
            {
                Content = Theme.Card(Theme.Text("The saved PC library belongs to another account. Sign out to open or forget it.", 16));
                return;
            }
            if (state.Code.Length == 0) ShowPairing();
            else { ShowLibrary(); await Sync(state.Code); }
        }
        timer ??= CreateTimer();
        timer.Start();
    }

    private IDispatcherTimer CreateTimer()
    {
        var clock = Dispatcher.CreateTimer();
        clock.Interval = TimeSpan.FromMinutes(2);
        clock.Tick += async (_, _) =>
        {
            if (Content == library && !busy && Navigation.NavigationStack.LastOrDefault() == this)
                await Sync(state.Code);
        };
        return clock;
    }

    protected override void OnDisappearing()
    {
        timer?.Stop();
        exchange?.Cancel();
        base.OnDisappearing();
    }

    private static View CreateRow()
    {
        var name = Theme.Text("", 16, bold: true);
        name.LineBreakMode = LineBreakMode.TailTruncation;
        name.SetBinding(Label.TextProperty, nameof(Row.Name));
        var detail = Theme.Text("", 13, Theme.Muted);
        detail.MaxLines = 2;
        detail.LineBreakMode = LineBreakMode.TailTruncation;
        detail.SetBinding(Label.TextProperty, nameof(Row.Subtitle));
        var badge = Theme.Text("", 12, Theme.Mint, true);
        badge.SetBinding(Label.TextProperty, nameof(Row.Badge));
        return Theme.Card(Theme.Line(new VerticalStackLayout { Spacing = 4, Children = { name, detail } }, badge), 14);
    }

    private Edit? Draft(Item item) =>
        state.Library.Pending.Find(e => e.Kind == item.Kind && e.Id == item.Id);

    private void Render()
    {
        foreach (var tab in filters.Children.OfType<Button>())
        {
            tab.BackgroundColor = tab.Text == selected ? Theme.Mint : Theme.Panel;
            tab.TextColor = tab.Text == selected ? Theme.Base : Theme.Ink;
        }
        var term = search.Text?.Trim() ?? "";
        bool Matches(string text) => text.Contains(term, StringComparison.OrdinalIgnoreCase);
        var rows = new List<Row>();
        if (selected == "Activity")
        {
            foreach (var activity in state.Library.Data.Recent)
            {
                if (!Matches(activity.Name) && !Matches(activity.Event)) continue;
                var when = DateTimeOffset.TryParse(activity.Date, out var date)
                    ? date.ToLocalTime().ToString("g") : activity.Date;
                rows.Add(new(activity.Name, $"{activity.Event}  ·  {when}", "", null));
            }
        }
        else
        {
            foreach (var item in state.Library.Data.Entries)
            {
                var draft = Draft(item);
                var memo = draft?.Text ?? item.Memo;
                var include = selected switch
                {
                    "People" => item.Kind == "Friend",
                    "Worlds" => item.Kind == "World",
                    "Avatars" => item.Kind == "Avatar",
                    "Favorites" => item.Groups.Length > 0,
                    "Memos" => memo.Length > 0,
                    "Pending" => draft != null,
                    _ => false
                };
                if (!include || !(Matches(item.Name) || Matches(item.Id) || Matches(item.Groups) ||
                    Matches(item.Detail) || Matches(memo))) continue;
                var subtitle = new[] { memo, item.Groups, item.Detail, item.Id }.First(s => s.Length > 0);
                var badge = draft != null ? (draft.Original == item.Memo ? "Queued" : "Review")
                    : item.Groups.Length > 0 ? "★" : "›";
                rows.Add(new(item.Name, subtitle, badge, item));
            }
        }
        count.Text = $"{selected.ToUpperInvariant()}   {rows.Count:N0}";
        list.ItemsSource = rows;
    }

    private void ShowLibrary()
    {
        Content = library;
        var pending = state.Library.Pending.Count;
        status.Text = $"Synced {state.Library.Updated.ToLocalTime():g}   ·   {pending} pending";
        status.TextColor = pending == 0 ? Theme.Muted : Theme.Amber;
        Render();
    }

    private async Task SaveEdit(Edit edit)
    {
        state = await state.SaveEdit(edit);
        ShowLibrary();
    }

    private void SetBusy(bool value)
    {
        busy = value;
        sync.IsEnabled = settings.IsEnabled = !value;
        sync.Text = value ? "Syncing…" : "Sync";
    }

    private async Task Sync(string code, Label? feedback = null)
    {
        if (busy) return;
        SetBusy(true);
        var message = feedback ?? status;
        message.Text = "Connecting to PC…";
        message.TextColor = Theme.Muted;
        try
        {
            exchange = new();
            var pc = Pairing.Parse(code);
            var merge = account != null && pc.SupportsMerge;
            if (account != null && account != pc.Account)
                throw new InvalidDataException("Pair the same account that is signed in on this phone.");
            if (state.Code != code || (merge && !state.MergeEnabled))
            {
                PhoneStore.CheckAccount(state, pc.Account);
                if (!pc.IsServer && state.Server != null)
                    throw new InvalidDataException("Forget the Docker pairing before switching to a direct PC connection.");
                if (!await PairingScanner.Confirm(this, pc, merge || pc.IsServer)) return;
                if (pc.IsServer)
                {
                    await Navigation.NavigationStack.OfType<MainPage>().First().SwitchServer(code);
                    return;
                }
            }
            message.Text = merge ? "Merging history and library…" : "Updating PC library…";
            state = await PhoneStore.Synchronize(account, code, exchange.Token);
            var result = state.Library;
            ShowLibrary();
            if (result.Pending.Count > 0)
            {
                status.Text = $"{result.Pending.Count} changed on PC. Open Pending to review.";
                status.TextColor = Theme.Amber;
            }
        }
        catch (Exception ex)
        {
            message.TextColor = Theme.Amber;
            message.Text = ex switch
            {
                FormatException => "Paste the complete VRCX pairing code.",
                InvalidDataException => ex.Message,
                System.Security.Cryptography.CryptographicException => "Could not access encrypted storage.",
                _ => "Offline. Check your connection and PC or server, or replace the code. Your saved changes stay here."
            };
        }
        finally { SetBusy(false); }
    }

    private void ShowPairing()
    {
        var paired = state.Code.Length > 0;
        var input = new Microsoft.Maui.Controls.Entry
        {
            Placeholder = "Paste pairing code", PlaceholderColor = Theme.Muted,
            TextColor = Theme.Ink, IsPassword = true, MaxLength = 512,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        };
        var scan = Theme.Action("Scan PC or server QR", true);
        var connect = Theme.Action(paired ? "Replace code and sync" : "Connect and sync");
        var cancel = Theme.Action("Back to library");
        var forget = Theme.Action("Forget PC and erase local data");
        var feedback = Theme.Text("", 14, Theme.Amber);
        var body = new VerticalStackLayout { Padding = new Thickness(24, 38), Spacing = 18 };
        body.Add(Theme.Text("VRCX   /   MOBILE", 14, Theme.Mint, true));
        body.Add(Theme.Text(paired ? "Your PC" : "Bring your library with you", 32, bold: true));
        if (paired) body.Add(Theme.Text(state.Library.Data.Account, 13, Theme.Muted));
        if (!failedLoad)
        {
            body.Add(Theme.Text("Choose your Docker server’s pairing QR, or start Mobile sync in PC Settings → Integrations.", 16));
            body.Add(Theme.Text(account == null ? "A Docker code connects to your server session. A PC code opens its library only."
                : "Scan a trusted device to merge history, favorites, tags and memos. You can also paste a code below.", 15, Theme.Muted));
            body.Add(scan);
            body.Add(Theme.Card(input, 10));
            body.Add(connect);
            body.Add(Theme.Text("Friends, favorites, memos and recent activity are saved on this device. Connecting sends any pending memo changes for this account.", 13, Theme.Muted));
            body.Add(feedback);
        }
        else body.Add(Theme.Text("Unable to open the encrypted library. Try restarting before erasing your data.", 16, Theme.Amber));
        if (paired) body.Add(cancel);
        if (paired || failedLoad) body.Add(forget);
        cancel.Clicked += (_, _) => ShowLibrary();
        scan.Clicked += async (_, _) =>
        {
            body.IsEnabled = false;
            try
            {
                var code = await PairingScanner.Scan(this);
                if (code != null) await Sync(code, feedback);
            }
            catch (Exception ex) { feedback.Text = MainPage.Explain(ex); }
            finally { body.IsEnabled = true; }
        };
        connect.Clicked += async (_, _) =>
        {
            body.IsEnabled = false;
            await Sync(input.Text?.Trim() ?? "", feedback);
            body.IsEnabled = true;
        };
        forget.Clicked += async (_, _) =>
        {
            if (!await DisplayAlertAsync("Forget PC?", "This permanently erases the phone’s copy and any unsent memos.", "Erase", "Cancel")) return;
            try
            {
                var wasServer = state.Server != null;
                await PhoneStore.Forget();
                if (wasServer)
                {
                    await Navigation.NavigationStack.OfType<MainPage>().First().SwitchServer(null);
                    return;
                }
                state = PhoneState.Empty;
                selected = "People";
                search.Text = "";
                Render();
                failedLoad = false;
                ShowPairing();
            }
            catch { await DisplayAlertAsync("Could not erase", "Check device storage and try again.", "OK"); }
        };
        Content = new ScrollView { Content = body };
    }
}
