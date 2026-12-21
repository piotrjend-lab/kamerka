using System.DirectoryServices.Protocols;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using DnsMonitor.Data;
using DnsMonitor.Shared;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DnsMonitor.Receiver;

public sealed record DirectoryComputer(string Name, string? DnsHostName, string? OperatingSystem, string? DistinguishedName);

public sealed record DhcpLease(string Ip, string HostName, string? Mac, long? StartMs, long? EndMs);

public interface IComputerDirectory
{
    Task<IReadOnlyList<DirectoryComputer>> GetComputersAsync(CancellationToken ct);
}

public interface INameResolver
{
    /// <summary>Rekord PTR: nazwa hosta dla adresu albo null.</summary>
    Task<string?> ReverseAsync(string ip, CancellationToken ct);
    /// <summary>Rekordy A/AAAA: adresy dla nazwy (pusta lista, gdy nazwa nie istnieje).</summary>
    Task<IReadOnlyList<string>> ForwardAsync(string hostName, CancellationToken ct);
}

public interface ILeaseSource
{
    DhcpLease? Find(string ip, long nowMs);
}

/// <summary>Zebrane dowody dotyczące jednego adresu IP.</summary>
public sealed class IdentityEvidence
{
    /// <summary>Komputery z Active Directory, których rekord A wskazuje ten adres.</summary>
    public List<DirectoryComputer> DirectoryMatches { get; set; } = new();
    public string? PtrName { get; set; }
    /// <summary>Czy nazwa z PTR rozwiązuje się z powrotem na ten adres (FCrDNS).</summary>
    public bool PtrForwardConfirmed { get; set; }
    public DhcpLease? Lease { get; set; }
    /// <summary>Wpis AD odpowiadający nazwie z PTR lub z dzierżawy (jeśli istnieje).</summary>
    public DirectoryComputer? DirectoryByName { get; set; }
}

/// <summary>
/// Reguły decyzyjne identyfikacji. Tożsamość jest „potwierdzona” tylko przy zgodności niezależnych źródeł;
/// w razie sprzeczności lub pojedynczego słabego dowodu zwracany jest kandydat niepotwierdzony, a interfejs
/// pokazuje „Nieznany komputer / identyfikacja niepotwierdzona”.
/// </summary>
public static class IdentityDecider
{
    public static string ShortName(string host)
    {
        host = host.Trim().TrimEnd('.');
        int dot = host.IndexOf('.');
        return (dot > 0 && !IPAddress.TryParse(host, out _) ? host[..dot] : host).ToUpperInvariant();
    }

    public static IdentityResult? Decide(IdentityEvidence e)
    {
        string? ptrShort = e.PtrName != null ? ShortName(e.PtrName) : null;

        // 1. Aktywna dzierżawa DHCP: serwer DHCP wie, komu wydał adres, i zna początek dzierżawy.
        if (e.Lease is { HostName.Length: > 0 } lease)
        {
            string leaseShort = ShortName(lease.HostName);
            bool conflict = e.DirectoryMatches.Count > 0 && e.DirectoryMatches.All(c => !Same(c.Name, leaseShort));
            if (!conflict)
            {
                var ad = e.DirectoryMatches.FirstOrDefault(c => Same(c.Name, leaseShort)) ?? e.DirectoryByName;
                return new IdentityResult(leaseShort, true, ad != null ? "DHCP+AD" : "DHCP",
                    ad?.DnsHostName ?? lease.HostName, ad?.OperatingSystem, ad?.DistinguishedName, lease.Mac, lease.StartMs);
            }
            return new IdentityResult(leaseShort, false, "konflikt: DHCP ≠ AD/DNS", Mac: lease.Mac);
        }

        // 2. Dokładnie jeden komputer z AD ma rekord A wskazujący ten adres.
        if (e.DirectoryMatches.Count == 1)
        {
            var c = e.DirectoryMatches[0];
            if (ptrShort != null && !Same(ptrShort, c.Name))
                return new IdentityResult(ShortName(c.Name), false, "konflikt: rekord A ≠ PTR");
            return new IdentityResult(ShortName(c.Name), true, ptrShort != null ? "AD+DNS-A+PTR" : "AD+DNS-A",
                c.DnsHostName, c.OperatingSystem, c.DistinguishedName);
        }

        // 3. Kilka komputerów AD wskazuje ten sam adres (nieaktualne rekordy A): rozstrzyga potwierdzony PTR.
        if (e.DirectoryMatches.Count > 1)
        {
            var byPtr = ptrShort != null && e.PtrForwardConfirmed ? e.DirectoryMatches.FirstOrDefault(c => Same(c.Name, ptrShort)) : null;
            if (byPtr != null)
                return new IdentityResult(ShortName(byPtr.Name), true, "AD+PTR", byPtr.DnsHostName, byPtr.OperatingSystem, byPtr.DistinguishedName);
            return new IdentityResult(ShortName(e.DirectoryMatches[0].Name), false, "niejednoznaczne: wiele rekordów A");
        }

        // 4. Urządzenie spoza AD: PTR zgodny z rekordem A (FCrDNS).
        if (ptrShort != null)
        {
            if (e.PtrForwardConfirmed)
                return new IdentityResult(ptrShort, true, e.DirectoryByName != null ? "AD+PTR+A" : "PTR+A",
                    e.DirectoryByName?.DnsHostName ?? e.PtrName, e.DirectoryByName?.OperatingSystem, e.DirectoryByName?.DistinguishedName);
            return new IdentityResult(ptrShort, false, "tylko PTR");
        }
        return null;
    }

