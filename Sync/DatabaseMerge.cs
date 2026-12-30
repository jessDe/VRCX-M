#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VRCX.Sync;

// Both SQLite providers use this same contract. No SQL, identifiers, local primary
// keys, configuration, account credentials or other account prefixes come from the peer.
internal sealed class DatabaseMerge
{
    private delegate string?[] Resolver(string?[] local, string?[] incoming);
    private sealed record Table(string Name, string Columns, string? Match = null, bool Incremental = true,
        string? Update = null, bool UploadOnly = false, Resolver? Resolve = null);
    private const int PageSize = 512;
    private const int MaxChars = 450000;
    private readonly DbConnection db;
    private readonly bool revisions;
    internal int Changes { get; private set; }
    private readonly Table[] tables;

    internal static string Prefix(string account)
    {
        if (!Regex.IsMatch(account, @"\A[A-Za-z0-9_-]{1,80}\z")) throw new ArgumentException("Invalid account.");
        var prefix = account.Replace("-", "").Replace("_", "");
        if (prefix.Length == 0) throw new ArgumentException("Invalid account.");
        return char.IsDigit(prefix[0]) ? "_" + prefix : prefix;
    }

    internal DatabaseMerge(DbConnection connection, string account, bool desktop = false, bool revisions = true,
        bool serverProfiles = false)
    {
        db = connection;
        this.revisions = revisions;
        var p = Prefix(account) + "_";
        const string cache = "id,added_at,author_id,author_name,created_at,description,image_url,name,release_status,thumbnail_image_url,updated_at,version";
        const string duration = "time=excluded.time WHERE coalesce(time,0)=0 AND excluded.time>0";
        tables = [
            new("gamelog_location", "created_at,location,world_id,world_name,time,group_name", Update: duration),
            new("gamelog_join_leave", "created_at,type,display_name,location,user_id,time", Update: duration),
            new("gamelog_portal_spawn", "created_at,display_name,location,user_id,instance_id,world_name"),
            new("gamelog_video_play", "created_at,video_url,video_name,video_id,location,display_name,user_id"),
            new("gamelog_resource_load", "created_at,resource_url,resource_type,location"),
            new("gamelog_event", "created_at,data"),
            new("gamelog_external", "created_at,message,display_name,user_id,location"),
            new(p+"friend_log_history", "created_at,type,user_id,display_name,previous_display_name,trust_level,previous_trust_level,friend_number", "created_at,user_id,type"),
            new(p+"feed_gps", "created_at,user_id,display_name,location,world_name,previous_location,time,group_name", "created_at,user_id,location"),
            new(p+"feed_status", "created_at,user_id,display_name,status,status_description,previous_status,previous_status_description", "created_at,user_id,status,status_description"),
            new(p+"feed_bio", "created_at,user_id,display_name,bio,previous_bio,bio_links,previous_bio_links", "created_at,user_id,bio,bio_links"),
            new(p+"feed_avatar", "created_at,user_id,display_name,owner_id,avatar_name,current_avatar_image_url,current_avatar_thumbnail_image_url,previous_current_avatar_image_url,previous_current_avatar_thumbnail_image_url", "created_at,user_id,current_avatar_image_url"),
            new(p+"feed_online_offline", "created_at,user_id,display_name,type,location,world_name,time,group_name", "created_at,user_id,type,location"),
            new(p+"notifications", "id,created_at,type,sender_user_id,sender_username,receiver_user_id,message,world_id,world_name,image_url,invite_message,request_message,response_message,expired", Resolve: LegacyNotification),
            new(p+"notifications_v2", "id,created_at,updated_at,expires_at,type,link,link_text,message,title,image_url,seen,sender_user_id,sender_username,data,responses,details", Resolve: Notification),
            new(p+"avatar_history", "avatar_id,created_at,time", Incremental: false,
                Update: "created_at=excluded.created_at,time=max(coalesce(time,0),coalesce(excluded.time,0)) WHERE excluded.created_at>created_at OR (excluded.created_at=created_at AND excluded.time>time)"),
            new("cache_world", cache, Resolve: Cache),
            new("cache_avatar", cache, Resolve: Cache),
            new("favorite_print", "print_id,created_at", Incremental: false),
            new("favorite_friend", "created_at,user_id,group_name", "user_id,group_name", false),
            new("favorite_world", "created_at,world_id,group_name", "world_id,group_name", false),
            new("favorite_avatar", "created_at,avatar_id,group_name", "avatar_id,group_name", false),
            new("avatar_tags", "avatar_id,tag,color", Incremental: false)
        ];
        // Only the PC sends a directory for the offline library. Never write
        // cached names or notes into a client's live VRChat relationship state.
        if (desktop) tables = [..tables,
            new(p+"friend_log_current", "user_id,display_name,trust_level,friend_number", Incremental: false,
                // A returning desktop's cache can predate days of server activity.
                // Let it supply the friend number and fields Docker hasn't seen yet.
                Update: serverProfiles ? """
                    (display_name,trust_level)=(
                        SELECT coalesce(json_extract(snapshot,'$.Name'),excluded.display_name),
                               coalesce(json_extract(snapshot,'$.TrustLevel'),excluded.trust_level)
                        FROM (SELECT 1) LEFT JOIN tracker_profiles ON user_id=excluded.user_id
                    ),friend_number=excluded.friend_number
                    """ : "display_name=excluded.display_name,trust_level=excluded.trust_level,friend_number=excluded.friend_number",
                UploadOnly: true),
            new(p+"notes", "user_id,display_name,note,created_at", Incremental: false,
                Update: "display_name=excluded.display_name,note=excluded.note,created_at=excluded.created_at", UploadOnly: true)
        ];
        InstallFeedGuards(p);
    }

