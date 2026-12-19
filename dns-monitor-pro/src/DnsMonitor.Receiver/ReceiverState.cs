using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using DnsMonitor.Data;
using DnsMonitor.Shared;
using DnsMonitor.Shared.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DnsMonitor.Receiver;

/// <summary>Komplet obiektów dostępu do bazy; wymieniany w całości po odtworzeniu uszkodzonej bazy.</summary>
public sealed class DbBundle : IDisposable
{
    public EventStore Store { get; }
    public AdminStore Admin { get; }
    public AssignmentStore Assignments { get; }
    public Maintenance Maintenance { get; }

    public DbBundle(string path, int backfillSeconds)
    {
        Store = new EventStore(path);
        Admin = new AdminStore(Store);
        Assignments = new AssignmentStore(Store, backfillSeconds);
        Maintenance = new Maintenance(Store);
    }

    public void Dispose() => Store.Dispose();
}

/// <summary>Certyfikaty odbiornika: lokalne CA oraz certyfikat serwera TLS. Klucze chronione przez DPAPI.</summary>
public sealed class ReceiverPki : IDisposable
{
    public X509Certificate2 Ca { get; }
    public X509Certificate2 Server { get; }

    private ReceiverPki(X509Certificate2 ca, X509Certificate2 server)
    {
        Ca = ca;
        Server = server;
    }

    public static string Dir(string root) => Path.Combine(root, "pki");

    public static ReceiverPki LoadOrCreate(string root)
    {
        var dir = Dir(root);
        Directory.CreateDirectory(dir);
        string caPath = Path.Combine(dir, "ca.pfx.sec"), serverPath = Path.Combine(dir, "server.pfx.sec");
        X509Certificate2 ca;
        if (File.Exists(caPath))
        {
            ca = Pki.LoadPfx(SecretFile.Read(caPath), null);
        }
        else
        {
            ca = Pki.CreateCa($"DNS Monitor Pro CA ({Environment.MachineName})");
            SecretFile.Write(caPath, Pki.ExportPfx(ca, null));
            File.WriteAllBytes(Path.Combine(dir, "ca.cer"), ca.RawData);
            if (File.Exists(serverPath)) File.Delete(serverPath);
        }

        X509Certificate2? server = null;
        if (File.Exists(serverPath))
        {
            server = Pki.LoadPfx(SecretFile.Read(serverPath), null);
            if (server.NotAfter < DateTime.Now.AddDays(30) || !Pki.ValidateAgainstCa(server, ca, true, out _))
            {
                server.Dispose();
                server = null;
            }
        }
        if (server == null)
        {
            server = Pki.IssueServerCertificate(ca, LocalNames());
            SecretFile.Write(serverPath, Pki.ExportPfx(server, null));
        }
        return new ReceiverPki(ca, server);
    }

    private static IEnumerable<string> LocalNames()
    {
        var names = new List<string> { Environment.MachineName, "localhost", "127.0.0.1" };
        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            if (!string.IsNullOrEmpty(props.DomainName)) names.Add($"{props.HostName}.{props.DomainName}");
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork) names.Add(ua.Address.ToString());
            }
        }
        catch (NetworkInformationException) { /* nazwy w certyfikacie są wyłącznie informacyjne */ }
        return names;
    }

    public void Dispose()
    {
        Ca.Dispose();
        Server.Dispose();
    }
}

/// <summary>Wspólny stan usługi odbiornika.</summary>
public sealed class ReceiverState : IDisposable
{
    private readonly ILogger _log;
    private readonly object _dbLock = new();
    private readonly ConcurrentDictionary<string, string> _warnings = new();
    private volatile Dictionary<string, (long Id, Guid Guid)> _collectors = new(StringComparer.OrdinalIgnoreCase);
    private long _collectorsLoadedTick;
    private readonly long[] _rate = new long[16];
    private long _rateSecond;