    private static bool Same(string a, string b) =>
        string.Equals(ShortName(a), ShortName(b), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Rozwiązywanie nazw przez systemowy resolver (czyli firmowy serwer DNS).</summary>
public sealed class SystemNameResolver : INameResolver
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public async Task<string?> ReverseAsync(string ip, CancellationToken ct)
    {
        if (!IPAddress.TryParse(ip, out var addr)) return null;
        try
        {
            var entry = await Dns.GetHostEntryAsync(addr).WaitAsync(Timeout, ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(entry.HostName) || IPAddress.TryParse(entry.HostName, out _) ? null : entry.HostName;
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or ArgumentException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<string>> ForwardAsync(string hostName, CancellationToken ct)
    {
        try
        {
            var addrs = await Dns.GetHostAddressesAsync(hostName, ct).WaitAsync(Timeout, ct).ConfigureAwait(false);
            return addrs.Select(a => a.ToString()).ToList();
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or ArgumentException)
        {
            return Array.Empty<string>();
        }
    }
}

/// <summary>
/// Lista komputerów z Active Directory przez LDAP (uwierzytelnianie Negotiate kontem usługi, czyli kontem
/// komputera w domenie). Wyłącznie odczyt atrybutów dostępnych dla każdego uwierzytelnionego użytkownika.
/// </summary>
public sealed class LdapComputerDirectory(string? server) : IComputerDirectory
{
    public Task<IReadOnlyList<DirectoryComputer>> GetComputersAsync(CancellationToken ct) => Task.Run(() => Query(ct), ct);

    private IReadOnlyList<DirectoryComputer> Query(CancellationToken ct)
    {
        string target = !string.IsNullOrWhiteSpace(server) ? server! : IPGlobalProperties.GetIPGlobalProperties().DomainName;
        if (string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException("Komputer nie należy do domeny i nie podano serwera LDAP.");

        using var conn = new LdapConnection(new LdapDirectoryIdentifier(target, 389)) { AuthType = AuthType.Negotiate, Timeout = TimeSpan.FromSeconds(20) };
        conn.SessionOptions.ProtocolVersion = 3;
        conn.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
        if (OperatingSystem.IsWindows())
        {
            conn.SessionOptions.Signing = true;
            conn.SessionOptions.Sealing = true;
        }
        conn.Bind();

        var rootDse = (SearchResponse)conn.SendRequest(new SearchRequest("", "(objectClass=*)", SearchScope.Base, "defaultNamingContext"));
        string baseDn = rootDse.Entries.Count > 0 && rootDse.Entries[0].Attributes["defaultNamingContext"] is { Count: > 0 } attr
            ? (string)attr[0]
            : throw new InvalidOperationException("Nie udało się odczytać defaultNamingContext z RootDSE.");

        var result = new List<DirectoryComputer>();
        var page = new PageResultRequestControl(500);
        var request = new SearchRequest(baseDn, "(&(objectCategory=computer)(objectClass=computer))", SearchScope.Subtree,
            "name", "dNSHostName", "operatingSystem", "distinguishedName");
        request.Controls.Add(page);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var response = (SearchResponse)conn.SendRequest(request);
            foreach (SearchResultEntry entry in response.Entries)
            {
                string? name = Attr(entry, "name");
                if (string.IsNullOrEmpty(name)) continue;
                result.Add(new DirectoryComputer(name, Attr(entry, "dNSHostName"), Attr(entry, "operatingSystem"), entry.DistinguishedName));
            }
            var cookie = response.Controls.OfType<PageResultResponseControl>().FirstOrDefault()?.Cookie;
            if (cookie == null || cookie.Length == 0) break;
            page.Cookie = cookie;
        }
        return result;
    }

    private static string? Attr(SearchResultEntry entry, string name) =>
        entry.Attributes[name] is { Count: > 0 } a ? a[0] as string : null;
}

/// <summary>
/// Opcjonalny plik CSV z dzierżawami DHCP: nagłówek „ip,hostname,mac,lease_start,lease_end” (separator , lub ;),
/// daty w ISO 8601. Plik jest wczytywany ponownie po każdej zmianie.
/// </summary>
public sealed class CsvLeaseSource(string path) : ILeaseSource
{
    private readonly object _lock = new();
    private Dictionary<string, DhcpLease> _leases = new();
    private DateTime _loadedStamp;

    public DhcpLease? Find(string ip, long nowMs)
    {
        Reload();
        lock (_lock)
        {
            if (!_leases.TryGetValue(ip, out var l)) return null;
            if (l.EndMs is { } end && end < nowMs) return null;
            if (l.StartMs is { } start && start > nowMs) return null;
            return l;
        }
    }

    private void Reload()
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) { lock (_lock) _leases = new(); return; }
            if (fi.LastWriteTimeUtc == _loadedStamp) return;
            var map = Parse(File.ReadAllLines(path));
            lock (_lock)
            {
                _leases = map;
                _loadedStamp = fi.LastWriteTimeUtc;
            }
        }
        catch (IOException)
        {
            // Plik właśnie zapisywany — użyjemy poprzedniej wersji.
        }
    }

    public static Dictionary<string, DhcpLease> Parse(IEnumerable<string> lines)
    {
        var map = new Dictionary<string, DhcpLease>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var parts = line.Split(line.Contains(';') ? ';' : ',').Select(p => p.Trim().Trim('"')).ToArray();
            if (parts.Length < 2 || !IPAddress.TryParse(parts[0], out var ip)) continue;
            if (parts[1].Length == 0) continue;
            map[ip.ToString()] = new DhcpLease(ip.ToString(), parts[1],
                parts.Length > 2 && parts[2].Length > 0 ? parts[2] : null,
                parts.Length > 3 ? ParseTime(parts[3]) : null,
                parts.Length > 4 ? ParseTime(parts[4]) : null);
        }
        return map;
    }

