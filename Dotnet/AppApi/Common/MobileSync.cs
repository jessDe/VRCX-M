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
    internal static volatile DockerSession? Docker;
    // Keep requests blocked when a selected server is unavailable or the user signs out.
    internal static volatile bool DockerOnly;
    private static string DockerMarker => Path.Combine(Program.AppDataDirectory, "server-active.txt");

    // Apply the stored choice before either renderer can request external
    // media. RestoreDocker will open the session during renderer startup.
    internal static void InitializeDockerMode() => DockerOnly = File.Exists(DockerMarker);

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
            if (DockerOnly || !LanAddresses().Contains(ip) || server != null || hub != null) throw new InvalidOperationException();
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
            Docker?.Dispose();
            Docker = null;
        }
    }

    private static string HubPath(string account) => Path.Combine(Program.AppDataDirectory,
        "server-" + DatabaseMerge.Prefix(account) + ".key");

    // Restore before the renderer starts its login/config requests. Recognize the
    // previous version's per-account pairing without requiring a new QR code.
    public string RestoreDocker(string lastAccount, bool reconnect)
    {
        lock (SyncLock)
        {
            if (Docker != null) return Docker.Peer.Account;
            var account = lastAccount;
            if (File.Exists(DockerMarker))
            {
                DockerOnly = true;
                try { account = File.ReadAllText(DockerMarker); }
                catch { return "unavailable"; }
                if (account.StartsWith("paused:", StringComparison.Ordinal))
                {
                    if (!reconnect) return account;
                    account = account["paused:".Length..];
                }
            }
            if (string.IsNullOrEmpty(account)) return DockerOnly ? "unavailable" : "";
            try
            {
                var path = HubPath(account);
                if (!File.Exists(path)) return DockerOnly ? "unavailable" : "";
                DockerOnly = true;
#if LINUX
                var code = File.ReadAllText(path);
#else
                var code = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null,
                    DataProtectionScope.CurrentUser));
#endif
                var selected = new DockerSession(code, Program.AppDataDirectory);
                if (selected.Peer.Account != account) throw new InvalidDataException();
                if (!File.Exists(DockerMarker)) File.WriteAllText(DockerMarker, account);
                Docker = selected;
                return account;
            }
            catch { return DockerOnly ? "unavailable" : ""; }
        }
    }

    public void PauseDocker()
    {
        lock (SyncLock)
        {
            if (Docker != null) File.WriteAllText(DockerMarker, "paused:" + Docker.Peer.Account);
            StopMobileSync();
        }
    }

    public string SelectDocker(string code, string expectedAccount)
    {
        lock (SyncLock)
        {
            if (server != null || hub != null) return "";
            try
            {
                var selected = new DockerSession(code.Trim(), Program.AppDataDirectory);
                var account = selected.Peer.Account;
                if (expectedAccount.Length != 0 && expectedAccount != account) return "";
                var path = HubPath(account);
                var temp = path + "." + Guid.NewGuid().ToString("N");
#if LINUX
                using (var file = new FileStream(temp, new FileStreamOptions { Mode = FileMode.CreateNew,
                    Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
                    file.Write(Encoding.UTF8.GetBytes(selected.Code));
#else
                File.WriteAllBytes(temp, ProtectedData.Protect(Encoding.UTF8.GetBytes(selected.Code), null, DataProtectionScope.CurrentUser));
#endif
                File.Move(temp, path, true);
                File.WriteAllText(DockerMarker, account);
                DockerOnly = true;
                Docker?.Dispose();
                Docker = selected;
                return account;
            }
            catch { return ""; }
        }
    }

#if LINUX
    // Electron runs browser requests outside the CEF request handler.
    public async System.Threading.Tasks.Task<string> DockerImage(string url)
    {
        if (!DockerOnly) return "";
        try
        {
            if (Docker is { } session && Uri.TryCreate(url, UriKind.Absolute, out var uri) && DockerSession.IsVrchat(uri))
            {
                var image = await session.Image(url);
                return $"data:{image.ContentType};base64,{Convert.ToBase64String(image.Bytes!)}";
            }
        }
        catch { }
        return "blocked";
    }
#endif
    public string ReadDockerPipeline() => Docker?.ReadEvents() ?? "{\"connected\":false,\"messages\":[]}";

    public async System.Threading.Tasks.Task<string> GetImageCacheUsage() =>
        (await (Docker ?? throw new InvalidOperationException()).Images.Settings()).ToJson();

    public async System.Threading.Tasks.Task<string> SetImageCacheLimit(int limitMiB) =>
        (await (Docker ?? throw new InvalidOperationException()).Images.Settings(limitMiB)).ToJson();

    public bool ConnectSyncHub(string code, string account)
    {
        lock (SyncLock)
        {
            if (server != null || hub != null) return false;
            try
            {
                if (code.Length > 0 && SelectDocker(code, account) != account) return false;
                if (Docker == null || Docker.Peer.Account != account) return false;
                File.WriteAllText(DockerMarker, account);
                hub = new HubClient(Docker, account, SQLite.Instance.SyncConnection);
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
            if (Docker != null && Docker.Peer.Account != account) throw new InvalidOperationException();
            if (account != "unavailable") File.Delete(HubPath(account));
            File.Delete(DockerMarker);
            StopMobileSync();
            DockerOnly = false;
        }
    }

    public void SyncHubNow() { lock (SyncLock) hub?.SyncNow(); }
    public void ResolveHubMemo(string kind, string id, bool keepPc)
    {
        lock (SyncLock) hub?.Resolve(kind, id, keepPc);
    }
}
