using DnsMonitor.Data;
using DnsMonitor.Receiver;
using DnsMonitor.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DnsMonitor.Tests;

public class IdentityDeciderTests
{
    private static readonly DirectoryComputer Pc1 = new("PC-01", "pc-01.firma.local", "Windows 11 Pro", "CN=PC-01,OU=Komputery,DC=firma,DC=local");
    private static readonly DirectoryComputer Pc2 = new("PC-02", "pc-02.firma.local", "Windows 10 Pro", "CN=PC-02,OU=Komputery,DC=firma,DC=local");

    [Fact]
    public void Single_ad_computer_with_matching_a_record_is_confirmed()
    {
        var r = IdentityDecider.Decide(new IdentityEvidence { DirectoryMatches = { Pc1 } })!;
        Assert.Equal(("PC-01", true, "AD+DNS-A"), (r.Name, r.Confirmed, r.Source));
    }

    [Fact]
    public void Conflicting_ptr_makes_identity_unconfirmed()
    {
        var r = IdentityDecider.Decide(new IdentityEvidence { DirectoryMatches = { Pc1 }, PtrName = "pc-02.firma.local", PtrForwardConfirmed = true })!;
        Assert.False(r.Confirmed);
    }

    [Fact]
    public void Stale_duplicate_a_records_are_ambiguous_unless_ptr_decides()
    {
        Assert.False(IdentityDecider.Decide(new IdentityEvidence { DirectoryMatches = { Pc1, Pc2 } })!.Confirmed);
        var r = IdentityDecider.Decide(new IdentityEvidence { DirectoryMatches = { Pc1, Pc2 }, PtrName = "PC-02.firma.local.", PtrForwardConfirmed = true })!;
        Assert.Equal(("PC-02", true), (r.Name, r.Confirmed));
    }

    [Fact]
    public void Ptr_alone_is_not_enough()
    {
        var r = IdentityDecider.Decide(new IdentityEvidence { PtrName = "drukarka.firma.local", PtrForwardConfirmed = false })!;
        Assert.Equal(("DRUKARKA", false), (r.Name, r.Confirmed));
        Assert.True(IdentityDecider.Decide(new IdentityEvidence { PtrName = "drukarka.firma.local", PtrForwardConfirmed = true })!.Confirmed);
    }

    [Fact]
    public void Dhcp_lease_confirms_and_provides_lease_start()
    {
        var lease = new DhcpLease("192.168.10.50", "pc-01", "AA-BB-CC-DD-EE-FF", 1000, null);
        var r = IdentityDecider.Decide(new IdentityEvidence { Lease = lease, DirectoryMatches = { Pc1 } })!;
        Assert.Equal(("PC-01", true, "DHCP+AD", 1000L, "AA-BB-CC-DD-EE-FF"), (r.Name, r.Confirmed, r.Source, r.LeaseStartMs, r.Mac));
        Assert.False(IdentityDecider.Decide(new IdentityEvidence { Lease = lease, DirectoryMatches = { Pc2 } })!.Confirmed);
    }

    [Fact]
    public void No_evidence_means_no_identity() => Assert.Null(IdentityDecider.Decide(new IdentityEvidence()));

    [Fact]
    public void Lease_csv_is_parsed()
    {
        var map = CsvLeaseSource.Parse(new[]
        {
            "ip,hostname,mac,lease_start,lease_end", "192.168.10.50,PC-01,AA:BB,2026-01-01T08:00:00Z,2026-01-02T08:00:00Z", "192.168.10.51;PC-02;;;", "śmieci",
        });
        Assert.Equal(2, map.Count);
        Assert.Equal(DateTimeOffset.Parse("2026-01-01T08:00:00Z").ToUnixTimeMilliseconds(), map["192.168.10.50"].StartMs);
        Assert.Null(map["192.168.10.51"].Mac);
    }

    private sealed class FakeResolver : INameResolver
    {
        public Dictionary<string, string> Ptr = new();
        public Dictionary<string, string[]> A = new(StringComparer.OrdinalIgnoreCase);
        public Task<string?> ReverseAsync(string ip, CancellationToken ct) => Task.FromResult(Ptr.TryGetValue(ip, out var n) ? n : null);
        public Task<IReadOnlyList<string>> ForwardAsync(string hostName, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(A.TryGetValue(hostName, out var ips) ? ips : Array.Empty<string>());
    }

