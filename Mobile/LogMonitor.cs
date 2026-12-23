using System.Text.Json.Nodes;
using VRCX.Mobile.VRChat;

namespace VRCX.Mobile;

internal sealed partial class MainPage
{
    private LogFolder? logs;
    private CancellationTokenSource? monitoring;
    private readonly SemaphoreSlim scanGate = new(1, 1);
    private bool selectingLog;

    private void PauseMonitoring()
    {
        monitoring?.Cancel();
        monitoring?.Dispose();
        monitoring = null;
    }

    private void StartMonitoring()
    {
        PauseMonitoring();
        if (!foreground || logs == null || lifetime == null || database == null) return;
        monitoring = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _ = Monitor(logs, database, monitoring.Token);
    }

    private void StopMonitoring()
    {
        PauseMonitoring();
        var previous = logs;
        logs = null;
        if (previous != null) _ = ReleaseFolder(previous);
    }

    private async Task ReleaseFolder(LogFolder previous)
    {
        await scanGate.WaitAsync();
        try { previous.Dispose(); }
        finally { scanGate.Release(); }
    }

    private void LogStatus(string message, int changed = 0) =>
        Emit("logs", new JsonObject { ["watching"] = logs != null, ["message"] = message, ["changed"] = changed });

    private async Task Monitor(LogFolder folder, ClientDatabase db, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await scanGate.WaitAsync(ct);
                try
                {
                    var (changed, skipped, found) = await folder.Scan(db, ct);
                    ct.ThrowIfCancellationRequested();
                    var status = found == 0 ? "Waiting for VRChat output logs" :
                        $"Checked {found} log(s) at {DateTime.Now:t} · {changed} changes";
                    if (skipped > 0) status += $" · {skipped} too large or unreadable";
                    LogStatus(status, changed);
                }
                finally { scanGate.Release(); }
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            if (ct.IsCancellationRequested) return;
            StopMonitoring();
            LogStatus("Folder unavailable. Choose it again to resume.");
        }
    }

    private async Task SelectLog(bool folder, ClientDatabase db, CancellationToken ct)
    {
        if (selectingLog) return;
        selectingLog = true;
        try
        {
            if (folder)
            {
                var selected = await LogFolder.Choose();
                if (selected == null) return;
                if (ct.IsCancellationRequested) { selected.Dispose(); return; }
                StopMonitoring();
                logs = selected;
                LogStatus("Checking selected folder…");
                StartMonitoring();
                return;
            }

            var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Choose a VRChat output log" });
            if (file == null || ct.IsCancellationRequested) return;
            if (!(file.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                  file.FileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Select a .txt or .log file. Extract archives first.");
            using var stream = await file.OpenReadAsync();
            if (stream.CanSeek && stream.Length > OutputLog.MaxBytes)
                throw new InvalidDataException("Choose a log under 64 MB.");
            var log = await Task.Run(() => OutputLog.Read(stream, false, ct), ct);
            if (log.Visits.Count == 0) throw new InvalidDataException("No VRChat room visits found. Enable full logging and choose a session log.");
            var changed = await db.Import(log, ct);
            if (!ct.IsCancellationRequested)
                LogStatus(changed == 0 ? "Already imported" : $"Imported {changed} new or updated records", changed);
        }
        finally { selectingLog = false; }
    }
}
