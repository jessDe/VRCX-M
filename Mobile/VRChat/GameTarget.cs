namespace VRCX.Mobile.VRChat;

// Parse data, never accept a renderer-supplied launch URL, package or arguments.
internal sealed record GameTarget(string World, string Instance, string ShortName)
{
    internal static GameTarget Parse(string location, string shortName = "")
    {
        var parts = location.Split(':', 2);
        var world = parts[0];
        var instance = parts.Length == 2 ? parts[1] : "";
        if (!world.StartsWith("wrld_", StringComparison.Ordinal) || !Guid.TryParseExact(world[5..], "D", out _) ||
            (parts.Length == 2 && (instance.Length is 0 or > 1024 || instance.Contains("..") ||
                !instance.All(c => char.IsAsciiLetterOrDigit(c) || "_-~().".Contains(c)))) ||
            shortName.Length > 128 || !shortName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidDataException("This is not a valid VRChat world or instance.");
        return new(world, instance, instance.Length == 0 ? "" : shortName);
    }

    internal string Location => Instance.Length == 0 ? World : World + ":" + Instance;
    private string Suffix => ShortName.Length == 0 ? "" : "&shortName=" + Uri.EscapeDataString(ShortName);
    internal string WebLink => "https://vrchat.com/home/launch?worldId=" + World +
        (Instance.Length == 0 ? "" : "&instanceId=" + Uri.EscapeDataString(Instance)) + Suffix;
    internal string AppLink => "vrchat://launch?ref=vrcx.app&id=" + Uri.EscapeDataString(Location) + Suffix;
}