    private sealed class FakeDirectory(params DirectoryComputer[] computers) : IComputerDirectory
    {
        public Task<IReadOnlyList<DirectoryComputer>> GetComputersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DirectoryComputer>>(computers);
    }

    [Fact]
    public async Task Identifier_combines_directory_and_dns()
    {
        var resolver = new FakeResolver
        {
            A = { ["pc-01.firma.local"] = new[] { "192.168.10.50" }, ["pc-02.firma.local"] = new[] { "192.168.10.51" } },
            Ptr = { ["192.168.10.51"] = "pc-02.firma.local", ["192.168.10.99"] = "nieznany.firma.local" },
        };
        var id = new Identifier(resolver, new FakeDirectory(Pc1, Pc2), null, new IdentificationSettings(), NullLogger.Instance);
        await id.RefreshDirectoryAsync(default);

        Assert.Equal(("PC-01", true), Pick(await id.IdentifyAsync("192.168.10.50", 0, default)));
        var pc2 = await id.IdentifyAsync("192.168.10.51", 0, default);
        Assert.Equal(("PC-02", true, "AD+DNS-A+PTR"), (pc2!.Name, pc2.Confirmed, pc2.Source));
        Assert.Equal(("NIEZNANY", false), Pick(await id.IdentifyAsync("192.168.10.99", 0, default)));
        Assert.Null(await id.IdentifyAsync("192.168.10.200", 0, default));

        static (string?, bool) Pick(IdentityResult? r) => (r?.Name, r?.Confirmed ?? false);
    }
}

/// <summary>Historia przypisań adresów IP: zapytania nie mogą trafić do niewłaściwego komputera.</summary>
public class AssignmentHistoryTests
{
    private const string Ip = "192.168.10.50";
    private const long Stale = 30 * 60_000;

    private static string? ComputerOf(EventQuery q, string domain) => q.Search(new EventFilter { Domain = domain }, 1).Rows.Single().Computer;

    [Fact]
    public void Ip_reassignment_keeps_history_and_never_attributes_old_queries_to_new_owner()
    {
        using var dir = new TempDir();
        var (store, col) = T.NewStore(dir.Path);
        using var _ = store;
        var assignments = new AssignmentStore(store, backfillSeconds: 120);
        var q = new EventQuery(store.DatabasePath);
        var stream = Guid.NewGuid();
        long t0 = T.Now - 10 * 3_600_000, min = 60_000;

        // 1. Zapytanie sprzed jakiejkolwiek identyfikacji (poza oknem przypisania wstecz).
        store.Ingest(col, T.Batch(stream, T.Ev(1, t0 - 30 * min, Ip, "przed-identyfikacja.example.com")), null, t0);
        // 2. Zapytanie tuż przed potwierdzeniem (w oknie 120 s).
        store.Ingest(col, T.Batch(stream, T.Ev(2, t0 - 60_000, Ip, "tuz-przed.example.com")), null, t0);

        assignments.Apply(Ip, new IdentityResult("PC-STARY", true, "AD+DNS-A"), t0, Stale);
        store.Ingest(col, T.Batch(stream, T.Ev(3, t0 + 5 * min, Ip, "stary-wlasciciel.example.com")), null, t0 + 5 * min);
        assignments.Apply(Ip, new IdentityResult("PC-STARY", true, "AD+DNS-A"), t0 + 10 * min, Stale);

        // 3. Po ostatniej weryfikacji adres przejmuje inny komputer; zanim to wykryjemy, przychodzi zapytanie.
        store.Ingest(col, T.Batch(stream, T.Ev(4, t0 + 14 * min, Ip, "niepewna-przerwa.example.com")), null, t0 + 14 * min);
        Assert.Equal("PC-STARY", ComputerOf(q, "niepewna-przerwa")); // optymistycznie, do czasu weryfikacji

        assignments.Apply(Ip, new IdentityResult("PC-NOWY", true, "AD+DNS-A"), t0 + 20 * min, Stale);
        store.Ingest(col, T.Batch(stream, T.Ev(5, t0 + 21 * min, Ip, "nowy-wlasciciel.example.com")), null, t0 + 21 * min);

        Assert.Null(ComputerOf(q, "przed-identyfikacja"));
        Assert.Equal("PC-STARY", ComputerOf(q, "tuz-przed"));
        Assert.Equal("PC-STARY", ComputerOf(q, "stary-wlasciciel"));
        Assert.Null(ComputerOf(q, "niepewna-przerwa")); // po wykryciu zmiany przypisanie zostaje cofnięte
        Assert.Equal("PC-NOWY", ComputerOf(q, "nowy-wlasciciel"));
        Assert.Equal(EventRow.UnknownComputer, q.Search(new EventFilter { Domain = "niepewna-przerwa" }, 1).Rows[0].ComputerText);

        var history = new AdminQuery(store.DatabasePath).Assignments(Ip);
        Assert.Equal(2, history.Count);
        Assert.Equal(("PC-NOWY", (long?)null), (history[0].Computer, history[0].ValidTo));
        Assert.Equal(("PC-STARY", (long?)(t0 + 10 * min)), (history[1].Computer, history[1].ValidTo));

        // Agregaty godzinowe muszą odzwierciedlać te same przypisania.
        var top = new StatsQuery(store.DatabasePath).TopClients(t0 - 3_600_000 * 24, T.Now + min);
        Assert.Equal(2, top.Single(x => x.Name == "PC-STARY").Total);
        Assert.Equal(1, top.Single(x => x.Name == "PC-NOWY").Total);
        Assert.Equal(2, top.Single(x => x.Name == Ip).Total);
    }