    private static long? ParseTime(string s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t) ? t.ToUnixTimeMilliseconds() : null;
}

/// <summary>Logika identyfikacji niezależna od hostingu (testowalna).</summary>
public sealed class Identifier(INameResolver resolver, IComputerDirectory? directory, ILeaseSource? leases, IdentificationSettings settings, ILogger log)
{
    private Dictionary<string, List<DirectoryComputer>> _byIp = new(StringComparer.Ordinal);
    private Dictionary<string, DirectoryComputer> _byName = new(StringComparer.OrdinalIgnoreCase);
    public DateTime DirectoryLoadedUtc { get; private set; }
    public string? DirectoryError { get; private set; }

    /// <summary>Pobiera komputery z AD i rozwiązuje ich nazwy na adresy (mapa adres → komputery).</summary>
    public async Task RefreshDirectoryAsync(CancellationToken ct)
    {
        if (directory == null || !settings.UseActiveDirectory) return;
        try
        {
            var computers = await directory.GetComputersAsync(ct).ConfigureAwait(false);
            var byIp = new Dictionary<string, List<DirectoryComputer>>(StringComparer.Ordinal);
            var byName = new Dictionary<string, DirectoryComputer>(StringComparer.OrdinalIgnoreCase);
            using var gate = new SemaphoreSlim(8);
            var tasks = computers.Select(async c =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var host = string.IsNullOrWhiteSpace(c.DnsHostName) ? c.Name : c.DnsHostName!;
                    return (c, Ips: await resolver.ForwardAsync(host, ct).ConfigureAwait(false));
                }
                finally { gate.Release(); }
            }).ToList();
            foreach (var (c, ips) in await Task.WhenAll(tasks).ConfigureAwait(false))
            {
                byName[IdentityDecider.ShortName(c.Name)] = c;
                foreach (var ip in ips)
                {
                    if (!byIp.TryGetValue(ip, out var list)) byIp[ip] = list = new List<DirectoryComputer>();
                    list.Add(c);
                }
            }
            _byIp = byIp;
            _byName = byName;
            DirectoryLoadedUtc = DateTime.UtcNow;
            if (DirectoryError != null) log.LogInformation("Odczyt Active Directory przywrócony ({Count} komputerów).", computers.Count);
            DirectoryError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (DirectoryError == null) log.LogWarning("Nie udało się odczytać komputerów z Active Directory: {Error}", ex.Message);
            DirectoryError = ex.Message;
        }
    }

    public async Task<IdentityResult?> IdentifyAsync(string ip, long nowMs, CancellationToken ct)
    {
        var evidence = new IdentityEvidence();
        if (_byIp.TryGetValue(ip, out var matches)) evidence.DirectoryMatches = matches.ToList();
        evidence.Lease = leases?.Find(ip, nowMs);
        if (settings.UseReverseDns)
        {
            evidence.PtrName = await resolver.ReverseAsync(ip, ct).ConfigureAwait(false);
            if (evidence.PtrName != null)
            {
                var forward = await resolver.ForwardAsync(evidence.PtrName, ct).ConfigureAwait(false);
                evidence.PtrForwardConfirmed = forward.Contains(ip);
            }
        }
        string? nameForLookup = evidence.Lease?.HostName ?? evidence.PtrName;
        if (nameForLookup != null && _byName.TryGetValue(IdentityDecider.ShortName(nameForLookup), out var byName))
            evidence.DirectoryByName = byName;
        return IdentityDecider.Decide(evidence);
    }
}