    // Wire values are strings. Compare actual instants and numeric versions first,
    // then break equal-version ties identically on both sides, regardless of arrival order.
    private static DateTimeOffset Stamp(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var stamp)
            ? stamp : DateTimeOffset.MinValue;

    private static long Version(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) ? version : -1;

    private static string?[] Prefer(string?[] a, string?[] b, int order, params int[] skip)
    {
        for (int i = 1; order == 0 && i < a.Length; ++i)
            if (!skip.Contains(i)) order = string.CompareOrdinal(a[i], b[i]);
        return order >= 0 ? a : b;
    }

    private static string?[] Cache(string?[] a, string?[] b)
    {
        // A fresh cache write may have reused an older VRChat response.
        const int added = 1, updated = 10, version = 11;
        int order = Stamp(a[updated]).CompareTo(Stamp(b[updated]));
        if (order == 0) order = Version(a[version]).CompareTo(Version(b[version]));
        if (order == 0) order = Stamp(a[added]).CompareTo(Stamp(b[added]));
        return Prefer(a, b, order);
    }

    private static string?[] LegacyNotification(string?[] a, string?[] b)
    {
        // Legacy notifications have no revision timestamp. Two clients can have
        // complementary details (e.g. world name and invitation text). Resolve
        // each immutable field independently so an empty copy never erases it.
        var result = (string?[])a.Clone();
        for (int i = 1; i < result.Length; ++i)
            if (string.CompareOrdinal(b[i], a[i]) > 0) result[i] = b[i];
        if (a[^1] == "1" || b[^1] == "1") result[^1] = "1";
        return result;
    }

