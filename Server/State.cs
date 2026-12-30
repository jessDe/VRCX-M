using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using VRCX.Sync;

namespace VRCX.Server;

internal sealed class State(string root, string account, IPAddress host, string? domain = null)
{
    internal const int Port = 47853;
    private const int DefaultMediaCacheMiB = 10 * 1024;
    internal int MediaCacheMiB { get; init; } = DefaultMediaCacheMiB;
    internal string Account => account;
    internal IPAddress Host => host;
    internal string? Domain => domain;
    internal string InstanceSession { get; private set; } = "";
    internal void BeginInstanceSession() => InstanceSession = Guid.NewGuid().ToString("N");
    internal string Connection => new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(root, "vrcx.sqlite"), DefaultTimeout = 8 }.ToString();
    internal string FilePath(string name) => Path.Combine(root, name);
    internal string? Read(string name) => File.Exists(FilePath(name)) ? File.ReadAllText(FilePath(name)).Trim() : null;
    internal void Save(string name, string text, bool overwrite = true)
    {
        var temp = FilePath(name + "." + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(temp, text);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, FilePath(name), overwrite);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    internal static State Load()
    {
        var cacheMiB = DefaultMediaCacheMiB;
        if (Environment.GetEnvironmentVariable("VRCX_MEDIA_CACHE_MB") is { } cache &&
            (!int.TryParse(cache, out cacheMiB) || cacheMiB is < 0 or > 65536))
            throw new InvalidDataException("Set VRCX_MEDIA_CACHE_MB to 0 through 65536 MiB.");
        var user = Environment.GetEnvironmentVariable("VRCX_ACCOUNT") ?? "";
        if (!user.StartsWith("usr_", StringComparison.Ordinal) || !Guid.TryParseExact(user[4..], "D", out _))
            throw new InvalidDataException("Set VRCX_ACCOUNT to your VRChat usr_ UUID.");
        var root = Environment.GetEnvironmentVariable("VRCX_DATA") ?? "data";
        if (Environment.GetEnvironmentVariable("VRCX_DOMAIN") is { Length: > 0 } name)
        {
            if (!Protocol.IsDomain(name))
                throw new InvalidDataException("Set VRCX_DOMAIN to a hostname such as sync.example.com without URL, path or port.");
            return new(root, user, IPAddress.Loopback, name) { MediaCacheMiB = cacheMiB };
        }
        if (!IPAddress.TryParse(Environment.GetEnvironmentVariable("VRCX_HOST"), out var ip) || !Protocol.IsLan(ip))
            throw new InvalidDataException("Set VRCX_HOST to the private IPv4 address clients use to reach Docker.");
        return new(root, user, ip) { MediaCacheMiB = cacheMiB };
    }

    internal void Initialize()
    {
        BeginInstanceSession();
        Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (Read("account") is { } owner && owner != account)
            throw new InvalidDataException("Volume belongs to another account. Use a separate volume.");
        if (Read("account") == null)
        {
            if (File.Exists(FilePath("vrcx.sqlite"))) throw new InvalidDataException("Missing volume account marker.");
            Save("account", account);
        }
        if (Read("identity") == null)
        {
            using var rsa = RSA.Create(3072);
            var request = new CertificateRequest("CN=VRCX Server", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(5));
            Save("identity", Convert.ToBase64String(cert.Export(X509ContentType.Pfx)));
        }
        // Existing pairing secrets were issued for database sync alone.
        // Upgrading the host must not silently grant them VRChat account access.
        if (Read("token") == null) Rotate();
        if (Read("account-token") == null) Save("account-token", NewToken());
        using var db = new SqliteConnection(Connection);
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL";
        cmd.ExecuteNonQuery();
        using var source = new StreamReader(typeof(State).Assembly.GetManifestResourceStream("schema.js")!);
        var schema = source.ReadToEnd();
        var prefix = DatabaseMerge.Prefix(account);
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        foreach (Match m in Regex.Matches(schema, @"`(CREATE (?:TABLE|INDEX) IF NOT EXISTS [^`]+)`"))
        {
            cmd.CommandText = m.Groups[1].Value.Replace("${dbVars.userPrefix}", prefix);
            cmd.ExecuteNonQuery();
        }
        // Tracker-only state is local to this account volume. It is never exported as Feed data.
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS tracker_profiles (
                user_id TEXT PRIMARY KEY, snapshot TEXT NOT NULL, observed INTEGER NOT NULL,
                session TEXT NOT NULL, refresh INTEGER NOT NULL, image TEXT, thumbnail TEXT
            );
            -- Queue pre-upgrade profiles for the paced worker. New snapshots
            -- include TrustLevel even when its value is still unknown (null).
            UPDATE tracker_profiles SET refresh=0
            WHERE session<>'' AND refresh>0 AND json_type(snapshot,'$.TrustLevel') IS NULL;
            CREATE TABLE IF NOT EXISTS tracker_avatars (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, user_id TEXT NOT NULL, display_name TEXT NOT NULL,
                created_at TEXT NOT NULL, image TEXT NOT NULL, thumbnail TEXT NOT NULL,
                initial INTEGER NOT NULL, explicit_avatar INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS tracker_avatars_user ON tracker_avatars(user_id,seq);
            CREATE TABLE IF NOT EXISTS tracker_instances (
                user_id TEXT PRIMARY KEY, location TEXT NOT NULL, since INTEGER NOT NULL,
                observed INTEGER NOT NULL, session TEXT NOT NULL, pending_until INTEGER NOT NULL, removed INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS {prefix}_tracker_status_idx ON {prefix}_feed_status(user_id,created_at,id);
            CREATE INDEX IF NOT EXISTS {prefix}_tracker_gps_idx ON {prefix}_feed_gps(user_id,created_at,id);
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
        new DatabaseMerge(db, account).Identity();
    }

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal void Rotate()
    {
        Save("token", NewToken());
        Save("account-token", NewToken());
    }
    internal X509Certificate2 Certificate() => X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(Read("identity")!), null);
    internal string Code()
    {
        using var cert = Certificate();
        var endpoint = domain == null ? $"vrcx3|{host}|{Port}" : $"vrcx4|{domain}|443";
        return $"{endpoint}|{cert.GetCertHashString(HashAlgorithmName.SHA256)}|{Read("account-token")}|{account}";
    }
}
