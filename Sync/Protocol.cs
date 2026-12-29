#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace VRCX.Sync;

internal record Entry(string Kind, string Id, string Name, string Detail, string Groups, string Memo);
internal record Activity(string Date, string Event, string Name);
internal record Edit(string Kind, string Id, string Original, string Text);
internal record Request(string Token, string Account, List<Edit> Edits, string? UserCode = null, bool Merge = false,
    bool Desktop = false, string? Channel = null, bool Revisions = false);
internal sealed record ApiCall(string Path, string Method, string? Body, string? ContentType);
internal sealed record InstanceTime(string UserId, string Location, long Since);
internal sealed record InstanceSnapshot(string Account, long Now, InstanceTime[] People);
internal sealed record ApiReply(int Status, string Body, string? ContentType = null, byte[]? Bytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstanceSnapshot? Timers = null);
internal record Handshake(string Account, string? Peer = null, bool Revisions = false);
internal record MergePage(string Table, long Cursor, long After, bool More, List<string?[]> Rows);
internal record Snapshot(string Account, List<Entry> Entries, List<Activity> Recent, bool FeedTracking = false);
internal record Library(Snapshot Data, List<Edit> Pending, DateTimeOffset Updated)
{
    internal static Library Empty => new(new("", [], []), [], default);

    // Two-minute foreground sync plus a short allowance for a slow response.
    // Use the client's receipt time, never a clock or duration supplied by a peer.
    [JsonIgnore]
    internal long FeedUntil => Data.FeedTracking ? Updated.AddSeconds(150).ToUnixTimeMilliseconds() : 0;

    // Keep unsent changes even if the PC removed a favorite or friend in the meantime.
    internal Library Merge(Snapshot next)
    {
        if (Data.Account.Length > 0 && next.Account != Data.Account)
            throw new InvalidDataException("Forget the previous account before switching.");
        var index = new Dictionary<(string, string), Entry>();
        foreach (var item in next.Entries)
            index.Add((item.Kind, item.Id), item);
        var remaining = new List<Edit>();
        foreach (var edit in Pending)
        {
            if (!index.TryGetValue((edit.Kind, edit.Id), out var item))
            {
                if (edit.Text.Length == 0) continue;
                item = new(edit.Kind, edit.Id, edit.Id, "", "", "");
                next.Entries.Add(item);
            }
            if (item.Memo != edit.Text) remaining.Add(edit);
        }
        return new(next, remaining, DateTimeOffset.UtcNow);
    }
}

[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(ApiCall))]
[JsonSerializable(typeof(ApiReply))]
[JsonSerializable(typeof(InstanceSnapshot))]
[JsonSerializable(typeof(Handshake))]
[JsonSerializable(typeof(MergePage))]
[JsonSerializable(typeof(Snapshot))]
[JsonSerializable(typeof(Library))]
internal partial class SyncJson : JsonSerializerContext { }

internal static class Protocol
{
    internal const int MaxRequest = 4 * 1024 * 1024;
    internal const int MaxResponse = 64 * 1024 * 1024;
    internal const int MaxCall = 18 * 1024 * 1024;
    internal const int MaxReply = 32 * 1024 * 1024;
    internal const int MaxEvent = 4 * 1024 * 1024;
    internal const int MaxEdits = 50;
    internal const int MaxMemo = 4096;
    internal const string SocketPath = "/vrcx/sync";

    internal static bool IsDomain(string name)
    {
        if (name.Length > 253 || IPAddress.TryParse(name, out _)) return false;
        var labels = name.Split('.');
        if (labels.Length < 2 || labels[^1].Length < 2 || !char.IsAsciiLetter(labels[^1][0])) return false;
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-') return false;
            foreach (var ch in label)
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '-') return false;
        }
        return true;
    }

    internal static bool IsLan(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168);
    }

    internal static async Task<byte[]> Read(Stream stream, int limit, CancellationToken ct)
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (length <= 0 || length > limit) throw new InvalidDataException("Invalid sync message size.");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return data;
    }

    internal static async Task Write(Stream stream, byte[] data, int limit, CancellationToken ct)
    {
        if (data.Length > limit) throw new InvalidDataException("Sync message exceeds the size limit.");
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, data.Length);
        await stream.WriteAsync(prefix, ct).ConfigureAwait(false);
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
    }
}
