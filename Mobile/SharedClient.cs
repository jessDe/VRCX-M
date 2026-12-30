using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using VRCX.Mobile.VRChat;
using VRCX.Sync;

namespace VRCX.Mobile;

internal sealed partial class MainPage
{
    private HybridWebView? renderer;
    private ClientDatabase? database;
    private CancellationTokenSource? lifetime;
    private string channel = "";
    private bool mounted;
    private bool connected;
    private Grid? startup;
    private Label? startupStatus;
    private VerticalStackLayout? startupActions;
    private ActivityIndicator? startupSpinner;
    private string startupStep = "";

    private void ShowSharedClient(Api api)
    {
        CloseSharedClient();
        lifetime = new();
        var ct = lifetime.Token;
        database = new(Path.Combine(FileSystem.AppDataDirectory, Api.Id(api.UserId) + ".sqlite"));
        renderer = new HybridWebView { HybridRoot = "wwwroot", DefaultFile = "mobile.html", BackgroundColor = Theme.Base };
        renderer.RawMessageReceived += OnClientMessage;
        startupStatus = Theme.Text("Opening the PC interface…", 15, Theme.Muted);
        startupStep = "Waiting for the bundled page to load.";
        startupStatus.HorizontalTextAlignment = TextAlignment.Center;
        startupSpinner = new ActivityIndicator { Color = Theme.Mint, IsRunning = true };
        var retry = Theme.Action("Retry PC interface", true);
        var native = Theme.Action("Use native mode");
        startupActions = new VerticalStackLayout { IsVisible = false, Spacing = 8, Children = { retry, native } };
        var title = Theme.Text("VRCX", 24, bold: true);
        title.HorizontalTextAlignment = TextAlignment.Center;
        var panel = new VerticalStackLayout
        {
            Spacing = 16, Padding = 24, VerticalOptions = LayoutOptions.Center, MaximumWidthRequest = 440,
            Children = { title, startupSpinner, startupStatus, startupActions }
        };
        startup = new Grid { BackgroundColor = Theme.Base, Children = { panel } };
        retry.Clicked += (_, _) =>
        {
            if (!ct.IsCancellationRequested && !mounted && active == api) ShowSharedClient(api);
        };
        native.Clicked += async (_, _) =>
        {
            if (!ct.IsCancellationRequested && !mounted) await NativeMode();
        };
        Content = new Grid { BackgroundColor = Theme.Base, Children = { renderer, startup } };
        _ = OfferStartupActions(ct);
    }

    private async Task OfferStartupActions(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
        catch (OperationCanceledException) { return; }
        // A slow database upgrade or network request must not unload the shared UI.
        if (!ct.IsCancellationRequested && !mounted && startupActions != null)
        {
            startupActions.IsVisible = true;
            ShowStartupStep(startupStep);
        }
    }

    private void ShowStartupStep(string step)
    {
        startupStep = step;
        if (startupActions?.IsVisible == true && startupSpinner?.IsRunning == true && startupStatus != null)
            startupStatus.Text = step;
    }

    private void StartupFailed(string reason = "The PC interface couldn’t finish opening.")
    {
        if (mounted || startupActions == null || startupStatus == null || startupSpinner == null) return;
        startupSpinner.IsRunning = false;
        startupStatus.Text = reason + " You can retry without signing in again.";
        startupActions.IsVisible = true;
    }

    private void EndStartup()
    {
        if (startupSpinner != null) startupSpinner.IsRunning = false;
        if (startup?.Parent is Grid parent) parent.Remove(startup);
        startup = null;
        startupStatus = null;
        startupActions = null;
        startupSpinner = null;
    }

    private void CloseSharedClient()
    {
        StopMonitoring();
        EndStartup();
        mounted = false;
        channel = "";
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = null;
        if (renderer != null)
        {
            renderer.RawMessageReceived -= OnClientMessage;
            // Unload the PC update loop before detaching its native message handler.
#if ANDROID
            if (renderer.Handler?.PlatformView is Android.Webkit.WebView web) web.LoadUrl("about:blank");
#elif IOS
            if (renderer.Handler?.PlatformView is WebKit.WKWebView web)
                web.LoadHtmlString("", new Foundation.NSUrl("about:blank"));
#endif
            renderer.Handler?.DisconnectHandler();
            renderer = null;
        }
        database?.Dispose();
        database = null;
    }

