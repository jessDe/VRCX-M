#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Security.Cryptography;
using System.IO;
using System.Text;
using VRCX.Sync;

namespace VRCX;

public partial class AppApi
{
    private static readonly object SyncLock = new();
    private static SyncServer? server;
    private static HubClient? hub;

    private static IEnumerable<IPAddress> LanAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address).Where(Protocol.IsLan).Distinct();

    public string MobileSyncInfo()
    {
        lock (SyncLock)
            return JsonSerializer.Serialize(new
            {
                addresses = LanAddresses().Select(a => a.ToString()),
                code = server?.Code ?? hub?.Code,
                hub = hub != null,
                conflicts = hub?.Conflicts,
                login = server?.PendingLogin,
                status = server?.Status ?? hub?.Status
            });
    }

    public bool TakeMobileLogin(string account, string userCode)
    {
        lock (SyncLock) return server?.TakeLogin(account, userCode) == true;
    }

    public string MobileSyncChanges()
    {
        lock (SyncLock)
        {
            var changes = server?.Changed ?? hub?.Changed;
            if (changes == null) return "[]";
            var ids = changes.Keys.ToList();
            foreach (var id in ids) changes.TryRemove(id, out _);
            if (hub?.FeedOwner is { } account) ids.Add("@feed:" + account);
            return JsonSerializer.Serialize(ids);
        }
    }

    public void StartMobileSync(string address, string account)
    {
        lock (SyncLock)
        {
            var ip = IPAddress.Parse(address);
            if (!LanAddresses().Contains(ip) || server != null || hub != null) throw new InvalidOperationException();
            server = new SyncServer(ip, 47853, account, SQLite.Instance.SyncConnection);
        }
    }

    public void StopMobileSync()
    {
        lock (SyncLock)
        {
            server?.Dispose();
            server = null;
            hub?.Dispose();
            hub = null;
        }
    }

    private static string HubPath(string account) => Path.Combine(Program.AppDataDirectory,
        "server-" + DatabaseMerge.Prefix(account) + ".key");

    public bool ConnectSyncHub(string code, string account)
    {
        lock (SyncLock)
        {
            if (server != null || hub != null) return false;
            try
            {
                var path = HubPath(account);
                bool restore = string.IsNullOrEmpty(code);
                if (restore && !File.Exists(path)) return false;
#if LINUX
                if (restore) code = File.ReadAllText(path);
#else
                if (restore) code = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null,
                    DataProtectionScope.CurrentUser));
#endif
                var link = new HubClient(code, account, SQLite.Instance.SyncConnection);
                if (!restore)
                {
#if LINUX
                    var temp = path + "." + Guid.NewGuid().ToString("N");
                    using (var file = new FileStream(temp, new FileStreamOptions { Mode = FileMode.CreateNew,
                        Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
                        file.Write(Encoding.UTF8.GetBytes(code));
                    File.Move(temp, path, true);
#else
                    File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(code), null, DataProtectionScope.CurrentUser));
#endif
                }
                hub = link;
                hub.Start();
                return true;
            }
            catch { return false; }
        }
    }

    public void ForgetSyncHub(string account)
    {
        lock (SyncLock)
        {
            File.Delete(HubPath(account));
            hub?.Dispose();
            hub = null;
        }
    }

    public void SyncHubNow() { lock (SyncLock) hub?.SyncNow(); }
    public void ResolveHubMemo(string kind, string id, bool keepPc)
    {
        lock (SyncLock) hub?.Resolve(kind, id, keepPc);
    }
}
