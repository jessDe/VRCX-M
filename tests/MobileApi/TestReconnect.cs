using VRCX.Mobile.VRChat;

internal static class TestReconnect
{
    internal static async Task Run()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var loop = new DockerReconnect();
        int attempts = 0;
        await loop.Run(_ => ++attempts == 1 ? Task.FromException(new TaskCanceledException()) : Task.CompletedTask,
            (_, _) => { }, ct);
        if (attempts != 2) throw new Exception("Startup timeout did not recover automatically");

        // A request can still deliver a successful result while iOS suspends the app.
        // Discard it and recheck when the user returns.
        attempts = 0;
        var paused = loop.Run(request =>
        {
            if (++attempts == 1)
            {
                loop.Pause();
                if (!request.IsCancellationRequested) throw new Exception("Background request still in flight");
            }
            return Task.CompletedTask;
        }, (_, _) => { }, ct);
        if (attempts != 1 || paused.IsCompleted) throw new Exception("Accepted a stale profile");
        loop.Resume();
        await paused;
        if (attempts != 2) throw new Exception("Missing profile recheck on resume");

        // Neither retries nor a late response can enter the previous session after
        // cancelling or switching pairings.
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = loop.Run(_ => pending.Task, (_, _) => { }, cancel.Token);
        cancel.Cancel();
        pending.SetResult();
        try { await cancelled; throw new Exception("Restored a cancelled session"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

        var delays = new List<int>();
        await loop.Run(_ => delays.Count < 7 ? Task.FromException(new HttpRequestException()) : Task.CompletedTask,
            (failure, seconds) =>
            {
                if (failure == null) return;
                delays.Add(seconds);
                loop.RetryNow();
            }, ct);
        if (!delays.SequenceEqual([2, 4, 8, 16, 30, 30, 30])) throw new Exception("Retry backoff exceeded 30 seconds");
        Console.WriteLine("Passed automatic startup recovery, pause/resume, cancellation, retry and bounded backoff");
    }
}