    private static string?[] Notification(string?[] a, string?[] b)
    {
        const int updated = 2, expiry = 3, seen = 10;
        int order = Stamp(a[updated]).CompareTo(Stamp(b[updated]));
        var newest = Prefer(a, b, order, expiry, seen);
        var result = (string?[])newest.Clone();
        // Reading or dismissing an item changes these fields without advancing updated_at.
        if (a[seen] == "1" || b[seen] == "1") result[seen] = "1";
        else if (a[seen] == "0" || b[seen] == "0") result[seen] = "0";
        // A new VRChat revision can extend expiry. For the same revision prefer
        // the earlier valid date so another device cannot undo a dismissal.
        if (order != 0) return result;
        var left = Stamp(a[expiry]);
        var right = Stamp(b[expiry]);
        if (left == right)
            result[expiry] = string.CompareOrdinal(a[expiry], b[expiry]) >= 0 ? a[expiry] : b[expiry];
        else
            result[expiry] = right == DateTimeOffset.MinValue || (left != DateTimeOffset.MinValue && left < right)
                ? a[expiry] : b[expiry];
        return result;
    }

    private bool Tracked(Table table) => revisions && table.Resolve != null;
    private string CursorName(Table table) => Tracked(table) ? table.Name + ":rev1" : table.Name;

    // Keep only the latest sequence per ID. An in-place UPDATE can otherwise
    // stay behind the rowid cursor forever. No payloads or deletion history are kept here.
    private void Track(Table table, DbTransaction tx)
    {
        var name = table.Name;
        var log = "vrcx_rev_" + name;
        using var check = Command("SELECT 1 FROM sqlite_master WHERE type='trigger' AND name=@p0", tx, log + "_insert");
        if (check.ExecuteScalar() != null) return;
        Execute($"""
            CREATE TABLE IF NOT EXISTS {log} (seq INTEGER PRIMARY KEY AUTOINCREMENT, record_id TEXT NOT NULL UNIQUE);
            DELETE FROM {log};
            INSERT INTO {log}(record_id) SELECT id FROM {name} WHERE id IS NOT NULL ORDER BY rowid;
            CREATE TRIGGER {log}_insert AFTER INSERT ON {name} WHEN NEW.id IS NOT NULL BEGIN
                DELETE FROM {log} WHERE record_id=NEW.id;
                INSERT INTO {log}(record_id) VALUES (NEW.id);
            END;
            CREATE TRIGGER IF NOT EXISTS {log}_update AFTER UPDATE ON {name} WHEN NEW.id IS NOT NULL BEGIN
                DELETE FROM {log} WHERE record_id IN (OLD.id, NEW.id);
                INSERT INTO {log}(record_id) VALUES (NEW.id);
            END;
            CREATE TRIGGER IF NOT EXISTS {log}_delete AFTER DELETE ON {name} BEGIN
                DELETE FROM {log} WHERE record_id=OLD.id;
            END;
            """, tx);
    }

