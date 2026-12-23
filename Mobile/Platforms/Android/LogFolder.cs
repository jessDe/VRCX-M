using Android.App;
using Android.Content;
using Android.Provider;
using Uri = Android.Net.Uri;

namespace VRCX.Mobile;

internal sealed partial class LogFolder
{
    private readonly Uri tree;
    private readonly ContentResolver resolver;
    private const int RequestCode = 14371;
    private static TaskCompletionSource<Uri?>? pending;

    private LogFolder(Uri tree, ContentResolver resolver)
    {
        this.tree = tree;
        this.resolver = resolver;
    }

    internal static async Task<LogFolder?> Choose()
    {
        var activity = Platform.CurrentActivity ?? throw new InvalidOperationException();
        if (pending != null) return null;
        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var intent = new Intent(Intent.ActionOpenDocumentTree);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission);
            activity.StartActivityForResult(intent, RequestCode);
            var uri = await pending.Task;
            return uri == null ? null : new LogFolder(uri, activity.ContentResolver!);
        }
        finally { pending = null; }
    }

    internal static void OnResult(int requestCode, Result result, Intent? data)
    {
        if (requestCode == RequestCode)
            pending?.TrySetResult(result == Result.Ok ? data?.Data : null);
    }

    private IEnumerable<LogFile> ListFiles()
    {
        var root = DocumentsContract.GetTreeDocumentId(tree);
        var children = DocumentsContract.BuildChildDocumentsUriUsingTree(tree, root);
        using var cursor = resolver.Query(children!, ["document_id", "_display_name", "last_modified", "_size", "mime_type"],
            null, null, null) ?? throw new IOException();
        while (cursor.MoveToNext())
        {
            var name = cursor.GetString(1);
            if (name == null || !Matches(name) || cursor.GetString(4) == "vnd.android.document/directory") continue;
            var id = cursor.GetString(0)!;
            var uri = DocumentsContract.BuildDocumentUriUsingTree(tree, id);
            yield return new(id, cursor.IsNull(2) ? 0 : cursor.GetLong(2), cursor.IsNull(3) ? -1 : cursor.GetLong(3),
                () => resolver.OpenInputStream(uri!) ?? throw new IOException());
        }
    }

    public void Dispose()
    {
        // The system grant is temporary. No persistable permission is taken.
        tree.Dispose();
    }
}