    private async Task NativeMode()
    {
        if (renderer == null || active == null) return;
        CloseSharedClient();
        BuildHub();
        await SelectTab(0);
    }

    // The first timer frame can precede WebView startup. Replay it on mount
    // with its original receipt time, including on a UI-only retry.
    private void SendInstanceTimes()
    {
        if (!mounted || instanceTimes == null || instanceTimes.Account != active?.Server?.Account) return;
        Emit("instanceTimes", new JsonObject
        {
            ["snapshot"] = System.Text.Json.JsonSerializer.SerializeToNode(instanceTimes, SyncJson.Default.InstanceSnapshot),
            ["receivedAt"] = instanceTimesReceived
        });
    }

    private void Emit(string name, JsonNode? value)
    {
        if (mounted) renderer?.SendRawMessage(new JsonObject { ["event"] = name, ["value"] = value }.ToJsonString());
    }

    protected override bool OnBackButtonPressed()
    {
        if (!mounted) return base.OnBackButtonPressed();
        Emit("back", null);
        return true;
    }

    private async void OnClientMessage(object? sender, HybridWebViewRawMessageReceivedEventArgs e)
    {
        // Android delivers raw messages on JavaBridge, outside the UI thread.
        if (Dispatcher.IsDispatchRequired)
        {
            Dispatcher.Dispatch(() => OnClientMessage(sender, e));
            return;
        }
        if (sender is not HybridWebView view || view != renderer || active is not { } api ||
            lifetime is not { } session || database is not { } db || e.Message == null) return;
        var ct = session.Token;
        var reply = new JsonObject();
        try
        {
            if (e.Message == "ready")
            {
                if (channel.Length != 0) return;
                ShowStartupStep("Connecting the PC interface to the app.");
                // Only hand the per-view capability to the top-level, packaged MAUI page.
                channel = Guid.NewGuid().ToString("N");
                var script = $"window === top && /^(https|app):$/.test(location.protocol) && location.host === '0.0.0.1' && location.pathname === '/' && typeof window.startVrcx === 'function' ? (void window.startVrcx('{channel}'), 'started') : 'rejected'";
#if IOS
                // MAUI 10.0.20 wraps HybridWebView scripts in eval() on iOS, which
                // the page's CSP blocks. Run the guarded expression directly in WebKit.
                if (view.Handler?.PlatformView is not WebKit.WKWebView web)
                    throw new InvalidOperationException();
                using var result = await web.EvaluateJavaScriptAsync(script);
                var started = result?.ToString() == "started";
#else
                var result = await view.EvaluateJavaScriptAsync(script);
                var started = result?.Trim('"') == "started";
#endif
                if (!ct.IsCancellationRequested && view == renderer && !started)
                    StartupFailed("The PC interface did not accept the startup command.");
                return;
            }
            var message = JsonNode.Parse(e.Message);
            if (channel.Length == 0 || message.Text("nonce") != channel) return;
            var method = message.Text("method");
            if (!mounted && method.StartsWith("Execute", StringComparison.Ordinal))
                ShowStartupStep("Preparing the local PC database.");
            else if (!mounted && method is "me" or "request")
                ShowStartupStep("Loading VRChat account data.");
            var args = message!["args"]!.AsArray();
            reply["id"] = message["id"]!.GetValue<int>();
            switch (method)
            {
                case "mounted":
                    mounted = true;
                    EndStartup();
                    StartAutoSync();
                    Emit("connection", connected);
                    SendInstanceTimes();
                    Emit("sync", tabs[4].Text?[2..]);
                    break;
                case "me": reply["value"] = api.Me.DeepClone(); break;
                case "serverAccount": reply["value"] = api.Server?.Account; break;
                case "imageCache" when api.Images != null:
                    reply["value"] = (await api.Images.Settings(args.Count == 0 ? null : args[0]!.GetValue<int>())).ToJson();
                    break;
                case "serverImage":
                {
                    var uri = new Uri(args[0]!.ToString(), UriKind.Absolute);
                    var bytes = await api.ServerImage(uri, ct);
                    reply["value"] = $"data:{bytes.Mime};base64,{Convert.ToBase64String(bytes.Data)}";
                    break;
                }
                case "importLog" or "watchLogs":
                    await SelectLog(method == "watchLogs", db, ct);
                    break;
                case "stopLogs":
                    StopMonitoring();
                    LogStatus("Monitoring stopped");
                    break;
                case "launch":
                    await GameLauncher.Show(this, api, args[0]?.ToString() ?? "", args[1]?.ToString() ?? "", ct);
                    break;
                case "colours":
                {
                    // Same deterministic hue as AppApiCommon.GetColourFromUserID on PC.
                    var colours = new JsonObject();
                    foreach (var item in args[0]!.AsArray())
                    {
                        var id = item!.ToString();
                        var hash = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(id));
                        colours[id] = (hash[3] << 8) | hash[4];
                    }
                    reply["value"] = colours;
                    break;
                }
                case "memos":
                {
                    var state = await PhoneStore.Load();
                    if (state.Code.Length == 0 || state.Library.Data.Account != api.UserId) break;
                    var memos = new JsonObject();
                    foreach (var item in state.Library.Data.Entries)
                        if (item.Memo.Length > 0) memos[item.Id] = item.Memo;
                    foreach (var draft in state.Library.Pending) memos[draft.Id] = draft.Text;
                    reply["value"] = memos;
                    break;
                }
                case "memo":
                {
                    var id = Api.Id(args[0]!.ToString());
                    var kind = Section.FromId(id) switch
                    {
                        Kind.Person => "Friend", Kind.World => "World", Kind.Avatar => "Avatar",
                        _ => throw new InvalidDataException("Invalid memo ID.")
                    };
                    var count = await PhoneStore.QueueMemo(api.UserId, kind, id, args[1]!.ToString(),
                        args[2]!.ToString(), ct);
                    tabs[4].Text = count > 0 ? "PC •" : "PC";
                    Emit("sync", tabs[4].Text[2..]);
                    break;
                }
                case "request": reply["value"] = await RendererApi.Request(api, args[0]!.AsObject(), ct); break;
                case "Execute" or "ExecuteInsert" or "ExecuteNonQuery":
                    reply["value"] = await db.Execute(method, args[0]!.GetValue<string>(), args[1]?.AsObject(), ct);
                    break;
                case "open":
                    if (Uri.TryCreate(args[0]?.ToString(), UriKind.Absolute, out var link) &&
                        link.Scheme == "https" && link.UserInfo == "" &&
                        !(api.Server != null && (Api.IsImageUrl(link) || link.Host is "api.vrchat.com" or "vrchat.com" &&
                            link.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))))
                        await Browser.Default.OpenAsync(link, BrowserLaunchMode.External);
                    break;
                case "clipboard": reply["value"] = await Clipboard.Default.GetTextAsync(); break;
                case "library": await Navigation.PushAsync(new HomePage(api.UserId)); break;
                case "logout": await Logout(); break;
                case "native": await NativeMode(); return;
                case "failed": StartupFailed(); break;
                case "unsupported":
                    await DisplayAlertAsync("PC required", "Open VRCX on your computer to use this feature.", "OK");
                    break;
                case "minimize":
#if ANDROID
                    Platform.CurrentActivity?.MoveTaskToBack(true);
#endif
                    break;
                default: throw new InvalidOperationException();
            }
        }
        catch (ApiError ex) when (ex.Status == 401)
        {
            if (!ct.IsCancellationRequested) await Logout(true);
            return;
        }
        catch (Exception ex)
        {
            if (e.Message == "ready")
            {
                if (!ct.IsCancellationRequested && view == renderer)
                    StartupFailed("The app couldn’t start the PC interface script.");
                return;
            }
            reply["error"] = ex is SqliteException ? ex.Message : Explain(ex);
        }
        if (!ct.IsCancellationRequested && view == renderer) view.SendRawMessage(reply.ToJsonString());
    }
}