    // Independent trackers timestamp the same transition slightly differently.
    // Guard both merge inserts and subsequent live writes on other connections.
    // Only the immediate neighbours count: Online -> Offline -> Online is real.
    private void InstallFeedGuards(string prefix)
    {
        using var tx = db.BeginTransaction();
        void Guard(string table, string same, int seconds = 2, string? types = null)
        {
            var name = prefix + table;
            var incoming = types == null ? "" : $" AND NEW.type IN ({types})";
            var neighbours = types == null ? "" : $" AND type IN ({types})";
            // Reuse the merge's timestamp index. Keep the range indexable even on
            // a large initial import and skip non-ISO legacy timestamps.
            Execute($"CREATE INDEX IF NOT EXISTS sync_{name}_idx ON {name}(created_at,user_id)", tx);
            Execute($"""
                CREATE TRIGGER IF NOT EXISTS vrcx_{name}_dedup_v1
                BEFORE INSERT ON {name}
                WHEN NEW.user_id <> '' AND length(NEW.created_at)=24{incoming}
                 AND NEW.created_at=strftime('%Y-%m-%dT%H:%M:%fZ',NEW.created_at)
                 AND (
                    (SELECT {same} FROM {name}
                     WHERE user_id=NEW.user_id{neighbours} AND created_at BETWEEN
                        strftime('%Y-%m-%dT%H:%M:%fZ',NEW.created_at,'-{seconds} seconds') AND NEW.created_at
                     ORDER BY created_at DESC,id DESC LIMIT 1)
                    OR
                    (SELECT {same} FROM {name}
                     WHERE user_id=NEW.user_id{neighbours} AND created_at BETWEEN
                        NEW.created_at AND strftime('%Y-%m-%dT%H:%M:%fZ',NEW.created_at,'+{seconds} seconds')
                     ORDER BY created_at,id LIMIT 1)
                 )
                BEGIN
                    SELECT RAISE(IGNORE);
                END;
                """, tx);
        }
        Guard("feed_online_offline", "type=NEW.type AND (location IS NEW.location OR coalesce(location,'')='' OR coalesce(NEW.location,'')='')");
        Guard("feed_gps", "location=NEW.location");
        Guard("feed_status", "status=NEW.status AND coalesce(status_description,'')=coalesce(NEW.status_description,'')");
        Guard("feed_bio", "bio IS NEW.bio AND coalesce(bio_links,'[]')=coalesce(NEW.bio_links,'[]')");
        Guard("feed_avatar", "current_avatar_image_url=NEW.current_avatar_image_url");
        // A client may only discover a new friendship on its next two-minute
        // refresh. Ignore name and trust edits when finding a real reversal.
        Guard("friend_log_history", "type=NEW.type", 180, "'Friend','Unfriend'");
        // A device can first observe a profile change hours or days later.
        // Compare the exact transition to the nearest edit of the same field
        // in either direction, so a change back and a later repeat both survive.
        var history = prefix + "friend_log_history";
        Execute($"CREATE INDEX IF NOT EXISTS sync_{history}_edits ON {history}(user_id,type,created_at,id)", tx);
        void GuardEdit(string type, string field)
        {
            var same = $"previous_{field}=NEW.previous_{field} AND {field}=NEW.{field}";
            Execute($"""
                CREATE TRIGGER IF NOT EXISTS vrcx_{history}_{field}_dedup_v1
                BEFORE INSERT ON {history}
                WHEN NEW.type='{type}' AND NEW.user_id<>'' AND NEW.created_at<>''
                 AND NEW.previous_{field}<>'' AND NEW.{field}<>''
                 AND (
                    (SELECT {same} FROM {history}
                     WHERE user_id=NEW.user_id AND type=NEW.type AND created_at<=NEW.created_at
                     ORDER BY created_at DESC,id DESC LIMIT 1)
                    OR
                    (SELECT {same} FROM {history}
                     WHERE user_id=NEW.user_id AND type=NEW.type AND created_at>NEW.created_at
                     ORDER BY created_at,id LIMIT 1)
                 )
                BEGIN
                    SELECT RAISE(IGNORE);
                END;
                """, tx);
        }
        GuardEdit("DisplayName", "display_name");
        GuardEdit("TrustLevel", "trust_level");
        foreach (var table in tables)
            if (Tracked(table)) Track(table, tx);
        tx.Commit();
    }

