using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using VRCX.Mobile.VRChat;

namespace VRCX.Mobile;

internal sealed partial class MainPage
{
    private HybridWebView? renderer;
    private ClientDatabase? database;
    private CancellationTokenSource? lifetime;
    private string channel = "";
    private bool mounted;
    private bool connected;

    private void ShowSharedClient(Api api)
    {
        CloseSharedClient();
        lifetime = new();
        var ct = lifetime.Token;
        database = new(Path.Combine(FileSystem.AppDataDirectory, Api.Id(api.UserId) + ".sqlite"));
        renderer = new HybridWebView { HybridRoot = "wwwroot", DefaultFile = "mobile.html" };
        renderer.RawMessageReceived += OnClientMessage;
        Content = renderer;
        _ = CheckStartup(ct);
    }

    private async Task CheckStartup(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(35), ct); }
        catch (OperationCanceledException) { return; }
        if (!mounted && !ct.IsCancellationRequested) await NativeMode(true);
    }

    private void CloseSharedClient()
    {
        StopMonitoring();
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

    private async Task NativeMode(bool failed)
    {
        if (renderer == null || active == null) return;
        CloseSharedClient();
        BuildHub();
        if (failed) await DisplayAlertAsync("Using native mode",
            "The shared VRCX interface couldn’t open. You can try it again from Me.", "OK");
        await SelectTab(0);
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
                // Only hand the per-view capability to the top-level, packaged MAUI page.
                channel = Guid.NewGuid().ToString("N");
                await view.EvaluateJavaScriptAsync(
                    $"if (window === top && /^(https|app):$/.test(location.protocol) && location.host === '0.0.0.1' && location.pathname === '/') window.startVrcx('{channel}');");
                return;
            }
            var message = JsonNode.Parse(e.Message);
            if (channel.Length == 0 || message.Text("nonce") != channel) return;
            var method = message.Text("method");
            var args = message!["args"]!.AsArray();
            reply["id"] = message["id"]!.GetValue<int>();
            switch (method)
            {
                case "mounted":
                    mounted = true;
                    StartAutoSync();
                    Emit("connection", connected);
                    Emit("sync", tabs[4].Text?[2..]);
                    break;
                case "me": reply["value"] = api.Me.DeepClone(); break;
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
                        link.Scheme == "https" && link.UserInfo == "")
                        await Browser.Default.OpenAsync(link, BrowserLaunchMode.External);
                    break;
                case "clipboard": reply["value"] = await Clipboard.Default.GetTextAsync(); break;
                case "library": await Navigation.PushAsync(new HomePage(api.UserId)); break;
                case "logout": await Logout(); break;
                case "native" or "failed": await NativeMode(method == "failed"); return;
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
            reply["error"] = ex is SqliteException ? ex.Message : Explain(ex);
        }
        if (!ct.IsCancellationRequested && view == renderer) view.SendRawMessage(reply.ToJsonString());
    }
}