    [Fact]
    public void Buffered_old_events_are_not_attributed_to_current_owner()
    {
        using var dir = new TempDir();
        var (store, col) = T.NewStore(dir.Path);
        using var _ = store;
        long now = T.Now;
        new AssignmentStore(store, 120).Apply(Ip, new IdentityResult("PC-01", true, "AD+DNS-A"), now, Stale);
        // Kolektor oddaje zdarzenia z bufora sprzed 3 dni (odbiornik był wyłączony).
        store.Ingest(col, T.Batch(Guid.NewGuid(), T.Ev(1, now - 3 * 86_400_000L, Ip, "z-bufora.example.com"), T.Ev(2, now, Ip, "biezace.example.com")), null, now);
        var q = new EventQuery(store.DatabasePath);
        Assert.Null(ComputerOf(q, "z-bufora"));
        Assert.Equal("PC-01", ComputerOf(q, "biezace"));
    }

    [Fact]
    public void Dhcp_lease_start_allows_safe_backfill()
    {
        using var dir = new TempDir();
        var (store, col) = T.NewStore(dir.Path);
        using var _ = store;
        long now = T.Now;
        store.Ingest(col, T.Batch(Guid.NewGuid(), T.Ev(1, now - 3_600_000, Ip, "w-dzierzawie.example.com"), T.Ev(2, now - 5 * 3_600_000, Ip, "przed-dzierzawa.example.com")), null, now);
        new AssignmentStore(store, 120).Apply(Ip, new IdentityResult("PC-01", true, "DHCP+AD", LeaseStartMs: now - 2 * 3_600_000), now, Stale);
        var q = new EventQuery(store.DatabasePath);
        Assert.Equal("PC-01", ComputerOf(q, "w-dzierzawie"));
        Assert.Null(ComputerOf(q, "przed-dzierzawa"));
    }

