using VRCX.Server.VRChat;

namespace VRCX.Server;

internal static class LoginPrompt
{
    internal static async Task<Credentials?> SignIn(Api api, bool remember, CancellationToken ct)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            throw new InvalidDataException("Use an interactive terminal: docker compose exec server dotnet VRCX.Server.dll login");

        if (remember)
            Console.WriteLine("After sign-in the Docker volume will contain your protected login and its keys. Keep backups private. Use logout to forget it.");
        Console.Write("VRChat username: ");
        var username = Console.ReadLine()?.Trim();
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(username)) throw new InvalidDataException("Enter your VRChat username.");
        var password = ReadHidden("Password", ct);
        await api.LoginWithPassword(username, password, factor =>
            ReadHidden(factor == LoginFactor.Email ? "Email code" : "Authenticator code", ct), ct);
        return remember ? new(username, password) : null;
    }

    private static string ReadHidden(string label, CancellationToken ct)
    {
        var previous = Console.TreatControlCAsInput;
        var input = new char[1024];
        var length = 0;
        try
        {
            Console.TreatControlCAsInput = true;
            Console.Write($"{label} (hidden): ");
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var key = Console.ReadKey(intercept: true);
                if (key.KeyChar is '\u0003' or '\u0004' || key.Key == ConsoleKey.Escape)
                    throw new OperationCanceledException();
                if (key.Key == ConsoleKey.Enter) return new string(input, 0, length);
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (length > 0) input[--length] = '\0';
                    continue;
                }
                if (char.IsControl(key.KeyChar)) continue;
                if (length == input.Length) throw new InvalidDataException("Input too long. Run login again.");
                input[length++] = key.KeyChar;
            }
        }
        finally
        {
            Array.Clear(input);
            Console.TreatControlCAsInput = previous;
            Console.WriteLine();
        }
    }
}