/// <summary>Usługa tła: okresowo weryfikuje tożsamość aktywnych adresów IP i prowadzi historię przypisań.</summary>
public sealed class IdentificationService(ReceiverState state, ILogger<IdentificationService> log) : BackgroundService
{
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _attempts = new();

    public void Wake()
    {
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (SemaphoreFullException) { /* już obudzona */ }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        state.NewClientSeen = Wake;
        Identifier? identifier = null;
        IdentificationSettings? builtFor = null;
        DateTime lastDirectory = DateTime.MinValue;
        await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var s = state.Settings.Identification;
                if (s.Enabled)
                {
                    if (identifier == null || !ReferenceEquals(builtFor, s))
                    {
                        identifier = new Identifier(new SystemNameResolver(),
                            s.UseActiveDirectory ? new LdapComputerDirectory(s.LdapServer) : null,
                            string.IsNullOrWhiteSpace(s.DhcpLeaseFile) ? null : new CsvLeaseSource(s.DhcpLeaseFile), s, log);
                        builtFor = s;
                        lastDirectory = DateTime.MinValue;
                    }
                    if ((DateTime.UtcNow - lastDirectory).TotalMinutes >= Math.Max(1, s.DirectoryRefreshMinutes))
                    {
                        await identifier.RefreshDirectoryAsync(ct).ConfigureAwait(false);
                        lastDirectory = DateTime.UtcNow;
                        state.SetWarning("ad", identifier.DirectoryError == null ? null
                            : "Identyfikacja komputerów: brak dostępu do Active Directory (" + identifier.DirectoryError + ").");
                    }
                    await VerifyAsync(identifier, s, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogError(ex, "Błąd usługi identyfikacji komputerów.");
            }
            try { await _wake.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task VerifyAsync(Identifier identifier, IdentificationSettings s, CancellationToken ct)
    {
        var db = state.Db;
        if (db == null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long interval = Math.Max(1, s.VerifyIntervalMinutes) * 60_000L;
        var due = db.Assignments.ActiveClientIps(now - 3_600_000L)
            .Where(x => x.LastVerified == null || now - x.LastVerified >= interval)
            .Where(x => !_attempts.TryGetValue(x.Ip, out long last) || now - last >= interval)
            .Select(x => x.Ip).ToList();
        if (due.Count == 0) return;
        foreach (var ip in due) _attempts[ip] = now;
        if (_attempts.Count > 50_000) _attempts.Clear();

        using var gate = new SemaphoreSlim(8);
        var tasks = due.Select(async ip =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var result = await identifier.IdentifyAsync(ip, now, ct).ConfigureAwait(false);
                db.Assignments.Apply(ip, result, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), interval * 3);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug("Identyfikacja {Ip} nie powiodła się: {Error}", ip, ex.Message);
            }
            finally { gate.Release(); }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }
}
