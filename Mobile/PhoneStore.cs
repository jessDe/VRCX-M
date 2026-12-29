using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using VRCX.Sync;

namespace VRCX.Mobile;

internal record PhoneState(string Code, Library Library, bool MergeEnabled = false)
{
    internal static PhoneState Empty => new("", Library.Empty);
    internal Pairing? Server => Code.Length > 0 && Pairing.Parse(Code) is { IsServer: true } server ? server : null;

    internal PhoneState WithEdit(Edit edit, VRCX.Sync.Entry? item = null)
    {
        var pending = Library.Pending.Where(e => e.Kind != edit.Kind || e.Id != edit.Id).ToList();
        if (edit.Original != edit.Text) pending.Add(edit);
        if (pending.Count > Protocol.MaxEdits) throw new InvalidOperationException();
        var data = Library.Data;
        if (item != null && edit.Text.Length > 0 && !data.Entries.Any(e => e.Id == item.Id && e.Kind == item.Kind))
            data = data with { Entries = [..data.Entries, item] };
        return this with { Library = Library with { Pending = pending, Data = data } };
    }

    internal async Task<PhoneState> SaveEdit(Edit edit, VRCX.Sync.Entry? item = null)
    {
        var next = WithEdit(edit, item);
        await PhoneStore.Save(next);
        return next;
    }
}

[JsonSerializable(typeof(PhoneState))]
internal partial class PhoneJson : JsonSerializerContext { }

