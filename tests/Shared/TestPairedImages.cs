using System.Data.Common;
using VRCX.Sync;

internal static class TestPairedImages
{
    internal static async Task Run(Pairing peer, Func<DbConnection> connection)
    {
        const string a = "https://api.vrchat.cloud/api/1/image/file_demo/1/128?format=gif";
        const string b = "https://api.vrchat.cloud/api/1/image/file_demo/1/512?format=gif";
        const string c = "https://api.vrchat.cloud/api/1/image/file_demo/2/128?format=gif";
        static ApiReply Image(int length = 4096)
        {
            var data = new byte[length];
            "GIF89a"u8.CopyTo(data);
            return new(200, "", "image/gif", data);
        }

        var cache = new PairedImageCache(peer, connection, 8192);
        var calls = 0;
        Task<ApiReply> Download()
        {
            calls++;
            return Task.FromResult(Image());
        }
        Task<ApiReply> Get(string url) => cache.Get(url, Download, default);
        await Get(a);
        await Get(b);
        cache = new(peer, connection, 8192);
        await Get(b);
        await Get(a);
        if (calls != 2) throw new Exception("Lost images at exact capacity or on restart");

        foreach (var reply in new[] { Image(8193), Image() with { Status = 503 }, Image() with { Bytes = [1] },
                     Image() with { ContentType = "application/json" } })
            if (await cache.Get(c, () => Task.FromResult(reply), default) != reply)
                throw new Exception("Uncacheable response was reused");
        await Get(b);
        await Get(a);
        if (calls != 2) throw new Exception("Uncacheable response displaced an image");

        await Get(c);
        cache = new(peer, connection, 8192);
        await Get(c);
        await Get(a);
        if (calls != 3) throw new Exception("Evicted a recent image");
        await Get(b);
        if (calls != 4) throw new Exception("Failed to evict the least recently used image");
        await cache.Get(c, () => Task.FromResult(Image(8192)), default);
        await Get(a);
        await Get(b);
        if (calls != 6) throw new Exception("Failed to evict enough entries for a larger download");

        foreach (var other in new[] { peer with { Account = "usr_other" }, peer with { Pin = new byte[32] },
                     peer with { Token = new string('C', 64) } })
            await new PairedImageCache(other, connection, 8192).Get(b, Download, default);
        if (calls != 9) throw new Exception("Images leaked across pairings");

        var pending = new TaskCompletionSource<ApiReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var first = cache.Get(a, () => pending.Task, cancel.Token);
        var second = Get(a);
        cancel.Cancel();
        try { await first; throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) { }
        pending.SetResult(Image());
        if ((await second).ContentType != "image/gif" || calls != 9)
            throw new Exception("A recycled row interrupted a shared download");
        var broken = new PairedImageCache(peer, () => throw new IOException("Cache unavailable"), 8192);
        if ((await broken.Get(a, Download, default)).Bytes?.Length != 4096 || calls != 10)
            throw new Exception("Storage fault interrupted the live image");
        try { await broken.Settings(); throw new Exception("Reported zero usage for unavailable storage"); }
        catch (IOException) { }
        Console.WriteLine("Passed paired image persistence, byte budget, LRU, isolation, shared downloads and storage fallback");

        cache = new(peer, connection, 128 * PairedImageCache.MiB);
        if (await cache.Settings() != new PairedImageCache.Usage(8192, 128))
            throw new Exception("Wrong default limit or usage for existing images");
        foreach (var limit in new[] { -1, PairedImageCache.MaxLimitMiB + 1 })
        {
            try { await cache.Settings(limit); throw new Exception("Accepted invalid image cache limit"); }
            catch (ArgumentOutOfRangeException) { }
        }
        await cache.Settings(2);
        await cache.Get(c, () => Task.FromResult(Image(1_500_000)), default);
        var reduced = await cache.Settings(1);
        if (reduced != new PairedImageCache.Usage(1_508_192, 1))
            throw new Exception("Lowering the limit evicted images immediately");
        cache = new(peer, connection, 512 * PairedImageCache.MiB);
        if ((await Get(c)).Bytes?.Length != 1_500_000 || await cache.Settings() != reduced)
            throw new Exception("Limit or images lost on restart or cache hit");
        await cache.Get(b, () => Task.FromResult(Image(1_500_000)), default);
        await cache.Get(b, () => Task.FromResult(Image() with { Status = 503 }), default);
        if (await cache.Settings() != reduced) throw new Exception("Uncacheable image triggered trimming");
        await Get(b);
        if (await cache.Settings() != new PairedImageCache.Usage(4096, 1))
            throw new Exception("Next successful insert did not enforce the new limit");
        var inflight = new TaskCompletionSource<ApiReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outstanding = cache.Get(a, () => { started.SetResult(); return inflight.Task; }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await new PairedImageCache(peer, connection, 512 * PairedImageCache.MiB).Settings(0);
        inflight.SetResult(Image());
        await outstanding;
        cache = new(peer, connection, 512 * PairedImageCache.MiB);
        var before = calls;
        await Get(b);
        await Get(a);
        if (calls != before + 2 || await cache.Settings() != new PairedImageCache.Usage(4096, 0))
            throw new Exception("Paused cache read, stored or evicted an image");
        await cache.Settings(1);
        await Get(b);
        if (calls != before + 2) throw new Exception("Resuming lost the existing cache");
        Console.WriteLine("Passed local image usage, saved limits, deferred trimming and pause/resume");
    }
}
