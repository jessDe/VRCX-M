using VRCX.Mobile.VRChat;

namespace VRCX.Mobile;

// A user-granted directory for this session only. Never recurse into subfolders.
internal sealed partial class LogFolder : IDisposable
{
    internal sealed record LogFile(string Key, long Modified, long Size, Func<Stream> Open);
    private readonly Dictionary<string, (long, long)> processed = [];

    internal static bool Matches(string name) =>
        (name.StartsWith("output_log", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("vrchat", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("Player.log", StringComparison.OrdinalIgnoreCase)) &&
        (name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".log", StringComparison.OrdinalIgnoreCase));

    internal async Task<(int Changed, int Skipped, int Found)> Scan(ClientDatabase database, CancellationToken ct)
    {
        var changed = 0;
        var skipped = 0;
        var files = await Task.Run(() => ListFiles().OrderByDescending(f => f.Modified).Take(8).ToList(), ct);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (file.Size > OutputLog.MaxBytes) { skipped++; continue; }
            var stamp = (file.Modified, file.Size);
            if (processed.TryGetValue(file.Key, out var previous) && previous == stamp) continue;
            try
            {
                var log = await Task.Run(() =>
                {
                    using var stream = file.Open();
                    return OutputLog.Read(stream, true, ct);
                }, ct);
                changed += await database.Import(log, ct);
                if (file.Modified > 0 && file.Size >= 0) processed[file.Key] = stamp;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                skipped++;
            }
        }
        return (changed, skipped, files.Count);
    }
}