    private DbCommand Command(string sql, DbTransaction? tx = null, params object[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 8;
        cmd.CommandText = sql;
        foreach (var value in values)
        {
            var param = cmd.CreateParameter();
            param.ParameterName = "@p" + cmd.Parameters.Count;
            param.Value = value;
            cmd.Parameters.Add(param);
        }
        return cmd;
    }

    private void Execute(string sql, DbTransaction? tx = null, params object[] values)
    {
        using var cmd = Command(sql, tx, values);
        cmd.ExecuteNonQuery();
    }

    internal string Identity()
    {
        Execute("CREATE TABLE IF NOT EXISTS vrcx_sync_peer (id INTEGER PRIMARY KEY, peer TEXT NOT NULL)");
        Execute("INSERT OR IGNORE INTO vrcx_sync_peer VALUES (1,@p0)", null, Guid.NewGuid().ToString("N"));
        using var cmd = Command("SELECT peer FROM vrcx_sync_peer WHERE id=1");
        return (string)cmd.ExecuteScalar()!;
    }

    private MergePage Read(Table table, long cursor, long after, CancellationToken ct)
    {
        var source = Tracked(table)
            ? $"SELECT seq,{table.Columns} FROM vrcx_rev_{table.Name} JOIN {table.Name} ON id=record_id WHERE seq>@p0 ORDER BY seq"
            : $"SELECT rowid,{table.Columns} FROM {table.Name} WHERE rowid>@p0 ORDER BY rowid";
        using var cmd = Command($"{source} LIMIT {PageSize + 1}", null, cursor);
        using var reader = cmd.ExecuteReader();
        var rows = new List<string?[]>();
        var chars = 0;
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var row = new string?[reader.FieldCount - 1];
            for (int i = 0; i < row.Length; ++i)
            {
                row[i] = reader.IsDBNull(i + 1) ? null : Convert.ToString(reader.GetValue(i + 1), CultureInfo.InvariantCulture);
                chars += row[i]?.Length ?? 0;
            }
            if (rows.Count == PageSize || chars > MaxChars)
            {
                if (rows.Count == 0) throw new InvalidDataException("A record is too large to sync.");
                return new(table.Name, cursor, after, true, rows);
            }
            rows.Add(row);
            cursor = reader.GetInt64(0);
        }
        return new(table.Name, cursor, after, false, rows);
    }

