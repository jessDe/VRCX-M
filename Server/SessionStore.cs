using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using VRCX.Server.VRChat;

namespace VRCX.Server;

internal enum LoginState { Active, Renew, Expired, Verification, Credentials, WrongAccount }

internal sealed record Credentials(string Username, string Password)
{
    public override string ToString() => "[private credentials]";
}

internal sealed record SavedSession(SavedCookie Auth, SavedCookie? Trusted = null,
    string? Remembered = null, LoginState Phase = LoginState.Active, DateTimeOffset RetryAt = default,
    Guid LoginId = default)
{
    internal bool Paused => Phase is not (LoginState.Active or LoginState.Renew);
    internal string DeviceStatus => Trusted switch
    {
        null => "not saved",
        { Expired: true } => "expired",
        _ => "saved"
    };
    public override string ToString() => "[private VRChat session]";
}

// The tracker and 'docker compose exec' commands run in separate processes.
// Only hold the lock for local writes. A delayed HTTP result must never undo a
// logout or overwrite a newer sign-in.
internal sealed class SessionStore(State state)
{
    private const string Name = "tracking.session";

    // Keep the key ring out of SQLite and bind the protected login to the
    // configured account. A complete volume backup still contains the keys.
    private IDataProtector Protector()
    {
        var keys = Directory.CreateDirectory(state.FilePath("login-keys"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(keys.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return DataProtectionProvider.Create(keys).CreateProtector("VRCX.Server.Login.v1", state.Account);
    }

    internal string Protect(Credentials login) => Protector().Protect(JsonSerializer.Serialize(login));
    internal Credentials Unprotect(string data) =>
        JsonSerializer.Deserialize<Credentials>(Protector().Unprotect(data)) ?? throw new InvalidDataException();

    internal SavedSession? Read()
    {
        var text = state.Read(Name);
        if (text == null) return null;
        // Existing volumes contain the bare auth cookie.
        if (!text.StartsWith('{')) return new(new SavedCookie(text));
        if (JsonSerializer.Deserialize<SavedSession>(text) is not { Auth.Value.Length: > 0 } saved ||
            !Enum.IsDefined(saved.Phase) || (saved.Phase == LoginState.Renew && string.IsNullOrEmpty(saved.Remembered)))
            throw new InvalidDataException("Invalid tracking session. Run logout and login again.");
        return saved;
    }

    private FileStream Lock()
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return File.Open(state.FilePath("tracking.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 50) { Thread.Sleep(20); }
        }
    }

    internal bool Replace(SavedSession? expected, SavedSession updated)
    {
        using var lease = Lock();
        if (Read() != expected) return false;
        state.Save(Name, JsonSerializer.Serialize(updated));
        return true;
    }

    internal bool CompleteLogin(SavedSession? beforePrompt, SavedSession verified)
    {
        using var lease = Lock();
        var current = Read();
        // The worker can rotate or expire the old session while the operator
        // enters a code. Only an interactive upgrade of that same login may
        // accept such a change. Older volumes have no ID, so match their auth.
        if (current != beforePrompt)
        {
            if (verified.Remembered == null ||
                beforePrompt is not { Phase: LoginState.Active, Remembered: null } ||
                current is not { Phase: LoginState.Active or LoginState.Expired, Remembered: null } ||
                current.LoginId != beforePrompt.LoginId ||
                (current.LoginId == Guid.Empty && current.Auth.Value != beforePrompt.Auth.Value))
                return false;
        }
        state.Save(Name, JsonSerializer.Serialize(verified with { LoginId = Guid.NewGuid() }));
        return true;
    }

    internal SavedSession? Remove()
    {
        using var lease = Lock();
        try { return Read(); }
        finally { File.Delete(state.FilePath(Name)); }
    }
}
