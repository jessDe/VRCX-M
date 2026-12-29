using VRCX.Mobile.VRChat;
using VRCX.Sync;

namespace VRCX.Mobile;

internal sealed partial class MainPage : ContentPage
{
    private const string SessionKey = "vrcx.vrchat.auth";
    private Api? active;
    private CancellationTokenSource? login;
    private DockerReconnect? reconnect;
    private CancellationTokenSource? pipeline;
    private InstanceSnapshot? instanceTimes;
    private long instanceTimesReceived;
    private CancellationTokenSource? autoSync;
    private bool foreground = true;
    private bool visible = true;
    private bool started;
    private DateTimeOffset displayedSync;
    private bool dockerPaired;

    internal MainPage()
    {
        list.ItemTemplate = new DataTemplate(CreateRow);
        NavigationPage.SetHasNavigationBar(this, false);
        BackgroundColor = Theme.Base;
        SafeAreaEdges = SafeAreaEdges.All;
        Content = Theme.Text("Opening VRCX…", 18, Theme.Mint);
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        visible = true;
        if (foreground) reconnect?.Resume();
        if (started) { StartAutoSync(); return; }
        started = true;
        await Restore();
    }

    protected override void OnDisappearing()
    {
        visible = false;
        reconnect?.Pause();
        autoSync?.Cancel();
        base.OnDisappearing();
    }

    private void StartAutoSync()
    {
        autoSync?.Cancel();
        if (!foreground || active == null || (renderer != null && !mounted) ||
            Navigation.NavigationStack.LastOrDefault() != this) return;
        autoSync = new();
        _ = RefreshLibrary(active.UserId, autoSync.Token);
    }

