using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using VRCX.Sync;

namespace VRCX.Mobile;

internal record PhoneState(string Code, Library Library)
{
    internal static PhoneState Empty => new("", Library.Empty);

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
            if (code == null)
            {
                if (state.Code.Length == 0 || state.Library.Data.Account != account ||
                    DateTimeOffset.UtcNow - state.Library.Updated < TimeSpan.FromMinutes(1)) return state;
                code = state.Code;
            }
            var pairing = Pairing.Parse(code);
            if (account != null && account != pairing.Account)
                throw new InvalidDataException("Pair the same account that is signed in on this phone.");
            var result = await Task.Run(() => pairing.SyncAsync(state.Library, ct), ct);
            ct.ThrowIfCancellationRequested();
            var next = new PhoneState(code, result);
            await Write(next);
            return next;
        }
        finally { Gate.Release(); }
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
