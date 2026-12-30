using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VRCX.Sync;

// One rolling minute for this pairing across concurrent API, event and sync links.
// The native clock keeps the history accurate while the renderer is suspended.
internal sealed class DownloadMeter(Func<long> seconds)
{
    private readonly long[] samples = new long[60];
    private long last = seconds();

    private void Advance()
    {
        var now = seconds();
        if (now <= last) return;
        var shift = (int)Math.Min(samples.Length, now - last);
        Array.Copy(samples, shift, samples, 0, samples.Length - shift);
        Array.Clear(samples, samples.Length - shift, shift);
        last = now;
    }

    internal void Add(int count)
    {
        lock (samples)
        {
            Advance();
            samples[^1] += count;
        }
    }

    internal long[] Snapshot()
    {
        lock (samples)
        {
            Advance();
            return (long[])samples.Clone();
        }
    }
}

// Count received application bytes during a download, before JSON or image
// decoding. Writes and the outer TLS/WebSocket headers are excluded.
internal sealed class DownloadStream(Stream inner, DownloadMeter meter) : Stream
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var count = await inner.ReadAsync(buffer, ct).ConfigureAwait(false);
        meter.Add(count);
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        meter.Add(read);
        return read;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
        inner.WriteAsync(buffer, ct);
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override void Flush() => inner.Flush();
    public override bool CanRead => inner.CanRead;
    public override bool CanWrite => inner.CanWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
