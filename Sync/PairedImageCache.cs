#nullable enable
using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace VRCX.Sync;

// One disk budget across pairings, separate from the synced library. Only
// callers that have checked the image route may use this cache.
internal sealed class PairedImageCache(Pairing peer, Func<DbConnection> connection, long defaultCapacity)
{
    internal const int MaxLimitMiB = 10240;
    internal const long MiB = 1024 * 1024;
    private readonly string scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{peer.Account}\n{Convert.ToHexString(peer.Pin)}\n{peer.Token}")));
    private readonly ConcurrentDictionary<string, Lazy<Task<ApiReply>>> pending = new();
    private readonly object gate = new();
    private bool ready;

    internal readonly record struct Usage(long UsedBytes, int LimitMiB)
    {
        internal string ToJson() => new JsonObject
        {
            ["usedBytes"] = UsedBytes, ["limitMiB"] = LimitMiB, ["maxMiB"] = MaxLimitMiB
        }.ToJsonString();
    }

    // Changing the budget never trims existing images. A zero limit pauses
    // disk reads and writes while keeping the saved images available for later.
    internal Task<Usage> Settings(int? limitMiB = null) => Task.Run(() =>
    {
        if (limitMiB is < 0 or > MaxLimitMiB) throw new ArgumentOutOfRangeException(nameof(limitMiB));
        Usage result = default;
        Access(cmd =>
        {
            cmd.CommandText = "SELECT bytes FROM usage WHERE id=1";
            var bytes = Convert.ToInt64(cmd.ExecuteScalar());
            if (limitMiB is int value)
            {
                Add(cmd, "@limit", value);
                cmd.CommandText = "INSERT OR REPLACE INTO settings(id,limit_mib) VALUES(1,@limit)";
                cmd.ExecuteNonQuery();
            }
            result = new(bytes, limitMiB ?? (int)(ReadCapacity(cmd) / MiB));
        }, required: true);
        return result;
    });

    internal Task<ApiReply> Get(string url, Func<Task<ApiReply>> download, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope + url)));
        // Keep SQLite off the UI thread. A recycled row can stop waiting
        // without cancelling the same download for another view.
        var job = pending.GetOrAdd(key, k => new Lazy<Task<ApiReply>>(() => Task.Run(() => Load(k, download))));
        return job.Value.WaitAsync(ct);
    }

    private async Task<ApiReply> Load(string key, Func<Task<ApiReply>> download)
    {
        try
        {
            ApiReply? cached = null;
            Access(cmd =>
            {
                if (ReadCapacity(cmd) == 0) return;
                Add(cmd, "@key", key);
                cmd.CommandText = "SELECT mime, content FROM images WHERE key=@key";
                using (var row = cmd.ExecuteReader())
                {
                    if (!row.Read()) return;
                    cached = new(200, "", row.GetString(0), (byte[])row.GetValue(1));
                }
                cmd.CommandText = "UPDATE images SET used=(SELECT max(used)+1 FROM images) WHERE key=@key";
                cmd.ExecuteNonQuery();
            });
            if (cached != null) return cached;

            var result = await download().ConfigureAwait(false);
            if (result is { Status: 200, Bytes: { Length: > 0 } data } && IsImage(result.ContentType, data))
                Store(key, result.ContentType!, data);
            return result;
        }
        finally { pending.TryRemove(key, out _); }
    }

    private static bool IsImage(string? mime, ReadOnlySpan<byte> data) => mime switch
    {
        "image/png" => data.StartsWith<byte>([137, 80, 78, 71, 13, 10, 26, 10]),
        "image/jpeg" => data.StartsWith<byte>([255, 216, 255]),
        "image/gif" => data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8),
        "image/webp" => data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8),
        "image/avif" => data.Length >= 12 && (data[4..].StartsWith("ftypavif"u8) || data[4..].StartsWith("ftypavis"u8)),
        _ => false
    };

    private static void Add(DbCommand cmd, string name, object value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        cmd.Parameters.Add(parameter);
    }

    // Sessions share one device budget. A pending download from an earlier
    // session must respect a change made by the current session.
    private long ReadCapacity(DbCommand cmd)
    {
        cmd.CommandText = "SELECT limit_mib FROM settings WHERE id=1";
        return cmd.ExecuteScalar() is long saved and >= 0 and <= MaxLimitMiB
            ? saved * MiB : defaultCapacity;
    }

    private void Access(Action<DbCommand> work, bool required = false)
    {
        lock (gate)
        {
            try
            {
                using var db = connection();
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandTimeout = 1;
                if (!ready)
                {
                    cmd.CommandText = """
                        PRAGMA auto_vacuum=FULL;
                        CREATE TABLE IF NOT EXISTS settings (id INTEGER PRIMARY KEY, limit_mib INTEGER NOT NULL);
                        CREATE TABLE IF NOT EXISTS images (
                            key TEXT PRIMARY KEY, mime TEXT NOT NULL, content BLOB NOT NULL, used INTEGER NOT NULL
                        );
                        CREATE INDEX IF NOT EXISTS images_used ON images(used);
                        CREATE TABLE IF NOT EXISTS usage (id INTEGER PRIMARY KEY, bytes INTEGER NOT NULL);
                        INSERT OR IGNORE INTO usage VALUES(1,0);
                        CREATE TRIGGER IF NOT EXISTS added AFTER INSERT ON images BEGIN
                            UPDATE usage SET bytes=bytes+max(length(new.content),4096);
                        END;
                        CREATE TRIGGER IF NOT EXISTS removed AFTER DELETE ON images BEGIN
                            UPDATE usage SET bytes=bytes-max(length(old.content),4096);
                        END;
                        """;
                    cmd.ExecuteNonQuery();
                    ready = true;
                }
                work(cmd);
            }
            catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // A locked, missing or full cache must not break live images.
                ready = false;
                if (required) throw;
            }
        }
    }

    private void Store(string key, string mime, byte[] data) => Access(cmd =>
    {
        // Insert and evict atomically. No timers, startup sweep or deletion
        // on a failed download. The sequence survives restarts and clock changes.
        using var tx = cmd.Connection!.BeginTransaction();
        cmd.Transaction = tx;
        var capacity = ReadCapacity(cmd);
        if (Math.Max(data.Length, 4096) > capacity) return;
        Add(cmd, "@key", key);
        Add(cmd, "@mime", mime);
        Add(cmd, "@data", data);
        cmd.CommandText = """
            INSERT OR IGNORE INTO images(key,mime,content,used)
            VALUES(@key,@mime,@data,(SELECT coalesce(max(used),0)+1 FROM images))
            """;
        if (cmd.ExecuteNonQuery() == 0) return;
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT bytes FROM usage WHERE id=1";
        var size = Convert.ToInt64(cmd.ExecuteScalar());
        cmd.CommandText = """
            DELETE FROM images WHERE rowid=(SELECT rowid FROM images ORDER BY used LIMIT 1)
            RETURNING max(length(content),4096)
            """;
        while (size > capacity)
        {
            if (cmd.ExecuteScalar() is not long charge) throw new InvalidDataException("Invalid image cache size.");
            size -= charge;
        }
        tx.Commit();
    });
}
