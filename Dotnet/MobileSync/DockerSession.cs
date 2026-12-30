#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VRCX.Sync;

// One pinned connection pool and one pipeline subscription per selected server.
// The desktop never receives a VRChat session cookie or pipeline token.
internal sealed class DockerSession : IDisposable
{
    internal readonly Pairing Peer;
    internal readonly string Code;
    private readonly CancellationTokenSource stop = new();
    private readonly Queue<string> events = new();
    private InstanceSnapshot? pendingTimers;
    private long receivedAt;
    private volatile bool online;
    private volatile bool serverConnected;
    private Task? listener;
    private int checkedNotifications;
    private static readonly TimeSpan NotificationLifetime = TimeSpan.FromMinutes(10);

    internal DockerSession(string code) : this(Pairing.Parse(code), code) { }

    internal DockerSession(Pairing peer, string code)
    {
        Peer = peer;
        if (!Peer.IsServer) throw new InvalidDataException("A Docker pairing code is required.");
        Code = code;
    }

    internal static bool IsVrchat(Uri uri)
    {
        var host = uri.IdnHost.TrimEnd('.');
        return host is "vrchat.cloud" or "d348imysud55la.cloudfront.net" or "assets.vrchat.com" or "api.vrchat.com"
            || host.EndsWith(".vrchat.cloud", StringComparison.OrdinalIgnoreCase)
            || (host is "vrchat.com" or "www.vrchat.com" or "status.vrchat.com")
                && uri.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);
    }

    internal async Task<ApiReply> Request(HttpRequestMessage request)
    {
        if (request.Headers.Authorization != null || request.Headers.Contains("Cookie"))
            throw new InvalidOperationException("Use the VRChat login on your Docker host.");
        var type = request.Content?.Headers.ContentType;
        var body = request.Content == null ? null : request.Content is MultipartFormDataContent ||
            request.Content is ByteArrayContent and not StringContent
            ? Convert.ToBase64String(await request.Content.ReadAsByteArrayAsync(stop.Token).ConfigureAwait(false))
            : await request.Content.ReadAsStringAsync(stop.Token).ConfigureAwait(false);
        var uri = request.RequestUri!;
        var reply = await Peer.CallAsync(uri.AbsoluteUri, request.Method.Method, body, stop.Token, type?.ToString())
            .ConfigureAwait(false);
        stop.Token.ThrowIfCancellationRequested();
        if (reply.Status == 200 && uri.AbsolutePath == "/api/1/auth/user" && request.Method == HttpMethod.Get)
        {
            using var json = JsonDocument.Parse(reply.Body);
            if (!json.RootElement.TryGetProperty("id", out var id) || id.GetString() != Peer.Account)
                throw new InvalidDataException("The Docker session does not match the paired account.");
        }
        return reply;
    }

    internal async Task<ApiReply> Image(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsVrchat(uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            throw new InvalidDataException("Invalid VRChat image URL.");
        // Fragment identifiers are for the renderer. All views should share
        // the same Docker cache key, including any query string or image size.
        var result = await Peer.CallAsync(uri.GetLeftPart(UriPartial.Query), ct: stop.Token).ConfigureAwait(false);
        stop.Token.ThrowIfCancellationRequested();
        if (result.Status != 200 || result.Bytes is not { Length: > 0 } ||
            result.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
            throw new InvalidDataException("The Docker server did not return an image.");
        return result;
    }

    // The overlay runs separately, without access to the account session.
    // Hand it a temporary file, never a remote URL or a reusable cache entry.
    internal async Task<string> NotificationImage(string url, string folder)
    {
        var image = await Image(url).ConfigureAwait(false);
        var dir = Directory.CreateDirectory(folder);
        // A crash can interrupt delayed deletion. Sweep only our own expired
        // files, once on the next notification after starting a session.
        if (Interlocked.Exchange(ref checkedNotifications, 1) == 0)
        {
            var cutoff = DateTime.UtcNow - NotificationLifetime;
            foreach (var old in dir.EnumerateFiles("*.png"))
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(old.Name), "N", out _) &&
                    old.LastWriteTimeUtc < cutoff)
                    RemoveNotification(old.FullName);
        }
        var path = Path.Join(dir.FullName, Guid.NewGuid().ToString("N") + ".png");
        try
        {
            await File.WriteAllBytesAsync(path, image.Bytes!, stop.Token).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
        }
        catch
        {
            RemoveNotification(path);
            throw;
        }
        _ = ExpireNotification(path);
        return path;
    }

    private async Task ExpireNotification(string path)
    {
        try { await Task.Delay(NotificationLifetime, stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        RemoveNotification(path);
    }

    private static void RemoveNotification(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal string ReadEvents()
    {
        lock (events)
        {
            listener ??= Task.Run(() => Peer.ListenAsync(value => online = value, Receive, stop.Token,
                ReceiveTimers, value => serverConnected = value));
            var batch = new List<string>();
            while (batch.Count < 64 && events.TryDequeue(out var raw)) batch.Add(raw);
            var downloadHistory = Peer.DownloadHistory();
            if (pendingTimers == null)
                return JsonSerializer.Serialize(new { serverConnected, connected = online, messages = batch, downloadHistory });
            var frame = JsonSerializer.Serialize(new { serverConnected, connected = online, messages = batch,
                downloadHistory, timers = pendingTimers, receivedAt });
            pendingTimers = null;
            return frame;
        }
    }

    private void ReceiveTimers(InstanceSnapshot snapshot)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (events)
        {
            // Each snapshot is complete. A sleeping renderer needs only the latest one.
            pendingTimers = snapshot;
            receivedAt = now;
        }
    }

    private void Receive(string raw)
    {
        lock (events)
        {
            if (events.Count >= 512) events.Dequeue();
            events.Enqueue(raw);
        }
    }

    public void Dispose() => stop.Cancel();
}
