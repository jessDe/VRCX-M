#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace VRCX.Sync;

// An outbound client. The PC never needs a listening port in server mode.
internal sealed class HubClient : IDisposable
{
    internal record Conflict(string Kind, string Id, string Local, string Remote);
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly SyncDatabase database;
    private readonly Pairing peer;
    private readonly string key;
    internal readonly string Code;
    internal readonly ConcurrentDictionary<string, bool> Changed = new();
    internal volatile string Status = "Connecting to server";
    private long feedUntil;
    internal string? FeedOwner => Interlocked.Read(ref feedUntil) > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        ? peer.Account : null;
    internal volatile Conflict[] Conflicts = [];
    private readonly ConcurrentDictionary<Conflict, bool> decisions = new();

    // Use the active peer so sync downloads appear in the same meter as media.
    internal HubClient(DockerSession session, string account, string connectionString)
        : this(session.Peer, account, connectionString) => Code = session.Code;

    internal HubClient(Pairing pairing, string account, string connectionString)
    {
        peer = pairing;
        if (!peer.IsServer || peer.Account != account) throw new InvalidDataException("Use the matching server code.");
        Code = "";
        key = Convert.ToHexString(peer.Pin) + ":" + account;
        database = new(connectionString, account);
    }

    internal void Start() => _ = Task.Run(Run);
    internal void SyncNow()
    {
        try { wake.Release(); } catch (SemaphoreFullException) { }
    }
    internal void Resolve(string kind, string id, bool keepPc)
    {
        var item = Conflicts.FirstOrDefault(c => c.Kind == kind && c.Id == id);
        if (item == null) return;
        decisions[item] = keepPc;
        SyncNow();
    }

    private async Task Run()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                Status = "Merging with server";
                await Sync(stop.Token);
                Status = $"Server synced at {DateTime.Now:T}. " + (FeedOwner == null
                    ? "Check VRChat tracking on Docker." : "Docker is recording the Feed.");
            }
            catch (Exception) when (!stop.IsCancellationRequested)
            {
                Interlocked.Exchange(ref feedUntil, 0);
                Status = "Server sync failed. Check the pairing and network. Retrying in two minutes.";
            }
            catch (Exception) { return; }
            try { await wake.WaitAsync(TimeSpan.FromMinutes(2), stop.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static Dictionary<(string Kind, string Id), string> Memos(Snapshot snapshot) =>
        snapshot.Entries.Where(x => x.Memo != "").ToDictionary(x => (x.Kind, x.Id), x => x.Memo);

    // Keep only the last agreed text per peer. Missing keys are deletions only
    // when the memo was previously known to exist on both sides.
    internal async Task Sync(CancellationToken ct)
    {
        using var db = database.Open();
        var local = Memos(database.Exchange([], ct));
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS vrcx_hub_memos (peer TEXT,kind TEXT,id TEXT,memo TEXT,PRIMARY KEY(peer,kind,id))";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT kind,id,memo FROM vrcx_hub_memos WHERE peer=@peer";
        cmd.Parameters.AddWithValue("@peer", key);
        var previous = new Dictionary<(string Kind, string Id), string>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) previous[(reader.GetString(0), reader.GetString(1))] = reader.GetString(2);

        var upload = new List<Edit>();
        foreach (var k in local.Keys.Union(previous.Keys))
        {
            var value = local.GetValueOrDefault(k, "");
            var before = previous.GetValueOrDefault(k, "");
            if (value == before || value.Length > Protocol.MaxMemo || before.Length > Protocol.MaxMemo) continue;
            var decision = decisions.Keys.FirstOrDefault(c => c.Kind == k.Kind && c.Id == k.Id && c.Local == value);
            if (decision != null && decisions.TryGetValue(decision, out var keepPc))
            {
                if (!keepPc) continue;
                before = decision.Remote;
            }
            upload.Add(new(k.Kind, k.Id, before, value));
        }
        // Only merge the history once, even when importing a large memo library.
        Library result = Library.Empty;
        var batches = upload.Chunk(Protocol.MaxEdits).DefaultIfEmpty(Array.Empty<Edit>());
        bool first = true;
        long confirmedUntil = 0;
        foreach (var batch in batches)
        {
            result = await peer.SyncAsync(Library.Empty with { Pending = [..batch] }, ct, first ? db : null, first);
            if (first) confirmedUntil = result.FeedUntil;
            first = false;
        }
        ct.ThrowIfCancellationRequested();
        var remote = Memos(result.Data);
        var conflicts = new List<Conflict>();
        var download = new List<Edit>();
        foreach (var k in local.Keys.Union(previous.Keys).Union(remote.Keys))
        {
            var value = local.GetValueOrDefault(k, "");
            var other = remote.GetValueOrDefault(k, "");
            if (value == other) continue;
            var problem = new Conflict(k.Kind, k.Id, value, other);
            if ((previous.GetValueOrDefault(k, "") == value ||
                 (decisions.TryGetValue(problem, out var keepPc) && !keepPc)) && other.Length <= Protocol.MaxMemo)
                download.Add(new(k.Kind, k.Id, value, other));
            else conflicts.Add(problem);
        }
        // Exchange compares local text again inside the transaction, protecting
        // changes made while the network transfer was in flight.
        var actual = Memos(database.Exchange(download, ct));
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        foreach (var k in actual.Keys.Union(previous.Keys).Union(remote.Keys))
        {
            ct.ThrowIfCancellationRequested();
            var value = actual.GetValueOrDefault(k, "");
            if (value != remote.GetValueOrDefault(k, "") || value == previous.GetValueOrDefault(k, "")) continue;
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@peer", key);
            cmd.Parameters.AddWithValue("@kind", k.Kind);
            cmd.Parameters.AddWithValue("@id", k.Id);
            cmd.Parameters.AddWithValue("@memo", value);
            cmd.CommandText = value == "" ? "DELETE FROM vrcx_hub_memos WHERE peer=@peer AND kind=@kind AND id=@id"
                : "INSERT OR REPLACE INTO vrcx_hub_memos VALUES (@peer,@kind,@id,@memo)";
            cmd.ExecuteNonQuery();
            if (k.Kind == "Friend") Changed[k.Id] = true;
        }
        tx.Commit();
        Interlocked.Exchange(ref feedUntil, confirmedUntil);
        Conflicts = conflicts.ToArray();
        decisions.Clear();
        Changed["@history"] = true;
    }

    public void Dispose() => stop.Cancel();
}
