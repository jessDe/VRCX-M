using Foundation;
using UIKit;
using UniformTypeIdentifiers;

namespace VRCX.Mobile;

internal sealed partial class LogFolder
{
    private readonly NSUrl folder;

    private LogFolder(NSUrl folder)
    {
        this.folder = folder;
        if (!folder.StartAccessingSecurityScopedResource())
            throw new InvalidDataException("Unable to read this folder. Select a folder in Files.");
    }

    internal static async Task<LogFolder?> Choose()
    {
        var host = Platform.GetCurrentUIViewController() ?? throw new InvalidOperationException();
        using var picker = new UIDocumentPickerViewController([UTTypes.Folder], false)
        {
            AllowsMultipleSelection = false,
            ModalPresentationStyle = UIModalPresentationStyle.FullScreen
        };
        var result = new TaskCompletionSource<NSUrl?>(TaskCreationOptions.RunContinuationsAsynchronously);
        picker.WasCancelled += (_, _) => result.TrySetResult(null);
        picker.DidPickDocumentAtUrls += (_, e) => result.TrySetResult(e.Urls.FirstOrDefault());
        await host.PresentViewControllerAsync(picker, true);
        var url = await result.Task;
        return url == null ? null : new LogFolder(url);
    }

    private IEnumerable<LogFile> ListFiles()
    {
        foreach (var file in new DirectoryInfo(folder.Path!).EnumerateFiles())
        {
            if (!Matches(file.Name) || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            yield return new(file.Name, file.LastWriteTimeUtc.Ticks, file.Length,
                () => File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        }
    }

    public void Dispose()
    {
        folder.StopAccessingSecurityScopedResource();
        folder.Dispose();
    }
}