    private async Task RefreshLibrary(string user, CancellationToken ct)
    {
        var retrySeconds = 5;
        while (!ct.IsCancellationRequested)
        {
            var nextSync = TimeSpan.FromMinutes(2);
            try
            {
                var state = await PhoneStore.Synchronize(user, null, ct);
                if (ct.IsCancellationRequested) return;
                retrySeconds = 5;
                if (active?.Server != null && state.Library.Data.Account == user && renderer == null)
                    RefreshDockerActivity(state.Library.Data);
                Emit("feedOwner", state.MergeEnabled && state.Library.Data.Account == user
                    ? new System.Text.Json.Nodes.JsonObject { ["account"] = user, ["until"] = state.Library.FeedUntil }
                    : null);
                // A recent manual sync may have satisfied this refresh. Schedule
                // the next check relative to that response, not the page opening.
                var age = DateTimeOffset.UtcNow - state.Library.Updated;
                if (state.Library.Data.FeedTracking && age > TimeSpan.Zero && age < TimeSpan.FromMinutes(1))
                    nextSync -= age;
                if (state.MergeEnabled && state.Library.Data.Account == user && state.Library.Updated != displayedSync && mounted)
                {
                    displayedSync = state.Library.Updated;
                    Emit("merged", null);
                }
                tabs[4].Text = state.Library.Data.Account == user && state.Library.Pending.Count > 0 ? "PC •" : "PC";
                foreach (var item in state.Library.Data.Entries)
                    if (state.Library.Data.Account == user && item.Kind == "Friend") known.TryAdd(item.Id, item.Name);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                Emit("feedOwner", null);
                tabs[4].Text = "PC !";
                if (active?.Server != null)
                {
                    nextSync = TimeSpan.FromSeconds(retrySeconds);
                    retrySeconds = Math.Min(30, retrySeconds * 2);
                }
            }
            catch (Exception) { return; }
            Emit("sync", tabs[4].Text?[2..]);
            Emit("library", null);
            try { await Task.Delay(nextSync, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal static string Explain(Exception ex) => ex switch
    {
        ApiError or InvalidDataException or PairingAccessException => ex.Message,
        OperationCanceledException => "The request timed out. Try again.",
        HttpRequestException => "Couldn’t reach VRChat. Check your connection and try again.",
        _ => "Couldn’t complete this action. Please try again."
    };

    private async Task Restore(bool requireDocker = false)
    {
        login?.Cancel();
        var cts = login = new();
        Api? api = null;
        try
        {
            var saved = await PhoneStore.Load();
            cts.Token.ThrowIfCancellationRequested();
            dockerPaired = saved.Server != null;
            if (saved.Server is { } server)
            {
                PhoneStore.CheckAccount(saved, server.Account);
                if (!saved.MergeEnabled) { Welcome(); return; }
                api = new Api(server);
                await ConnectDocker(api, cts.Token);
            }
            else
            {
                if (requireDocker) { Welcome(); return; }
                var token = await SecureStorage.Default.GetAsync(SessionKey);
                cts.Token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(token)) { Welcome(); return; }
                api = new Api();
                await api.Restore(token, cts.Token);
            }
            await Enter(api, cts.Token);
        }
        catch (Exception ex) when (!cts.IsCancellationRequested)
        {
            if (ex is ApiError { Status: 401 }) SecureStorage.Default.Remove(SessionKey);
            Welcome(Explain(ex), !dockerPaired && ex is not ApiError { Status: 401 });
        }
        catch (Exception) when (cts.IsCancellationRequested) { }
        finally { if (active != api) api?.Dispose(); }
    }

    private async Task ConnectDocker(Api api, CancellationToken ct)
    {
        var pending = reconnect = new DockerReconnect();
        if (!foreground || !visible) pending.Pause();
        var message = Theme.Text("Connecting to Docker…", 15, Theme.Muted);
        var retry = Theme.Action("Retry now", true);
        var library = Theme.Action("Open PC library");
        var cancel = Theme.Action("Cancel");
        retry.Clicked += (_, _) => pending.RetryNow();
        library.Clicked += async (_, _) =>
        {
            if (!ct.IsCancellationRequested && reconnect == pending)
                await Navigation.PushAsync(new HomePage());
        };
        cancel.Clicked += (_, _) =>
        {
            if (!ct.IsCancellationRequested && reconnect == pending) Welcome();
        };
        var panel = new VerticalStackLayout
        {
            Padding = new Thickness(24, 42), Spacing = 16, MaximumWidthRequest = 460,
            HorizontalOptions = LayoutOptions.Center,
            Children = { Theme.Text("Connecting to Docker", 23, bold: true),
                Theme.Text(api.Server!.Address), message, retry, library, cancel }
        };
        Content = new ScrollView { Content = panel };
        try
        {
            await pending.Run(api.RefreshMe, (error, seconds) =>
            {
                retry.IsEnabled = error != null;
                message.Text = error == null ? "Checking the VRChat session…"
                    : $"{Explain(error)} Retrying automatically in {seconds} seconds.";
            }, ct);
            panel.IsEnabled = false;
        }
        finally
        {
            if (reconnect == pending) reconnect = null;
        }
    }

    private void Welcome(string feedback = "", bool retry = false)
    {
        login?.Cancel();
        var body = new VerticalStackLayout { Padding = new Thickness(24, 42), Spacing = 16,
            MaximumWidthRequest = 460, HorizontalOptions = LayoutOptions.Center };
        body.Add(new Image
        {
            Source = ImageSource.FromStream(_ => FileSystem.OpenAppPackageFileAsync("vrcx.png")),
            HeightRequest = 64, WidthRequest = 64, HorizontalOptions = LayoutOptions.Center
        });
        var title = Theme.Text("Welcome to VRCX", 23, bold: true);
        title.HorizontalTextAlignment = TextAlignment.Center;
        body.Add(title);
        var scan = Theme.Action("Scan PC or server QR", true);
        var device = Theme.Action(dockerPaired ? "Connect to saved Docker server" : "Sign in with VRChat");
        var library = Theme.Action("Open PC library");
        var message = Theme.Text(feedback, 14, Theme.Amber);
        if (retry)
        {
            var resume = Theme.Action("Retry saved session");
            resume.Clicked += async (_, _) => { body.IsEnabled = false; await Restore(); };
            body.Add(resume);
        }
        body.Add(scan);
        body.Add(Theme.Text("Scan your Docker server’s pairing code or start Mobile sync in PC Settings → Integrations.", 14, Theme.Muted));
        scan.Clicked += async (_, _) =>
        {
            body.IsEnabled = false;
            try
            {
                var code = await PairingScanner.Scan(this);
                if (code == null) return;
                var pc = Pairing.Parse(code);
                if (!pc.SupportsMerge) throw new InvalidDataException("Update VRCX on the PC to use QR login.");
                PhoneStore.CheckAccount(await PhoneStore.Load(), pc.Account);
                if (!await PairingScanner.Confirm(this, pc, true)) return;
                message.Text = pc.IsServer ? "Connecting to Docker…" : "Contacting VRChat…";
                await SignIn(code);
            }
            catch (Exception ex) { message.Text = Explain(ex); }
            finally { body.IsEnabled = true; }
        };
        body.Add(device);
        body.Add(Theme.Text(dockerPaired
            ? "Docker handles VRChat requests. If it is offline you can still browse the saved library."
            : "Approve this device on vrchat.com in your browser. Your password stays with VRChat.", 14, Theme.Muted));
        body.Add(message);
        body.Add(Theme.Text("Database sync", 16, Theme.Ink, true));
        body.Add(library);
        body.Add(Theme.Text("Pair with a PC or browse your saved library offline. Signing out leaves this separate local library on the phone.", 14, Theme.Muted));
        library.Clicked += async (_, _) => await Navigation.PushAsync(new HomePage());
        device.Clicked += async (_, _) =>
        {
            device.IsEnabled = library.IsEnabled = false;
            body.IsEnabled = false;
            message.Text = dockerPaired ? "Connecting to Docker…" : "Requesting a device code…";
            await SignIn();
        };
        Content = new ScrollView { Content = body };
    }

    private async Task SignIn(string? pcCode = null)
    {
        login?.Cancel();
        var cts = login = new();
        var ct = cts.Token;
        Api? api = null;
        try
        {
            var saved = await PhoneStore.Load();
            ct.ThrowIfCancellationRequested();
            if (pcCode == null && saved.Server != null) pcCode = saved.Code;
            var pc = pcCode == null ? null : Pairing.Parse(pcCode);
            if (pc is { IsServer: true })
            {
                PhoneStore.CheckAccount(saved, pc.Account);
                api = new Api(pc);
                await ConnectDocker(api, ct);
                ct.ThrowIfCancellationRequested();
                await PhoneStore.Remember(pcCode!, api.UserId, ct);
                dockerPaired = true;
                await Enter(api, ct);
                return;
            }
            if (saved.Server != null)
                throw new InvalidDataException("Forget the Docker pairing in the library before switching to direct sign-in.");
            api = new Api();
            var device = await api.StartLogin(ct);
            if (pc is { IsServer: false })
            {
                try { await pc.RequestLogin(device.Code, ct); }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    throw new InvalidDataException("Could not request PC approval. Check Wi-Fi, leave Mobile sync open and scan again.");
                }
            }
            var body = new VerticalStackLayout { Padding = new Thickness(24, 42), Spacing = 18 };
            body.Add(Theme.Text("SIGN IN   /   VRCHAT", 14, Theme.Mint, true));
            body.Add(Theme.Text("Confirm your device", 30, bold: true));
            body.Add(Theme.Text(pc?.IsServer != false ? "Open VRChat, check that the code matches, and approve. Return here when you’re done."
                : "In Mobile sync on your PC, check that this code matches and approve within two minutes. Your phone will sign in and merge automatically."));
            body.Add(Theme.Card(Theme.Text(device.Code, 32, Theme.Mint, true)));
            var launch = Theme.Action("Open vrchat.com", true);
            var cancel = Theme.Action("Cancel");
            var status = Theme.Text("Waiting for approval…", 14, Theme.Muted);
            launch.Clicked += async (_, _) =>
            {
                try { await Browser.Default.OpenAsync(device.Link, BrowserLaunchMode.External); }
                catch { status.Text = "Visit vrchat.com/home/device and enter the code above."; }
            };
            cancel.Clicked += (_, _) => Welcome();
            if (pc?.IsServer != false) body.Add(launch);
            body.Add(status);
            body.Add(cancel);
            Content = new ScrollView { Content = body };
            var interval = device.Interval;
            while (DateTimeOffset.UtcNow < device.Expires)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), ct);
                if (!foreground || DateTimeOffset.UtcNow >= device.Expires) continue;
                try
                {
                    if (!await api.CheckLogin(device, ct)) continue;
                    ct.ThrowIfCancellationRequested();
                    cancel.IsEnabled = launch.IsEnabled = false;
                    if (pc != null)
                    {
                        if (api.UserId != pc.Account)
                        {
                            try { await api.Send("logout", "PUT", ct: ct); } catch { }
                            throw new InvalidDataException("The approved account differs from the PC pairing. No data was shared.");
                        }
                        await PhoneStore.Remember(pcCode!, api.UserId, ct);
                    }
                    await Enter(api, ct);
                    return;
                }
                catch (ApiError ex) when (ex.Status == 429) { interval += 5; }
                catch (HttpRequestException) { status.Text = "Reconnecting to VRChat…"; }
            }
            Welcome("The code expired. Start a new sign-in.");
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Welcome(Explain(ex)); }
        finally { if (active != api) api?.Dispose(); }
    }

    private async Task Enter(Api api, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (api.Server == null) await SecureStorage.Default.SetAsync(SessionKey, api.Session);
            else SecureStorage.Default.Remove(SessionKey);
        }
        catch
        {
            await DisplayAlertAsync("Temporary sign-in", "Secure storage is unavailable. You’ll need to sign in again next time.", "OK");
        }
        ct.ThrowIfCancellationRequested();
        active = api;
        tabs[3].Text = "Inbox";
        tabs[4].Text = "PC";
        connection.Text = "○ Connecting";
        feed.Clear();
        known.Clear();
        ShowSharedClient(api);
        if (foreground) Resume();
    }

    private async Task Logout(bool expired = false)
    {
        if (active is not { } api) return;
        if (!expired && !await DisplayAlertAsync("Sign out?", "Your PC library and unsent local memos stay on this phone.", "Sign out", "Cancel")) return;
        if (active != api) return;
        StopSession();
        await Navigation.PopToRootAsync(false);
        // A 401 belongs to the server's VRChat session. Only an explicit sign-out
        // should persist a pause or stop auto-restore after the next app launch.
        if (expired && api.Server != null)
        {
            api.Dispose();
            await Restore(requireDocker: true);
            return;
        }
        var message = expired ? "Session expired. Please sign in again." : "";
        if (api.Server != null)
        {
            try { await PhoneStore.PauseServer(api.UserId); }
            catch { message = "Could not save your sign-out. Check device storage."; }
        }
        else if (!expired)
        {
            try { await api.Send("logout", "PUT"); }
            catch { message = "Signed out on this phone. VRChat could not confirm session revocation."; }
        }
        api.Dispose();
        Welcome(message);
    }

    private void StopSession()
    {
        login?.Cancel();
        active = null;
        connected = false;
        instanceTimes = null;
        displayedSync = default;
        CloseSharedClient();
        autoSync?.Cancel();
        pipeline?.Cancel();
        loading?.Cancel();
        SecureStorage.Default.Remove(SessionKey);
        feed.Clear();
        known.Clear();
        rows.Clear();
        list.ItemsSource = null;
        Content = Theme.Text("Closing session…", 16, Theme.Mint);
    }

    internal async Task SwitchServer(string? code)
    {
        var previous = active;
        StopSession();
        previous?.Dispose();
        await Navigation.PopToRootAsync(false);
        if (code != null) await SignIn(code);
        else
        {
            dockerPaired = false;
            Welcome();
        }
    }

    internal void Pause()
    {
        foreground = false;
        reconnect?.Pause();
        Emit("feedOwner", null);
        PauseMonitoring();
        autoSync?.Cancel();
        pipeline?.Cancel();
    }

    internal void Resume()
    {
        foreground = true;
        if (visible) reconnect?.Resume();
        StartMonitoring();
        if (active is not { } api) return;
        StartAutoSync();
        pipeline?.Cancel();
        var ct = (pipeline = new()).Token;
        _ = RunFeed(api, ct);
    }

    private async Task RunFeed(Api api, CancellationToken ct)
    {
        try
        {
            await Pipeline.Listen(api, item => Dispatcher.Dispatch(() =>
            {
                if (!ct.IsCancellationRequested) Receive(item);
            }), online => Dispatcher.Dispatch(() =>
            {
                if (ct.IsCancellationRequested) return;
                connected = online;
                connection.Text = online ? "● Live" : "○ Reconnecting";
                Emit("connection", online);
            }), ct, raw => Dispatcher.Dispatch(() =>
            {
                if (!ct.IsCancellationRequested) Emit("pipeline", raw);
            }), snapshot =>
            {
                var received = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Dispatcher.Dispatch(() =>
                {
                    if (ct.IsCancellationRequested || active != api || snapshot.Account != api.Server?.Account) return;
                    instanceTimes = snapshot;
                    instanceTimesReceived = received;
                    SendInstanceTimes();
                });
            });
        }
        catch (OperationCanceledException) { }
    }
}
