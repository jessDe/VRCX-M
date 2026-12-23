using System.Net;
using System.Runtime.InteropServices;
using QRCoder;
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
            using (var data = QRCodeGenerator.GenerateQrCode(code, QRCodeGenerator.ECCLevel.M))
            using (var qr = new AsciiQRCode(data))
                Console.WriteLine(qr.GetGraphicSmall(drawQuietZones: true, invert: true));
            Console.WriteLine("Private pairing code for PC and mobile");
            Console.WriteLine(code);
            return 0;
        case "code":
            Console.WriteLine(state.Code());
            return 0;
        case "rotate":
            state.Rotate();
            Console.WriteLine("Restart the container to revoke old pairings, then pair both clients again.");
            return 0;
        case "login":
            if (!tracking) throw new InvalidDataException("Enable VRCX_TRACKING=true first.");
            await Tracker.Login(state, ct);
            return 0;
        case "logout":
            await Tracker.Logout(state, ct);
            return 0;
        case "health":
        case "status":
            var healthy = DateTime.UtcNow - File.GetLastWriteTimeUtc(state.FilePath("health")) < TimeSpan.FromSeconds(45);
            if (action == "status") Console.WriteLine(healthy ? state.Read("health") : "Server offline");
            return healthy ? 0 : 1;
        case "serve": break;
        default: throw new InvalidDataException("Use serve, pair, code, rotate, login, logout, status or health.");
    }
    state.Initialize();
    using var server = new SyncServer(state.Domain == null ? IPAddress.Any : null, State.Port, state.Account, state.Connection,
        state.Certificate(), state.Read("token"), state.Host);
    var listener = state.Domain == null ? server.Completion : Tunnel.Run(state.Domain, server, ct);
    Console.WriteLine("VRCX sync ready. Run the pair command privately to connect devices.");
    var tracker = new Tracker(state);
    var background = tracking ? tracker.Run(ct) : Task.CompletedTask;
    try
    {
        while (!ct.IsCancellationRequested)
        {
            if (listener.IsCompleted) throw new InvalidDataException("Sync listener stopped.");
            if (background.IsFaulted) throw new InvalidDataException("Activity tracker stopped.");
            state.Save("health", $"Sync: {server.Status}. VRChat tracking: {tracker.Status}.");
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
catch (OperationCanceledException) { return 0; }
catch (InvalidDataException ex) { Console.Error.WriteLine(ex.Message); return 1; }
catch (Exception ex) { Console.Error.WriteLine($"VRCX command failed ({ex.GetType().Name})."); return 1; }
