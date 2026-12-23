using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using VRCX.Sync;

namespace VRCX.Mobile;

internal record PhoneState(string Code, Library Library)
{
    internal static PhoneState Empty => new("", Library.Empty);
}

[JsonSerializable(typeof(PhoneState))]
internal partial class PhoneJson : JsonSerializerContext { }

internal static class PhoneStore
{
    private const string KeyName = "vrcx.sync.key.v1";
    private static string FileName => Path.Combine(FileSystem.AppDataDirectory, "library.v1");
    private static string Temp => FileName + ".tmp";

    public static async Task<PhoneState> Load()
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

    public static void Forget()
    {
        File.Delete(Temp);
        File.Delete(FileName);
        SecureStorage.Default.Remove(KeyName);
    }
}