    [Fact]
    public void Unconfirmed_identity_is_shown_as_unknown_and_stale_assignment_expires()
    {
        using var dir = new TempDir();
        var (store, col) = T.NewStore(dir.Path);
        using var _ = store;
        var a = new AssignmentStore(store, 120);
        long now = T.Now;
        a.Apply(Ip, new IdentityResult("MOZE-PC", false, "tylko PTR"), now, Stale);
        store.Ingest(col, T.Batch(Guid.NewGuid(), T.Ev(1, now, Ip, "a.example.com")), null, now);
        var q = new EventQuery(store.DatabasePath);
        Assert.Equal(EventRow.UnknownComputer, q.Search(new EventFilter(), 1).Rows[0].ComputerText);
        var row = Assert.Single(new AdminQuery(store.DatabasePath).Assignments(null));
        Assert.Equal(("MOZE-PC", false, (string?)null), (row.CandidateName, row.Confirmed, row.Computer));

        a.Apply(Ip, new IdentityResult("PC-01", true, "AD+DNS-A"), now + 1000, Stale);
        a.Apply(Ip, null, now + 2000, Stale);              // chwilowy brak danych: przypisanie zostaje
        store.Ingest(col, T.Batch(Guid.NewGuid(), T.Ev(1, now + 3000, Ip, "b.example.com")), null, now + 3000);
        Assert.Equal("PC-01", ComputerOf(q, "b.example.com"));
        a.Apply(Ip, null, now + Stale + 60_000, Stale);    // długi brak potwierdzenia: przypisanie wygasa
        store.Ingest(col, T.Batch(Guid.NewGuid(), T.Ev(1, now + Stale + 61_000, Ip, "c.example.com")), null, now + Stale + 61_000);
        Assert.Null(ComputerOf(q, "c.example.com"));
    }
}

public class AlertEngineTests
{
    private static readonly AlertSettings S = new()
    {
        WindowMinutes = 10, HighVolumeQueries = 1000, LongNameLength = 60, LongNameCount = 20, FailureCount = 100, FailureRatio = 0.4,
        SpikeFactor = 5, SpikeMinQueries = 500, NewDomainCount = 50, TunnelUniqueSubdomains = 100, TunnelAvgLabelLength = 25, TunnelTxtQueries = 80,
    };

    private static IngestedEvent E(long ts, string ip, string domain, ushort qtype = 1, short rcode = 0, bool isNew = false) =>
        new(ts, 1, ip, domain, qtype, rcode, DnsEventFlags.None, isNew);

    [Fact]
    public void Normal_traffic_raises_nothing()
    {
        var engine = new AlertEngine(() => S);
        long now = T.Now;
        engine.Observe(Enumerable.Range(0, 200).Select(i => E(now - i * 100, "10.0.0.1", $"www{i % 10}.example.com")).ToList(), now);
        Assert.Empty(engine.Evaluate(now, _ => 150));
    }

    [Fact]
    public void Single_heuristic_is_only_an_observation_with_justification()
    {
        var engine = new AlertEngine(() => S);
        long now = T.Now;
        engine.Observe(Enumerable.Range(0, 1500).Select(i => E(now - i * 10, "10.0.0.1", "www.example.com")).ToList(), now);
        var alert = Assert.Single(engine.Evaluate(now, _ => null));
        Assert.Equal(AlertSeverity.Observation, alert.Severity);
        var reason = Assert.Single(alert.Indicators);
        Assert.Equal("high-volume", reason.Rule);
        Assert.Equal((1500d, 1000d), (reason.Value, reason.Threshold));
        Assert.Contains("1 500", reason.Description.Replace('\u00A0', ' '));
    }

    [Fact]
    public void Two_independent_heuristics_are_suspicious()
    {
        var engine = new AlertEngine(() => S);
        long now = T.Now;
        // Dużo zapytań + większość nieudana.
        engine.Observe(Enumerable.Range(0, 1200).Select(i => E(now - i * 10, "10.0.0.9", $"x{i % 7}.example.com", rcode: (short)(i % 2 == 0 ? 3 : 0))).ToList(), now);
        var alert = Assert.Single(engine.Evaluate(now, _ => null));
        Assert.Equal(AlertSeverity.Suspicious, alert.Severity);
        Assert.Equal(new[] { "failures", "high-volume" }, alert.Indicators.Select(i => i.Rule).OrderBy(x => x));
        Assert.NotEmpty(alert.Indicators.Single(i => i.Rule == "failures").Examples);
    }

    [Fact]
    public void Spike_uses_baseline_and_is_ignored_without_history()
    {
        var engine = new AlertEngine(() => S);
        long now = T.Now;
        engine.Observe(Enumerable.Range(0, 600).Select(i => E(now - i * 10, "10.0.0.2", "a.example.com")).ToList(), now);
        Assert.Empty(engine.Evaluate(now, _ => null));
        Assert.Empty(engine.Evaluate(now, _ => 400));
        Assert.Equal("spike", Assert.Single(Assert.Single(engine.Evaluate(now, _ => 50)).Indicators).Rule);
    }

