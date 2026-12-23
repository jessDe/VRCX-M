#nullable enable
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace VRCX.Sync;

internal sealed class SyncDatabase(string connectionString, string account)
{
    internal static string Prefix(string account)
    {
        if (!Regex.IsMatch(account, @"\A[A-Za-z0-9_-]{1,80}\z"))
            throw new ArgumentException("Invalid account.");
        var prefix = account.Replace("-", "").Replace("_", "");
        if (prefix.Length == 0) throw new ArgumentException("Invalid account.");
        return char.IsDigit(prefix[0]) ? "_" + prefix : prefix;
    }

    internal Snapshot Exchange(List<Edit> edits, CancellationToken ct)
    {
        var prefix = Prefix(account);
        using var db = new SQLiteConnection(connectionString, true);
        db.Open();
        using var transaction = db.BeginTransaction(System.Data.IsolationLevel.ReadCommitted);
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandTimeout = 5;

        // Only allow writes to local memos. Compare the original value in the
        // statement itself, so a newer desktop edit cannot be overwritten.
        foreach (var edit in edits)
        {
            ct.ThrowIfCancellationRequested();
            var (table, key) = edit.Kind switch
            {
                "Friend" => ("memos", "user_id"),
                "World" => ("world_memos", "world_id"),
                "Avatar" => ("avatar_memos", "avatar_id"),
                _ => throw new InvalidDataException()
            };
            if (string.IsNullOrWhiteSpace(edit.Id) || edit.Id.Length > 128 ||
                edit.Original is null || edit.Text is null || edit.Text.Length > Protocol.MaxMemo)
                throw new InvalidDataException();
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@id", edit.Id);
            cmd.Parameters.AddWithValue("@before", edit.Original);
            cmd.Parameters.AddWithValue("@text", edit.Text);
            cmd.Parameters.AddWithValue("@time", DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"));
            cmd.CommandText = edit.Text == ""
                ? $"DELETE FROM {table} WHERE {key} = @id AND memo = @before"
                : $"""
                  INSERT INTO {table} ({key}, edited_at, memo)
                  SELECT @id, @time, @text WHERE @before = '' OR EXISTS
                      (SELECT 1 FROM {table} WHERE {key} = @id AND memo = @before)
                  ON CONFLICT({key}) DO UPDATE SET edited_at = @time, memo = @text WHERE memo = @before
                  """;
            cmd.ExecuteNonQuery();
        }
        cmd.Parameters.Clear();

        var data = new Snapshot(account, [], []);
        void Read(string sql, Action<SQLiteDataReader> add)
        {
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                add(reader);
            }
        }

        void Entries(string kind, string sql) => Read(sql, row =>
        {
            var id = row[0].ToString()!;
            var name = row[1].ToString();
            if (id.Length > 0) data.Entries.Add(new(kind, id, string.IsNullOrEmpty(name) ? id : name,
                row[2].ToString()!, row[3].ToString()!, row[4].ToString()!));
        });

        Entries("Friend", $"""
            WITH ids AS (SELECT user_id FROM {prefix}_friend_log_current
                UNION SELECT user_id FROM favorite_friend UNION SELECT user_id FROM memos
                UNION SELECT user_id FROM {prefix}_notes),
            fav AS (SELECT user_id, group_concat(group_name, ', ') groups_ FROM favorite_friend GROUP BY user_id)
            SELECT ids.user_id, coalesce(f.display_name, n.display_name),
                   trim(coalesce(f.trust_level, '') || char(10) || coalesce(n.note, ''), char(10)),
                   fav.groups_, m.memo
            FROM ids LEFT JOIN {prefix}_friend_log_current f USING(user_id)
            LEFT JOIN {prefix}_notes n USING(user_id) LEFT JOIN fav USING(user_id)
            LEFT JOIN memos m USING(user_id) ORDER BY 2 COLLATE NOCASE
            """);
        foreach (var kind in new[] { "world", "avatar" })
        {
            Entries(kind == "world" ? "World" : "Avatar", $"""
                WITH ids AS (SELECT {kind}_id FROM favorite_{kind} UNION SELECT {kind}_id FROM {kind}_memos),
                fav AS (SELECT {kind}_id, group_concat(group_name, ', ') groups_ FROM favorite_{kind} GROUP BY {kind}_id)
                SELECT ids.{kind}_id, c.name, c.author_name, fav.groups_, m.memo
                FROM ids LEFT JOIN cache_{kind} c ON c.id = ids.{kind}_id
                LEFT JOIN fav USING({kind}_id) LEFT JOIN {kind}_memos m USING({kind}_id)
                ORDER BY 2 COLLATE NOCASE
                """);
        }

        Read($"""
            SELECT * FROM (SELECT created_at, 'Visited', world_name FROM gamelog_location ORDER BY created_at DESC LIMIT 200)
            UNION ALL SELECT * FROM (SELECT created_at, type, display_name FROM {prefix}_friend_log_history ORDER BY id DESC LIMIT 200)
            UNION ALL SELECT * FROM (SELECT created_at, type, display_name FROM {prefix}_feed_online_offline ORDER BY id DESC LIMIT 200)
            ORDER BY 1 DESC LIMIT 200
            """, row => data.Recent.Add(new(row[0].ToString()!, row[1].ToString()!, row[2].ToString()!)));
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return data;
    }
}
