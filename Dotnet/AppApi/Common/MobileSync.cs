#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using VRCX.Sync;

namespace VRCX;

public partial class AppApi
{
    private static readonly object SyncLock = new();
    private static SyncServer? server;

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
                code = server?.Code,
                login = server?.PendingLogin,
                status = server?.Status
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
            if (server == null) return "[]";
            var ids = server.Changed.Keys;
            foreach (var id in ids) server.Changed.TryRemove(id, out _);
            return JsonSerializer.Serialize(ids);
        }
    }

    public void StartMobileSync(string address, string account)
    {
        lock (SyncLock)
        {
            var ip = IPAddress.Parse(address);
            if (!LanAddresses().Contains(ip) || server != null) throw new InvalidOperationException();
            server = new SyncServer(ip, 47853, account, SQLite.Instance.SyncConnection);
        }
    }

    public void StopMobileSync()
    {
        lock (SyncLock)
        {
            server?.Dispose();
            server = null;
        }
    }
}
