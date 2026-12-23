using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using VRCX.Mobile.VRChat;

namespace VRCX.Mobile;

// One account-scoped connection for the PC schema. The encrypted sync library stays separate.
internal sealed class ClientDatabase(string path) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SqliteConnection connection = new(new SqliteConnectionStringBuilder
    {
        DataSource = path, Pooling = false
    }.ToString());

    internal async Task<JsonNode> Execute(string method, string sql, JsonObject? parameters, CancellationToken ct)
    {
        // Only the packaged renderer issues SQL. Do not allow it to open other files.
        if (Regex.IsMatch(sql, @"\b(attach|detach|load_extension|writable_schema)\b|\bvacuum\b.*\binto\b",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant))
            throw new InvalidDataException("This operation is unavailable on mobile.");
        await gate.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                if (connection.State != System.Data.ConnectionState.Open) connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                if (parameters != null)
                    foreach (var (name, value) in parameters)
                        command.Parameters.AddWithValue(name, Parameter(value));
                if (method != "Execute")
                {
                    var count = command.ExecuteNonQuery();
                    if (method == "ExecuteNonQuery") return JsonValue.Create(count)!;
                    // An ignored duplicate leaves last_insert_rowid() pointing at an older row.
                    if (count == 0) return JsonValue.Create(0L)!;
                    command.Parameters.Clear();
                    command.CommandText = "SELECT last_insert_rowid()";
                    return JsonValue.Create((long)command.ExecuteScalar()!)!;
                }
                using var reader = command.ExecuteReader();
                var result = new JsonArray();
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    var row = new JsonArray();
                    for (int i = 0; i < reader.FieldCount; i++)
                        row.Add(reader.GetValue(i) switch
                        {
                            long n => JsonValue.Create(n),
                            double n => JsonValue.Create(n),
                            string s => JsonValue.Create(s),
                            byte[] b => JsonValue.Create(Convert.ToBase64String(b)),
                            _ => null
                        });
                    result.Add(row);
                }
                return (JsonNode)result;
            }, ct);
        }
        finally { gate.Release(); }
    }

    // Keep imported history out of the live game coordinator. Replaying a file
    // must not send invitations, notifications or other real-time side effects.
    internal async Task<int> Import(OutputLog log, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                if (connection.State != System.Data.ConnectionState.Open) connection.Open();
                using var transaction = connection.BeginTransaction();
                using var room = connection.CreateCommand();
                room.Transaction = transaction;
                room.CommandText = """
                    INSERT INTO gamelog_location(created_at,location,world_id,world_name,time,group_name)
                    VALUES (@at,@location,@world,@name,@duration,'')
                    ON CONFLICT(created_at,location) DO UPDATE SET time=excluded.time
                    WHERE coalesce(gamelog_location.time,0)=0 AND excluded.time>0
                    """;
                using var player = connection.CreateCommand();
                player.Transaction = transaction;
                player.CommandText = """
                    INSERT OR IGNORE INTO gamelog_join_leave(created_at,type,display_name,location,user_id,time)
                    VALUES (@at,@type,@name,@location,@user,@duration)
                    """;
                var changed = 0;
                foreach (var visit in log.Visits)
                {
                    ct.ThrowIfCancellationRequested();
                    room.Parameters.Clear();
                    room.Parameters.AddWithValue("@at", Timestamp(visit.At));
                    room.Parameters.AddWithValue("@location", visit.Room.Location);
                    room.Parameters.AddWithValue("@world", visit.Room.World);
                    room.Parameters.AddWithValue("@name", visit.Name);
                    room.Parameters.AddWithValue("@duration", visit.Duration);
                    changed += room.ExecuteNonQuery();
                }
                foreach (var item in log.Players)
                {
                    ct.ThrowIfCancellationRequested();
                    player.Parameters.Clear();
                    player.Parameters.AddWithValue("@at", Timestamp(item.At));
                    player.Parameters.AddWithValue("@type", item.Joined ? "OnPlayerJoined" : "OnPlayerLeft");
                    player.Parameters.AddWithValue("@name", item.Name);
                    player.Parameters.AddWithValue("@location", item.Location);
                    player.Parameters.AddWithValue("@user", item.Id);
                    player.Parameters.AddWithValue("@duration", item.Duration);
                    changed += player.ExecuteNonQuery();
                }
                ct.ThrowIfCancellationRequested();
                transaction.Commit();
                return changed;
            }, ct);
        }
        finally { gate.Release(); }
    }

    private static string Timestamp(DateTime date) =>
        date.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static object Parameter(JsonNode? value) => value?.GetValueKind() switch
    {
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        JsonValueKind.Number => value.AsValue().TryGetValue<long>(out var n) ? (object)n : value.GetValue<double>(),
        JsonValueKind.String => value.GetValue<string>(),
        _ => DBNull.Value
    };

    public void Dispose()
    {
        if (gate.Wait(0)) connection.Dispose();
        else _ = CloseAfterQuery();
    }

    private async Task CloseAfterQuery()
    {
        await gate.WaitAsync();
        connection.Dispose();
    }
}