internal static class PhoneStore
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private const string KeyName = "vrcx.sync.key.v1";
    private static string FileName => Path.Combine(FileSystem.AppDataDirectory, "library.v1");
    private static string Temp => FileName + ".tmp";

    public static async Task<PhoneState> Load()
    {
        await Gate.WaitAsync();
        try { return await Read(); }
        finally { Gate.Release(); }
    }

    internal static void CheckAccount(PhoneState state, string account)
    {
        if (state.Library.Data.Account.Length > 0 && state.Library.Data.Account != account)
            throw new InvalidDataException("Forget the previous PC library before switching accounts.");
    }

    internal static async Task Remember(string code, string account, CancellationToken ct)
    {
        var pc = Pairing.Parse(code);
        if (pc.Account != account || !pc.SupportsMerge) throw new InvalidDataException("Pairing account mismatch.");
        await Gate.WaitAsync(ct);
        try
        {
            var state = await Read();
            CheckAccount(state, account);
            var library = state.Library with { Data = state.Library.Data with { Account = account }, Updated = default };
            await Write(new(code, library, true));
        }
        finally { Gate.Release(); }
    }

    // Keep the encrypted offline library and pending edits on sign-out. Only a
    // deliberate reconnect can resume Docker access and history merging.
    internal static async Task PauseServer(string account)
    {
        await Gate.WaitAsync();
        try
        {
            var state = await Read();
            if (state.Server?.Account == account) await Write(state with { MergeEnabled = false });
        }
        finally { Gate.Release(); }
    }

    // Serialize the entire read/modify/write with automatic sync. Never silently
    // rebase a stale editor on top of a change made by the computer.
    internal static async Task<int> QueueMemo(string account, string kind, string id, string previous,
        string text, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var state = await Read();
            if (state.Code.Length == 0 || state.Library.Data.Account != account)
                throw new InvalidDataException("Open PC and pair this account first.");
            var entry = state.Library.Data.Entries.Find(e => e.Kind == kind && e.Id == id)
                ?? new VRCX.Sync.Entry(kind, id, id, "", "", "");
            var draft = state.Library.Pending.Find(e => e.Kind == kind && e.Id == id);
            if ((draft?.Text ?? entry.Memo) != previous || (draft != null && draft.Original != entry.Memo))
                throw new InvalidDataException("The memo changed. Review it in the PC library.");
            if (text.Length > Protocol.MaxMemo || entry.Memo.Length > Protocol.MaxMemo)
                throw new InvalidDataException("Edit memos over 4,096 characters on PC.");
            var next = state.WithEdit(new(kind, id, entry.Memo, text), entry);
            await Write(next);
            return next.Library.Pending.Count;
        }
        finally { Gate.Release(); }
    }

    // The automatic refresh only uses an existing pairing for the active account.
    // Opening the library or editing a memo waits for the current exchange to finish.
    internal static async Task<PhoneState> Synchronize(string? account, string? code, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var state = await Read();
            var automatic = code == null;
            if (code == null)
            {
                if (state.Code.Length == 0 || state.Library.Data.Account != account ||
                    DateTimeOffset.UtcNow - state.Library.Updated < TimeSpan.FromMinutes(1)) return state;
                code = state.Code;
            }
            var pairing = Pairing.Parse(code);
            if (account != null && account != pairing.Account)
                throw new InvalidDataException("Pair the same account that is signed in on this phone.");
            CheckAccount(state, pairing.Account);
            var merge = pairing.SupportsMerge && account != null && (!automatic || state.MergeEnabled);
            return await Task.Run(async () =>
            {
                using var db = merge ? OpenClient(pairing.Account) : null;
                var library = state.Library;
                var imports = db == null ? [] : LocalMemos(db, library);
                if (imports.Count > 0) library = library with { Pending = [..library.Pending, ..imports] };
                var result = await pairing.SyncAsync(library, ct, db);
                ct.ThrowIfCancellationRequested();
                var next = new PhoneState(code, result, merge || (state.Code == code && state.MergeEnabled));
                await Write(next);
                if (db != null) MarkImported(db, imports);
                return next;
            }, ct);
        }
        finally { Gate.Release(); }
    }

    private static SqliteConnection OpenClient(string account)
    {
        var path = Path.Combine(FileSystem.AppDataDirectory, VRChat.Api.Id(account) + ".sqlite");
        if (!File.Exists(path)) throw new InvalidDataException("Open the shared VRCX interface once to initialize history.");
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 8
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    // Bring pre-pairing notes into the existing compare-and-set queue. An
    // occupied PC memo becomes a visible conflict rather than an overwrite.
    internal static List<Edit> LocalMemos(SqliteConnection db, Library library)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS vrcx_imported_memo (kind TEXT,id TEXT,stamp TEXT,PRIMARY KEY(kind,id))";
        cmd.ExecuteNonQuery();
        var imports = new List<Edit>();
        cmd.CommandText = """
            WITH local AS (
                SELECT 'Friend' kind,user_id id,memo,edited_at FROM memos
                UNION ALL SELECT 'World',world_id,memo,edited_at FROM world_memos
                UNION ALL SELECT 'Avatar',avatar_id,memo,edited_at FROM avatar_memos
            )
            SELECT l.kind,l.id,l.memo FROM local l LEFT JOIN vrcx_imported_memo m USING(kind,id)
            WHERE l.memo<>'' AND l.id<>'' AND (m.id IS NULL OR m.stamp IS NOT l.edited_at)
            """;
        using var reader = cmd.ExecuteReader();
        while (imports.Count + library.Pending.Count < Protocol.MaxEdits && reader.Read())
        {
            var edit = new Edit(reader.GetString(0), reader.GetString(1), "", reader.GetString(2));
            if (edit.Text.Length <= Protocol.MaxMemo && !library.Pending.Any(e => e.Kind == edit.Kind && e.Id == edit.Id))
                imports.Add(edit);
        }
        return imports;
    }

    internal static void MarkImported(SqliteConnection db, List<Edit> imports)
    {
        if (imports.Count == 0) return;
        using var tx = db.BeginTransaction();
        foreach (var edit in imports)
        {
            var (table, key) = edit.Kind switch
            {
                "Friend" => ("memos", "user_id"),
                "World" => ("world_memos", "world_id"),
                "Avatar" => ("avatar_memos", "avatar_id"),
                _ => throw new InvalidDataException()
            };
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"INSERT OR REPLACE INTO vrcx_imported_memo SELECT @kind,@id,edited_at FROM {table} WHERE {key}=@id AND memo=@text";
            cmd.Parameters.AddWithValue("@kind", edit.Kind);
            cmd.Parameters.AddWithValue("@id", edit.Id);
            cmd.Parameters.AddWithValue("@text", edit.Text);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static async Task<PhoneState> Read()
    {
        if (!File.Exists(FileName)) return PhoneState.Empty;
        var key = await SecureStorage.Default.GetAsync(KeyName) ?? throw new CryptographicException();
        return await Task.Run(() =>
        {
            var bytes = File.ReadAllBytes(FileName);
            using var aes = new AesGcm(Convert.FromBase64String(key), 16);
            var plain = new byte[bytes.Length - 28];
            aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plain);
            return JsonSerializer.Deserialize(plain, PhoneJson.Default.PhoneState) ?? throw new InvalidDataException();
        });
    }

    public static async Task Save(PhoneState state)
    {
        await Gate.WaitAsync();
        try { await Write(state); }
        finally { Gate.Release(); }
    }

    private static async Task Write(PhoneState state)
    {
        var key = await SecureStorage.Default.GetAsync(KeyName);
        if (key == null)
        {
            if (File.Exists(FileName)) throw new CryptographicException();
            key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await SecureStorage.Default.SetAsync(KeyName, key);
        }

        await Task.Run(() =>
        {
            var plain = JsonSerializer.SerializeToUtf8Bytes(state, PhoneJson.Default.PhoneState);
            var bytes = new byte[plain.Length + 28];
            RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
            using var aes = new AesGcm(Convert.FromBase64String(key), 16);
            aes.Encrypt(bytes.AsSpan(0, 12), plain, bytes.AsSpan(28), bytes.AsSpan(12, 16));
            File.WriteAllBytes(Temp, bytes);
            File.Move(Temp, FileName, true);
        });
    }

    public static async Task Forget()
    {
        await Gate.WaitAsync();
        try
        {
            File.Delete(Temp);
            File.Delete(FileName);
            SecureStorage.Default.Remove(KeyName);
        }
        finally { Gate.Release(); }
    }
}
