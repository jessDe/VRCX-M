using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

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
