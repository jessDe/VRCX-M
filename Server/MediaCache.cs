using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace VRCX.Server;

// One private cache per running gateway. Keep the disposable blobs out of
// vrcx.sqlite, its sync protocol and the tracker's write transactions.
internal sealed class MediaCache
{
    private const int MiB = 1024 * 1024;
    private readonly object gate = new();
    private readonly string connection;
    private readonly string account;
    private readonly TimeProvider clock;
    private readonly long capacity;
    private long size, hits, stored;
    private bool ready;
    private DateTimeOffset retry;

    internal MediaCache(State state, long capacity, TimeProvider? clock = null)
    {
        this.capacity = capacity;
        this.clock = clock ?? TimeProvider.System;
        account = state.Account;
        connection = new SqliteConnectionStringBuilder
        {
            DataSource = state.FilePath("media-cache.sqlite"), DefaultTimeout = 1
        }.ToString();
    }

    internal string Status
    {
        get
        {
            lock (gate)
            {
                if (capacity == 0) return "disabled";
                if (clock.GetUtcNow() < retry) return "storage unavailable, retrying";
                return $"{size / (double)MiB:F1}/{capacity / MiB} MiB, {hits} hits, {stored} saved";
            }
        }
    }

    // Hash the original URL (including thumbnail size, file version and query).
    // Never store upstream URLs, temporary redirect links or request headers.
    private byte[] Key(Uri uri) => SHA256.HashData(Encoding.UTF8.GetBytes(account + "\n" + uri.AbsoluteUri));

    private void Access(Action<SqliteCommand, long> action)
    {
        if (capacity <= 0) return;
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (now < retry) return;
            try
            {
                using var db = new SqliteConnection(connection);
                db.Open();
                using var cmd = db.CreateCommand();
                if (!ready)
                {
                    cmd.CommandText = """
                        PRAGMA auto_vacuum=FULL;
                        CREATE TABLE IF NOT EXISTS media (
                            key BLOB PRIMARY KEY, expires INTEGER NOT NULL,
                            used INTEGER NOT NULL, content BLOB NOT NULL
                        );
                        CREATE INDEX IF NOT EXISTS media_used ON media(used);
                        CREATE INDEX IF NOT EXISTS media_expires ON media(expires);
                        CREATE TABLE IF NOT EXISTS usage (id INTEGER PRIMARY KEY, bytes INTEGER NOT NULL);
                        INSERT OR IGNORE INTO usage VALUES(1,0);
                        CREATE TRIGGER IF NOT EXISTS media_added AFTER INSERT ON media BEGIN
                            UPDATE usage SET bytes=bytes+max(length(new.content),4096);
                        END;
                        CREATE TRIGGER IF NOT EXISTS media_removed AFTER DELETE ON media BEGIN
                            UPDATE usage SET bytes=bytes-max(length(old.content),4096);
                        END;
                        """;
                    cmd.ExecuteNonQuery();
                    using var tx = db.BeginTransaction();
                    cmd.Transaction = tx;
                    Trim(cmd, now.Ticks);
                    tx.Commit();
                    cmd.Transaction = null;
                    cmd.Parameters.Clear();
                    ready = true;
                }
                action(cmd, now.Ticks);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                // Disk pressure or a locked cache must not take down live media.
                ready = false;
                retry = now.AddMinutes(1);
            }
        }
    }

    // Account for tiny thumbnails at 4 KiB each so the index stays bounded.
    // The total lives in the same transaction as the blobs, even across restarts.
    private void Trim(SqliteCommand cmd, long now)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("@now", now);
        cmd.CommandText = "DELETE FROM media WHERE expires<=@now; SELECT bytes FROM usage WHERE id=1";
        size = (long)cmd.ExecuteScalar()!;
        cmd.CommandText = """
            DELETE FROM media WHERE rowid=(SELECT rowid FROM media ORDER BY used LIMIT 1)
            RETURNING max(length(content),4096)
            """;
        while (size > capacity)
        {
            if (cmd.ExecuteScalar() is not long charge) { size = 0; break; }
            size -= charge;
        }
    }

    internal void Initialize() => Access((_, _) => { });

    internal byte[]? Read(Uri uri)
    {
        byte[]? bytes = null;
        Access((cmd, now) =>
        {
            cmd.Parameters.AddWithValue("@key", Key(uri));
            cmd.Parameters.AddWithValue("@now", now);
            cmd.CommandText = "SELECT content FROM media WHERE key=@key AND expires>@now";
            if (cmd.ExecuteScalar() is not byte[] data) return;
            bytes = data;
            hits++;
            // Avoid writing a frequently displayed thumbnail on every frame.
            cmd.Parameters.AddWithValue("@cutoff", now - TimeSpan.TicksPerMinute);
            cmd.CommandText = "UPDATE media SET used=@now WHERE key=@key AND used<@cutoff";
            cmd.ExecuteNonQuery();
        });
        return bytes;
    }

    internal void Store(Uri uri, byte[] bytes, HttpResponseMessage response)
    {
        var charge = Math.Max(bytes.Length, 4096);
        if (charge > capacity || response.StatusCode != System.Net.HttpStatusCode.OK ||
            response.Headers.CacheControl is { NoStore: true } or { NoCache: true } ||
            response.Headers.Vary.Contains("*")) return;
        var now = clock.GetUtcNow();
        var versioned = uri.AbsolutePath.Split('/') is ["", "api", "1", "file" or "image", _, var version, ..]
            && int.TryParse(version, out var number) && number > 0;
        var lifetime = versioned ? TimeSpan.FromDays(7) : TimeSpan.FromHours(1);
        if (response.Headers.CacheControl?.MaxAge is { } maxAge)
        {
            var age = response.Headers.Age ?? TimeSpan.Zero;
            if (age >= maxAge) return;
            if (maxAge - age < lifetime) lifetime = maxAge - age;
        }
        else if (response.Content.Headers.Expires is { } expires && expires - now < lifetime)
            lifetime = expires - now;
        if (lifetime <= TimeSpan.Zero) return;

        Access((cmd, ticks) =>
        {
            using var tx = cmd.Connection!.BeginTransaction();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("@now", ticks);
            cmd.Parameters.AddWithValue("@key", Key(uri));
            cmd.Parameters.AddWithValue("@expires", (now + lifetime).Ticks);
            cmd.Parameters.AddWithValue("@data", bytes);
            cmd.CommandText = """
                DELETE FROM media WHERE key=@key;
                INSERT INTO media(key,expires,used,content) VALUES(@key,@expires,@now,@data);
                """;
            cmd.ExecuteNonQuery();
            Trim(cmd, ticks);
            tx.Commit();
            stored++;
        });
    }
}
