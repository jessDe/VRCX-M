using System.Net;
using System.Runtime.InteropServices;
using VRCX.Server;
using VRCX.Sync;

try
{
    var state = State.Load();
    var tracking = Environment.GetEnvironmentVariable("VRCX_TRACKING") == "true";
    using var shutdown = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
    using var term = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM,
        ctx => { ctx.Cancel = true; shutdown.Cancel(); });
    var ct = shutdown.Token;
    var action = args.FirstOrDefault() ?? "serve";
    if (action != "serve" && state.Read("account") != state.Account)
        throw new InvalidDataException("Start the server with the correct account first.");
    switch (action)
    {
        case "pair":
            var code = state.Code();
            Console.WriteLine("This code can control your VRChat account and sync your data. Keep it private.");
            Console.WriteLine("Use pair-image if the terminal QR wraps.");
            Console.WriteLine(code);
            QrDisplay.Print(code);
            return 0;
        case "pair-image":
            if (!Console.IsOutputRedirected)
                throw new InvalidDataException("Redirect the output to a private file with docker compose exec -T server dotnet VRCX.Server.dll pair-image > pairing.html");
            Console.WriteLine(QrDisplay.ImagePage(state.Code()));
            return 0;
        case "code":
            Console.WriteLine(state.Code());
            return 0;
        case "rotate":
            state.Rotate();
            Console.WriteLine("Restart the container to revoke old pairings, then pair both clients again.");
            return 0;
        case "login":
        case "login-device":
            var remember = args is ["login", "--remember"];
            if (args.Length != 1 && !remember) throw new InvalidDataException("Use login, login --remember or login-device. Enter credentials only at the interactive prompts.");
            if (!tracking) throw new InvalidDataException("Enable VRCX_TRACKING=true first.");
            await Tracker.Login(state, action == "login-device", ct, remember);
            return 0;
        case "logout":
            await Tracker.Logout(state, ct);
            return 0;
        case "health":
        case "status":
            var healthy = DateTime.UtcNow - File.GetLastWriteTimeUtc(state.FilePath("health")) < TimeSpan.FromSeconds(45);
            if (action == "status")
            {
                Console.WriteLine(healthy ? state.Read("health") : "Server offline");
                if (healthy && tracking)
                    Console.WriteLine($"2FA cookie: {new SessionStore(state).Read()?.DeviceStatus ?? "not saved"}.");
            }
            return healthy ? 0 : 1;
        case "serve": break;
        default: throw new InvalidDataException("Use serve, pair, pair-image, code, rotate, login [--remember], login-device, logout, status or health.");
    }
    state.Initialize();
    var tracker = new Tracker(state);
    if (tracking) tracker.Gateway.Media.Initialize();
    using var server = new SyncServer(state.Domain == null ? IPAddress.Any : null, State.Port, state.Account, state.Connection,
        state.Certificate(), state.Read("account-token"), state.Host)
    {
        SyncOnlyToken = state.Read("token"),
        TracksFriendProfiles = tracking,
        IsFeedTracking = () => tracking && tracker.RecordingFeed,
        ServeGateway = tracker.Gateway.Serve
    };
    var listener = state.Domain == null ? server.Completion : Tunnel.Run(state.Domain, server, ct);
    Console.WriteLine("VRCX sync ready. Run the pair command privately to connect devices.");
    var background = tracking ? tracker.Run(ct) : Task.CompletedTask;
    try
    {
        while (!ct.IsCancellationRequested)
        {
            if (listener.IsCompleted) throw new InvalidDataException("Sync listener stopped.");
            if (background.IsFaulted) throw new InvalidDataException("Activity tracker stopped.");
            var profiles = tracking ? $" Profile tracking: {tracker.Profiles.Status}. Automatic sign-in: {tracker.RenewalStatus}." : "";
            var cache = tracking ? $" Media cache: {tracker.Gateway.Media.Status}." : "";
            state.Save("health", $"Sync: {server.Status}. VRChat tracking: {tracker.Status}." + profiles + cache);
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }
    finally
    {
        shutdown.Cancel();
        if (state.Domain == null) server.Dispose();
        File.Delete(state.FilePath("health"));
        try { await Task.WhenAll(listener, background); } catch (OperationCanceledException) { }
    }
    return 0;
}
catch (OperationCanceledException) when (args.FirstOrDefault() is "login" or "login-device")
{
    Console.Error.WriteLine("Sign-in canceled or timed out.");
    return 1;
}
catch (OperationCanceledException) { return 0; }
catch (VRCX.Server.VRChat.ApiError ex) { Console.Error.WriteLine(ex.Message); return 1; }
catch (InvalidDataException ex) { Console.Error.WriteLine(ex.Message); return 1; }
catch (Exception ex) { Console.Error.WriteLine($"VRCX command failed ({ex.GetType().Name})."); return 1; }
