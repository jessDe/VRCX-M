using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VRCX.Mobile.VRChat;

// Parse only the room and presence records used by the PC Game Log. Raw lines
// (which may contain URLs, chat text or credentials) never cross the bridge.
internal sealed class OutputLog
{
    internal const int MaxBytes = 64 * 1024 * 1024;
    internal sealed record Visit(DateTime At, GameTarget Room, string Name)
    {
        internal long Duration { get; set; }
    }
    internal sealed record Player(DateTime At, string Location, string Name, string Id, bool Joined, long Duration);
    internal readonly List<Visit> Visits = [];
    internal readonly List<Player> Players = [];
    private readonly Dictionary<string, DateTime> joins = [];
    private Visit? current;
    private string roomName = "";

    private static readonly Regex Record = new(
        @"^(?<date>\d{4}[.-]\d\d[.-]\d\d \d\d:\d\d:\d\d)(?:\.\d{1,6})?\s+(?:(?:Log|Debug|Info)\s*-\s*)?\[(?:Behaviour|RoomManager|NetworkManager)\]\s+(?<event>Entering Room:|Joining|OnLeftRoom|OnPlayerJoined|OnPlayerLeft)(?:\s+(?<value>.*))?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    internal static OutputLog Read(Stream stream, bool watching, CancellationToken ct)
    {
        var log = new OutputLog();
        using var reader = new StreamReader(stream, Encoding.UTF8, true, 16384, leaveOpen: true);
        var buffer = new char[16384];
        var line = new StringBuilder();
        var total = 0;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            total += read;
            if (total > MaxBytes) throw new InvalidDataException("Choose a log under 64 MB.");
            for (int i = 0; i < read; ++i)
            {
                if (buffer[i] == '\n')
                {
                    if (line.Length is > 19 and <= 4096) log.Parse(line.ToString().TrimEnd('\r'));
                    line.Clear();
                }
                else if (line.Length <= 4096) line.Append(buffer[i]);
            }
        }
        // While watching, wait for the next scan to complete a partially written line.
        if (!watching && line.Length is > 19 and <= 4096) log.Parse(line.ToString().TrimEnd('\r'));
        return log;
    }

    private void Parse(string line)
    {
        if (Visits.Count + Players.Count >= 50000) throw new InvalidDataException("Too many events in this log.");
        var match = Record.Match(line);
        if (!match.Success || !DateTime.TryParseExact(match.Groups["date"].Value.Replace('-', '.'),
            "yyyy.MM.dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal,
            out var at) || at > DateTime.UtcNow.AddMinutes(61)) return;
        var value = match.Groups["value"].Value.Trim();
        switch (match.Groups["event"].Value)
        {
            case "Entering Room:":
                roomName = value.Length <= 256 ? value : "";
                break;
            case "Joining" when value.StartsWith("wrld_", StringComparison.Ordinal):
                EndVisit(at);
                GameTarget target;
                try { target = GameTarget.Parse(value.TrimEnd('/')); }
                catch (InvalidDataException) { roomName = ""; return; }
                if (target.Instance.Length == 0) return;
                current = new Visit(at, target, roomName.Length == 0 ? target.World : roomName);
                Visits.Add(current);
                roomName = "";
                break;
            case "OnLeftRoom":
                EndVisit(at);
                roomName = "";
                break;
            case "OnPlayerJoined" or "OnPlayerLeft" when current != null && at >= current.At:
                var id = "";
                var pos = value.LastIndexOf(" (usr_", StringComparison.Ordinal);
                if (pos > 0 && value.EndsWith(')') && Guid.TryParseExact(value[(pos + 6)..^1], "D", out _))
                {
                    id = value[(pos + 2)..^1];
                    value = value[..pos];
                }
                if (value.Length is 0 or > 128 || value.Any(char.IsControl)) return;
                var joined = match.Groups["event"].Value == "OnPlayerJoined";
                var key = id.Length == 0 ? value : id;
                long duration = 0;
                if (joined) joins[key] = at;
                else if (joins.Remove(key, out var start)) duration = Math.Max(0, (long)(at - start).TotalMilliseconds);
                Players.Add(new(at, current.Room.Location, value, id, joined, duration));
                break;
        }
    }

    private void EndVisit(DateTime at)
    {
        if (current != null) current.Duration = Math.Max(0, (long)(at - current.At).TotalMilliseconds);
        current = null;
        joins.Clear();
    }
}