    private void Apply(Table table, MergePage page, CancellationToken ct, string? peer = null, long sent = 0)
    {
        if (page.Table != table.Name || page.Rows == null || page.Rows.Count > PageSize ||
            page.Cursor < 0 || page.After < 0 || (page.More && page.Rows.Count == 0)) throw new InvalidDataException();
        if (page.Rows.Count == 0 && (peer == null || !table.Incremental)) return;
        var columns = table.Columns.Split(',');
        var parameters = columns.Select((_, i) => "@p" + i);
        var sql = $"INSERT OR IGNORE INTO {table.Name} ({table.Columns}) SELECT {string.Join(",", parameters)}";
        if (table.Match != null)
        {
            var keys = table.Match.Split(',');
            var match = keys.Select(k => k + " IS @p" + Array.IndexOf(columns, k));
            sql += $" WHERE NOT EXISTS (SELECT 1 FROM {table.Name} WHERE {string.Join(" AND ", match)})";
            // Avoid a full scan for each historical feed entry. Old schemas lack unique indexes.
            if (page.Rows.Count > 0)
                Execute($"CREATE INDEX IF NOT EXISTS sync_{table.Name}_idx ON {table.Name} ({keys[0]},{keys[1]})");
        }
        if (table.Update != null) sql += " ON CONFLICT DO UPDATE SET " + table.Update;
        if (table.Resolve != null)
            sql += " ON CONFLICT(id) DO UPDATE SET " + string.Join(",", columns.Skip(1).Select(c => $"{c}=excluded.{c}"));
        using var tx = db.BeginTransaction();
        using var cmd = Command(sql, tx, columns.Cast<object>().ToArray());
        using var lookup = table.Resolve == null ? null :
            Command($"SELECT {table.Columns} FROM {table.Name} WHERE id=@p0", tx, "");
        foreach (var row in page.Rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row == null || row.Length != columns.Length || row[0] == null)
                throw new InvalidDataException("Invalid sync row.");
            var incoming = row;
            if (lookup != null)
            {
                lookup.Parameters[0].Value = row[0];
                using var reader = lookup.ExecuteReader();
                if (reader.Read())
                {
                    var stored = new string?[columns.Length];
                    for (int i = 0; i < stored.Length; ++i)
                        stored[i] = reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture);
                    reader.Close();
                    if (stored.SequenceEqual(row)) continue;
                    incoming = table.Resolve!(stored, row);
                    if (stored.SequenceEqual(incoming))
                    {
                        // A client can overwrite an old, previously acknowledged ID with
                        // stale data. Return the winning record even past its download cursor.
                        if (peer == null && Tracked(table))
                            Execute($"INSERT OR REPLACE INTO vrcx_rev_{table.Name}(record_id) VALUES (@p0)", tx, row[0]!);
                        continue;
                    }
                }
            }
            for (int i = 0; i < incoming.Length; ++i)
                cmd.Parameters[i].Value = (object?)incoming[i] ?? DBNull.Value;
            Changes += cmd.ExecuteNonQuery();
        }
        if (peer != null && table.Incremental)
            Execute("INSERT OR REPLACE INTO vrcx_sync_cursor VALUES (@p0,@p1,@p2,@p3)", tx, peer, CursorName(table), sent, page.Cursor);
        ct.ThrowIfCancellationRequested();
        tx.Commit();
    }

    private static Task Send(Stream stream, MergePage page, CancellationToken ct) =>
        Protocol.Write(stream, JsonSerializer.SerializeToUtf8Bytes(page, SyncJson.Default.MergePage), Protocol.MaxRequest, ct);

    private static async Task<MergePage> Receive(Stream stream, CancellationToken ct) =>
        JsonSerializer.Deserialize(await Protocol.Read(stream, Protocol.MaxRequest, ct), SyncJson.Default.MergePage)
            ?? throw new InvalidDataException();

    // Each direction advances independently. Committing received rows and both
    // cursors together makes a dropped connection safe to retry.
    internal async Task Client(Stream stream, string peer, CancellationTokenSource timeout)
    {
        var ct = timeout.Token;
        Execute("CREATE TABLE IF NOT EXISTS vrcx_sync_cursor (peer TEXT, name TEXT, sent INTEGER, received INTEGER, PRIMARY KEY(peer,name))");
        foreach (var table in tables)
        {
            long sent = 0, received = 0;
            if (table.Incremental)
            {
                using var cmd = Command("SELECT sent,received FROM vrcx_sync_cursor WHERE peer=@p0 AND name=@p1", null, peer, CursorName(table));
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    // Revisit recent rows to pick up completed session durations.
                    int overlap = Tracked(table) ? 0 : 32;
                    sent = Math.Max(0, reader.GetInt64(0) - overlap);
                    received = Math.Max(0, reader.GetInt64(1) - overlap);
                }
            }
            bool uploading = true;
            while (true)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(35));
                var upload = uploading ? Read(table, sent, received, ct) : new MergePage(table.Name, sent, received, false, []);
                await Send(stream, upload, ct);
                var download = await Receive(stream, ct);
                if (download.After != upload.Cursor || download.Cursor < received) throw new InvalidDataException();
                if (table.UploadOnly && (download.Rows.Count != 0 || download.More)) throw new InvalidDataException();
                Apply(table, download, ct, peer, upload.Cursor);
                if (!download.More && !upload.More) break;
                uploading = upload.More;
                sent = upload.Cursor;
                received = download.Cursor;
            }
        }
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
    }

    internal async Task Server(Stream stream, CancellationTokenSource timeout)
    {
        var ct = timeout.Token;
        foreach (var table in tables)
        {
            bool downloading = true;
            while (true)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var upload = await Receive(stream, ct);
                // A tracked upload can change the winner for a row this peer has already
                // seen. Include that revision in this response, even on a later upload page.
                bool tracked = Tracked(table);
                if (tracked) Apply(table, upload, ct);
                var download = (downloading || tracked) && !table.UploadOnly ? Read(table, upload.After, upload.Cursor, ct)
                    : new MergePage(table.Name, upload.After, upload.Cursor, false, []);
                if (!tracked) Apply(table, upload, ct);
                await Send(stream, download, ct);
                if (!download.More && !upload.More) break;
                downloading = download.More;
            }
        }
    }
}
