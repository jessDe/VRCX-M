namespace VRCX.Mobile.VRChat;

// Driven by MainPage on the UI thread. Only repeat the read-only profile check.
// In particular, never replay the action that received an authentication error.
internal sealed class DockerReconnect
{
    private TaskCompletionSource? suspended;
    private CancellationTokenSource? attempt;
    private CancellationTokenSource? delay;

    internal void Pause()
    {
        suspended ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        attempt?.Cancel();
        delay?.Cancel();
    }

    internal void Resume()
    {
        var gate = suspended;
        suspended = null;
        gate?.TrySetResult();
    }

    internal void RetryNow() => delay?.Cancel();

    internal async Task Run(Func<CancellationToken, Task> verify, Action<Exception?, int> progress,
        CancellationToken ct)
    {
        var seconds = 2;
        while (true)
        {
            while (suspended != null) await suspended.Task.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            progress(null, 0);
            Exception failure;
            using var request = attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                await verify(request.Token);
                // A backgrounded request can complete even after cancellation.
                request.Token.ThrowIfCancellationRequested();
                return;
            }
            catch (Exception) when (request.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                continue;
            }
            catch (Exception ex) when (ex is ApiError or HttpRequestException or OperationCanceledException
                or System.Text.Json.JsonException or InvalidDataException)
            {
                // A sync-only handshake is a PairingAccessException and is never retried.
                failure = ex;
            }
            finally { attempt = null; }

            using var wait = delay = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                progress(failure, seconds);
                await Task.Delay(TimeSpan.FromSeconds(seconds), wait.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            finally { delay = null; }
            seconds = Math.Min(30, seconds * 2);
        }
    }
}
