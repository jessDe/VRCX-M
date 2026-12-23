using VRCX.Sync;
using ZXing.Net.Maui;
using ZXing.Net.Maui.Controls;

namespace VRCX.Mobile;

internal sealed class PairingScanner : ContentPage
{
    private readonly TaskCompletionSource<string?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CameraBarcodeReaderView camera = new()
    {
        Options = new BarcodeReaderOptions { Formats = BarcodeFormats.TwoDimensional, AutoRotate = true, Multiple = false }
    };
    private readonly Label hint = Theme.Text("Point your camera at the QR from your VRCX server or PC Mobile sync settings.", 15);
    private bool finished;

    private PairingScanner()
    {
        BackgroundColor = Theme.Base;
        SafeAreaEdges = SafeAreaEdges.All;
        var grid = new Grid
        {
            Padding = 18, RowSpacing = 16,
            RowDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto), new(GridLength.Auto) }
        };
        grid.Add(Theme.Text("Scan PC or server QR", 23, bold: true));
        grid.Add(camera, 0, 1);
        grid.Add(hint, 0, 2);
        var cancel = Theme.Action("Cancel");
        grid.Add(cancel, 0, 3);
        Content = grid;
        cancel.Clicked += async (_, _) => await Finish(null);
        camera.BarcodesDetected += Detected;
    }

    private void Detected(object? sender, BarcodeDetectionEventArgs args)
    {
        var code = args.Results.FirstOrDefault(b => b.Format == BarcodeFormat.QrCode)?.Value?.Trim();
        if (code == null) return;
        Dispatcher.Dispatch(async () =>
        {
            if (finished) return;
            try
            {
                if (code.Length > 512) throw new FormatException();
                Pairing.Parse(code);
            }
            catch (FormatException)
            {
                hint.Text = "This isn't a VRCX pairing QR. Scan the code in PC Mobile sync.";
                return;
            }
            await Finish(code);
        });
    }

    private async Task Finish(string? code)
    {
        if (finished) return;
        finished = true;
        try
        {
            camera.IsDetecting = false;
            await Navigation.PopModalAsync();
            result.TrySetResult(code);
        }
        catch (Exception ex) { result.TrySetException(ex); }
    }

    protected override void OnDisappearing()
    {
        camera.BarcodesDetected -= Detected;
        camera.IsDetecting = false;
        if (!finished)
        {
            finished = true;
            result.TrySetResult(null);
        }
        base.OnDisappearing();
    }

    internal static async Task<string?> Scan(Page page)
    {
        if (await Permissions.RequestAsync<Permissions.Camera>() != PermissionStatus.Granted)
            throw new InvalidDataException("Allow camera access in Settings to scan the PC QR code.");
        var scanner = new PairingScanner();
        await page.Navigation.PushModalAsync(scanner);
        return await scanner.result.Task;
    }

    internal static Task<bool> Confirm(Page page, Pairing pc, bool merge) =>
        page.DisplayAlertAsync(merge ? "Pair and merge data?" : "Connect to PC?",
            $"Only continue if this is your {(pc.IsServer ? "server" : "PC")} at {pc.Address} for {pc.Account}. " +
            (merge ? "Share history, private instance details, notifications, favorites, tags and memos both ways. Merged records remain after unpairing."
                   : "Download the PC library and send pending memo edits."), "Connect", "Cancel");
}