    [Fact]
    public void Dns_tunneling_pattern_is_flagged_with_both_reasons()
    {
        var engine = new AlertEngine(() => S);
        long now = T.Now;
        var rnd = new Random(1);
        string Label() => string.Concat(Enumerable.Range(0, 40).Select(_ => "abcdefghijklmnopqrstuvwxyz234567"[rnd.Next(32)]));
        engine.Observe(Enumerable.Range(0, 300).Select(i => E(now - i * 100, "10.0.0.66", $"{Label()}.t.evil-tunnel.net", qtype: 16)).ToList(), now);

        var alert = Assert.Single(engine.Evaluate(now, _ => null));
        Assert.Equal("Podejrzenie tunelowania DNS", alert.Title);
        Assert.True(alert.Severity >= AlertSeverity.Suspicious);
        var rules = alert.Indicators.Select(i => i.Rule).ToList();
        Assert.Contains("tunnel-unique-subdomains", rules);
        Assert.Contains("tunnel-encoded-labels", rules);
        Assert.Contains("tunnel-txt-volume", rules);
        Assert.Contains("evil-tunnel.net", alert.Indicators.First(i => i.Rule == "tunnel-unique-subdomains").Description);
    }

    [Fact]
    public void Many_subdomains_with_short_labels_alone_is_not_tunneling()
    {
        var engine = new AlertEngine(() => S);
        long now = T.Now;
        engine.Observe(Enumerable.Range(0, 300).Select(i => E(now - i * 100, "10.0.0.5", $"cdn{i}.akamai-like.net")).ToList(), now);
        var alert = Assert.Single(engine.Evaluate(now, _ => null));
        Assert.Equal(AlertSeverity.Observation, alert.Severity);
        Assert.NotEqual("Podejrzenie tunelowania DNS", alert.Title);
    }

    [Fact]
    public void Trusted_suffixes_excluded_clients_and_old_replayed_events_are_ignored()
    {
        var s = new AlertSettings { TunnelUniqueSubdomains = 100, HighVolumeQueries = 100, TrustedDomainSuffixes = { "sophosxl.net" }, ExcludedClients = { "10.0.0.250" } };
        var engine = new AlertEngine(() => s);
        long now = T.Now;
        engine.Observe(Enumerable.Range(0, 90).Select(i => E(now - i, "10.0.0.5", $"{Guid.NewGuid():N}{Guid.NewGuid():N}.sophosxl.net")).ToList(), now);
        engine.Observe(Enumerable.Range(0, 500).Select(i => E(now - i, "10.0.0.250", "a.pl")).ToList(), now);
        engine.Observe(Enumerable.Range(0, 500).Select(i => E(now - 3 * 3_600_000, "10.0.0.7", "a.pl")).ToList(), now);
        Assert.Empty(engine.Evaluate(now, _ => null));
    }

    [Fact]
    public void Thresholds_are_configurable_and_validated()
    {
        Assert.NotEmpty(new AlertSettings { IndicatorsForSuspicious = 1 }.Validate());
        Assert.NotEmpty(new AlertSettings { FailureRatio = 1.5 }.Validate());
        Assert.Empty(new AlertSettings().Validate());
    }

    [Fact]
    public void Alert_is_stored_with_reasons_and_merged_during_cooldown()
    {
        using var dir = new TempDir();
        var (store, _) = T.NewStore(dir.Path);
        using var __ = store;
        var admin = new AdminStore(store);
        var engine = new AlertEngine(() => S);
        long now = T.Now;
        engine.Observe(Enumerable.Range(0, 1500).Select(i => E(now - i * 10, "10.0.0.1", "www.example.com")).ToList(), now);
        var c = engine.Evaluate(now, _ => null).Single();
        long id1 = admin.UpsertAlert(AlertEngine.ToRow(c, "PC-01", now), 30 * 60_000);
        long id2 = admin.UpsertAlert(AlertEngine.ToRow(c, "PC-01", now + 60_000), 30 * 60_000);
        Assert.Equal(id1, id2);
        var row = Assert.Single(new AdminQuery(store.DatabasePath).Alerts(0, false));
        Assert.Contains("high-volume", row.Reasons);
        Assert.Equal("PC-01", row.Computer);

        Assert.True(admin.AcknowledgeAlert(id1, "FIRMA\\admin", now));
        Assert.Empty(new AdminQuery(store.DatabasePath).Alerts(0, false));
        Assert.NotEqual(id1, admin.UpsertAlert(AlertEngine.ToRow(c, "PC-01", now + 120_000), 30 * 60_000));
    }
}
