using VRCX.Sync;
using ZXing.Net.Maui;
using ZXing.Net.Maui.Controls;

namespace VRCX.Mobile;

internal sealed class PairingScanner : ContentPage
{
    private readonly TaskCompletionSource<string?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static BarcodeReaderOptions ReaderOptions() => new()
    {
        Formats = BarcodeFormat.QrCode,
        AutoRotate = true,
        TryHarder = true,
        TryInverted = true,
        Multiple = false,
        CameraResolutionSelector = sizes => sizes.OrderBy(s => Math.Abs(s.Width * s.Height - 1920 * 1080)).First()
    };
    private readonly CameraBarcodeReaderView? camera;
    private readonly Label hint = Theme.Text("Fit the entire QR and its border in view. If the terminal wraps, widen it and run pair again.", 14);
    private bool importing;
    private bool finished;

    private PairingScanner(bool allowed)
    {
        BackgroundColor = Theme.Base;
        SafeAreaEdges = SafeAreaEdges.All;
        var grid = new Grid
        {
            Padding = 16, RowSpacing = 10,
            RowDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto) }
        };
        grid.Add(Theme.Text("Scan PC or server QR", 23, bold: true));
        if (allowed)
        {
            camera = new CameraBarcodeReaderView
            {
                Options = ReaderOptions(), CameraLocation = CameraLocation.Rear, IsDetecting = true
            };
            camera.BarcodesDetected += Detected;
            grid.Add(camera, 0, 1);
        }
        else
            hint.Text = "Allow camera access in Settings, or choose a saved QR image or paste your pairing code.";
        grid.Add(hint, 0, 2);
        var image = Theme.Action("Open QR image");
        var paste = Theme.Action("Paste code");
        var actions = new Grid { ColumnSpacing = 10, ColumnDefinitions = { new(GridLength.Star), new(GridLength.Star) } };
        actions.Add(image);
        actions.Add(paste, 1, 0);
        grid.Add(actions, 0, 3);
        image.Clicked += async (_, _) => await Import(true);
        paste.Clicked += async (_, _) => await Import(false);
        var cancel = Theme.Action("Cancel");
        grid.Add(cancel, 0, 4);
        Content = grid;
        cancel.Clicked += async (_, _) => await Finish(null);
    }

    private void Detected(object? sender, BarcodeDetectionEventArgs args)
    {
        var code = args.Results.FirstOrDefault()?.Value;
        if (code == null) return;
        Dispatcher.Dispatch(async () =>
        {
            if (!finished && !importing) await Accept(code);
        });
    }

    private async Task Accept(string? value)
    {
        var code = PairingInput.Read(value, out var error);
        if (code == null) hint.Text = error;
        else await Finish(code);
    }

    private async Task Import(bool image)
    {
        if (finished || importing) return;
        importing = true;
        try
        {
            if (camera != null) camera.IsDetecting = false;
            if (!image)
            {
                await Accept(await Clipboard.Default.GetTextAsync());
                return;
            }
            var file = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = "Choose a VRCX pairing QR", FileTypes = FilePickerFileType.Images
            });
            if (file == null || finished) return;
            using var stream = await file.OpenReadAsync();
            var results = await ZXing.Net.Maui.BarcodeReader.DecodeAsync(stream, ReaderOptions());
            if (results?.FirstOrDefault()?.Value is { } code) await Accept(code);
            else hint.Text = "No QR found. Choose a clear image with all four edges visible, or paste the code.";
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            hint.Text = image ? "Couldn’t read this image. Try another image or paste the code."
                : "Couldn’t read the clipboard. Copy your pairing code and allow paste access.";
        }
        finally
        {
            importing = false;
            if (camera != null && !finished) camera.IsDetecting = true;
        }
    }

    private async Task Finish(string? code)
    {
        if (finished) return;
        finished = true;
        try
        {
            if (camera != null) camera.IsDetecting = false;
            await Navigation.PopModalAsync();
            result.TrySetResult(code);
        }
        catch (Exception ex) { result.TrySetException(ex); }
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        if (importing && !finished) return;
        if (camera != null)
        {
            camera.BarcodesDetected -= Detected;
            camera.IsDetecting = false;
        }
        if (!finished)
        {
            finished = true;
            result.TrySetResult(null);
        }
    }

    internal static async Task<string?> Scan(Page page)
    {
        var allowed = await Permissions.RequestAsync<Permissions.Camera>() == PermissionStatus.Granted;
        var scanner = new PairingScanner(allowed);
        await page.Navigation.PushModalAsync(scanner);
        return await scanner.result.Task;
    }

    internal static Task<bool> Confirm(Page page, Pairing pc, bool merge) =>
        page.DisplayAlertAsync(merge ? "Pair and merge data?" : "Connect to PC?",
            $"Only continue if this is your {(pc.IsServer ? "server" : "PC")} at {pc.Address} for {pc.Account}. " +
            (pc.IsServer ? "Use this server for all VRChat requests and sign in through its session. " : "") +
            (merge ? "Share history, private instance details, notifications, favorites, tags and memos both ways. Merged records remain after unpairing."
                   : "Download the PC library and send pending memo edits."), "Connect", "Cancel");
}