    public string Root { get; }
    public string SettingsPath { get; }
    public volatile ReceiverSettings Settings;
    public ReceiverPki Pki { get; }
    public AlertEngine Alerts { get; }
    public DbBundle? Db { get; private set; }
    public long StartedMs { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long? LastBackupMs, LastRetentionMs, LastIntegrityMs;
    public volatile bool RecoveryNeeded;
    public Action? NewClientSeen;
    private readonly ConcurrentDictionary<long, byte> _knownClients = new();

    public ReceiverState(string root, ReceiverSettings settings, ILogger log)
    {
        Root = root;
        SettingsPath = Path.Combine(root, "receiver.json");
        Settings = settings;
        _log = log;
        Pki = ReceiverPki.LoadOrCreate(root);
        Alerts = new AlertEngine(() => Settings.Alerts);
        OpenDatabase();
    }

    /// <summary>Otwiera bazę; uszkodzoną odsuwa do kwarantanny i tworzy nową, żeby zbieranie danych trwało dalej.</summary>
    public void OpenDatabase()
    {
        lock (_dbLock)
        {
            Db?.Dispose();
            Db = null;
            string path = Settings.DatabasePath;
            try
            {
                Db = new DbBundle(path, Settings.Identification.BackfillSeconds);
                if (Database.FileSizeBytes(path) < 512L * 1024 * 1024)
                {
                    List<string> problems = new();
                    Db.Store.Maintenance(c => problems = Database.QuickCheck(c));
                    LastIntegrityMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (problems.Count > 0) throw new SqliteException("Kontrola integralności: " + string.Join("; ", problems.Take(3)), 11);
                }
            }
            catch (SqliteException ex) when (Database.IsCorruption(ex))
            {
                Db?.Dispose();
                Db = null;
                string moved = Database.Quarantine(path);
                _log.LogCritical("Baza danych jest uszkodzona ({Error}). Plik przeniesiono do {Path}; utworzono nową bazę.", ex.Message, moved);
                Db = new DbBundle(path, Settings.Identification.BackfillSeconds);
                RestoreCollectorMirror(Db);
                Db.Admin.Audit("SYSTEM", "database-recovered",
                    $"Wykryto uszkodzenie bazy ({ex.Message}). Uszkodzony plik: {moved}. Utworzono nową bazę; lista sparowanych kolektorów została odtworzona.",
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                SetWarning("db-recovered", $"Baza danych była uszkodzona i została utworzona od nowa. Uszkodzony plik: {moved}. Dane historyczne można odzyskać z kopii zapasowej.");
            }
            RecoveryNeeded = false;
            _collectorsLoadedTick = 0;
            _knownClients.Clear();
        }
    }

    public void SetWarning(string key, string? message)
    {
        if (message == null) _warnings.TryRemove(key, out _);
        else _warnings[key] = message;
    }

    public List<string> Warnings() => _warnings.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();

    public void ReloadCollectors()
    {
        var db = Db;
        if (db == null) return;
        _collectors = db.Admin.ActiveCollectors();
        _collectorsLoadedTick = Environment.TickCount64;
    }

    /// <summary>Zwraca kolektor dla odcisku certyfikatu (SHA-256) albo null, gdy nieznany lub odwołany.</summary>
    public (long Id, Guid Guid)? FindCollector(string thumbprint)
    {
        long age = Environment.TickCount64 - _collectorsLoadedTick;
        if (_collectorsLoadedTick == 0 || age > 30_000) ReloadCollectors();
        if (_collectors.TryGetValue(thumbprint, out var c)) return c;
        // Świeżo sparowany kolektor (np. poleceniem CLI): odśwież listę, ale nie częściej niż co 2 s.
        if (Environment.TickCount64 - _collectorsLoadedTick > 2000)
        {
            ReloadCollectors();
            if (_collectors.TryGetValue(thumbprint, out c)) return c;
        }
        return null;
    }

    public void CountIngested(int events)
    {
        long sec = Environment.TickCount64 / 1000;
        lock (_rate)
        {
            if (sec != _rateSecond)
            {
                for (long s = Math.Max(_rateSecond + 1, sec - _rate.Length + 1); s <= sec; s++) _rate[s % _rate.Length] = 0;
                _rateSecond = sec;
            }
            _rate[sec % _rate.Length] += events;
        }
    }

    public double IngestPerSecond()
    {
        long sec = Environment.TickCount64 / 1000;
        lock (_rate)
        {
            long sum = 0;
            for (long s = sec - 10; s < sec; s++)
                if (s > _rateSecond - _rate.Length && s <= _rateSecond) sum += _rate[s % _rate.Length];
            return sum / 10.0;
        }
    }

    public void NoteClients(IEnumerable<long> ipIds)
    {
        bool any = false;
        foreach (var id in ipIds) any |= _knownClients.TryAdd(id, 0);
        if (any) NewClientSeen?.Invoke();
    }

    public long DiskFreeBytes()
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Settings.ResolveDataDirectory()))!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return long.MaxValue;
        }
    }

    public PairResult PairCollector(string name, string receiverHost, string user)
    {
        var db = Db ?? throw new InvalidOperationException("Baza danych jest niedostępna.");
        name = name.Trim();
        receiverHost = receiverHost.Trim();
        if (name.Length is 0 or > 64) throw new ArgumentException("Nazwa kolektora musi mieć od 1 do 64 znaków.");
        if (receiverHost.Length == 0 || Uri.CheckHostName(receiverHost) == UriHostNameType.Unknown)
            throw new ArgumentException("Podaj nazwę lub adres IP komputera z odbiornikiem.");
        var id = Guid.NewGuid();
        using var cert = Shared.Security.Pki.IssueClientCertificate(Pki.Ca, id, name);
        string passphrase = Shared.Security.Pki.GeneratePassphrase();
        string host = receiverHost.Contains(':') && IPAddress.TryParse(receiverHost, out _) ? $"[{receiverHost}]" : receiverHost;
        var bundle = new PairingBundle
        {
            CollectorId = id,
            Name = name,
            ReceiverUrls = { $"https://{host}:{Settings.ListenPort}" },
            CaCertificate = Convert.ToBase64String(Pki.Ca.RawData),
            ClientPfx = Convert.ToBase64String(Shared.Security.Pki.ExportPfx(cert, passphrase)),
        };
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.Admin.RegisterCollector(id, name, Shared.Security.Pki.Thumbprint(cert), now);
        db.Admin.Audit(user, "collector-paired", $"Sparowano kolektor \"{name}\" ({id}); adres odbiornika: {receiverHost}.", now);
        ReloadCollectors();
        SaveCollectorMirror();
        return new PairResult { CollectorId = id, BundleJson = bundle.ToJson(), Passphrase = passphrase };
    }

    private sealed class CollectorMirror
    {
        public string Guid { get; set; } = "";
        public string Name { get; set; } = "";
        public string Thumbprint { get; set; } = "";
        public long Created { get; set; }
        public bool Revoked { get; set; }
    }

    private string MirrorPath => Path.Combine(ReceiverPki.Dir(Root), "collectors.json");

    /// <summary>
    /// Kopia listy sparowanych kolektorów poza bazą — dzięki niej odtworzenie uszkodzonej bazy
    /// nie wymaga ponownego parowania.
    /// </summary>
    public void SaveCollectorMirror()
    {
        var db = Db;
        if (db == null) return;
        try
        {
            var list = new AdminQuery(db.Store.DatabasePath).Collectors()
                .Select(c => new CollectorMirror { Guid = c.Guid, Name = c.Name, Thumbprint = c.Thumbprint, Created = c.Created, Revoked = c.Revoked }).ToList();
            JsonFile.Save(MirrorPath, list);
        }
        catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException)
        {
            _log.LogWarning("Nie udało się zapisać kopii listy kolektorów: {Error}", ex.Message);
        }
    }

    private void RestoreCollectorMirror(DbBundle db)
    {
        try
        {
            if (!File.Exists(MirrorPath)) return;
            var list = JsonFile.Load<List<CollectorMirror>>(MirrorPath);
            db.Store.Write((conn, tx) =>
            {
                foreach (var c in list)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT OR IGNORE INTO collectors(guid, name, thumbprint, created, revoked) VALUES($g, $n, $t, $c, $r)";
                    cmd.Parameters.AddWithValue("$g", c.Guid);
                    cmd.Parameters.AddWithValue("$n", c.Name);
                    cmd.Parameters.AddWithValue("$t", c.Thumbprint);
                    cmd.Parameters.AddWithValue("$c", c.Created);
                    cmd.Parameters.AddWithValue("$r", c.Revoked ? 1 : 0);
                    cmd.ExecuteNonQuery();
                }
            });
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or SqliteException)
        {
            _log.LogError("Nie udało się odtworzyć listy kolektorów: {Error}", ex.Message);
        }
    }

    public void Dispose()
    {
        lock (_dbLock)
        {
            Db?.Dispose();
            Db = null;
        }
        Pki.Dispose();
    }
}
