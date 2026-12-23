using VRCX.Sync;

namespace VRCX.Mobile;

internal static class PairingInput
{
    internal static string? Read(string? value, out string error)
    {
        error = "Use the QR from Docker’s pair command or PC Mobile sync. Copy only the pairing code when pasting.";
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024) return null;
        // A terminal can insert hard line breaks when copying a long pairing string.
        var code = value.Trim().Replace("\r", "").Replace("\n", "");
        if (code.StartsWith("https://vrchat.com/", StringComparison.OrdinalIgnoreCase))
        {
            error = "This is a VRChat login QR. For sync, use Docker’s pair command or Show server QR on PC.";
            return null;
        }
        if (code.Length > 512) return null;
        try { Pairing.Parse(code); }
        catch (FormatException) { return null; }
        error = "";
        return code;
    }
}
