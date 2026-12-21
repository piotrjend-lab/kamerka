using Dapper;
using DnsMonitor.Data;
using DnsMonitor.Shared;
using Xunit;

namespace DnsMonitor.Tests;

public class IngestTests
{
    [Fact]
    public void Stores_events_and_reads_them_back()
    {
        using var dir = new TempDir();
        var (store, col) = T.NewStore(dir.Path);
        using var _ = store;
        long now = T.Now;
        var r = store.Ingest(col, T.Batch(Guid.NewGuid(),
            T.Ev(1, now - 2000, "192.168.10.50", "WWW.Example.com.", 1, 0),
            T.Ev(2, now - 1000, "192.168.10.51", "brak.example.com", 28, 3)), "192.168.10.2", now);

        Assert.Equal((2, 0, 2L), (r.Stored, r.Duplicates, r.AckSeq));
        var page = new EventQuery(store.DatabasePath).Search(new EventFilter(), 100);
        Assert.Equal(2, page.Rows.Count);
        var newest = page.Rows[0];
        Assert.Equal(("192.168.10.51", "brak.example.com", "AAAA", "NXDOMAIN", "192.168.10.2"),
            (newest.ClientIp, newest.Domain, newest.TypeText, newest.StatusText, newest.ServerIp));
        Assert.Equal("www.example.com", page.Rows[1].Domain);
        Assert.Equal(EventRow.UnknownComputer, newest.ComputerText);
    }

    [Fact]
    public void Retransmitted_batch_is_not_duplicated()
    {
        using var dir = new TempDir();
        var (store, col) = T.NewStore(dir.Path);
        using var _ = store;
        var stream = Guid.NewGuid();
        long now = T.Now;
        var events = Enumerable.Range(1, 100).Select(i => T.Ev(i, now, "10.0.0.1", $"h{i}.example.com")).ToArray();

        store.Ingest(col, T.Batch(stream, events), null, now);
        var again = store.Ingest(col, T.Batch(stream, events), null, now);
        Assert.Equal((0, 100, 100L), (again.Stored, again.Duplicates, again.AckSeq));

        // Częściowo pokrywająca się paczka: zapisane zostają tylko nowe zdarzenia.
        var overlap = Enumerable.Range(51, 100).Select(i => T.Ev(i, now, "10.0.0.1", $"h{i}.example.com")).ToArray();
        var third = store.Ingest(col, T.Batch(stream, overlap), null, now);
        Assert.Equal((50, 50, 150L), (third.Stored, third.Duplicates, third.AckSeq));

        Assert.Equal(150, new EventQuery(store.DatabasePath).Count(new EventFilter()));
        Assert.Equal(150, new AdminQuery(store.DatabasePath).EventCount());
    }

    [Fact]
    public void Dedup_watermark_survives_service_restart()
    {
        using var dir = new TempDir();
        var stream = Guid.NewGuid();
        long now = T.Now, col;
        var events = Enumerable.Range(1, 10).Select(i => T.Ev(i, now, "10.0.0.1", "a.example.com")).ToArray();
        {
            var (store, c) = T.NewStore(dir.Path);
            col = c;
            store.Ingest(col, T.Batch(stream, events), null, now);
            store.Dispose();
        }
        using var reopened = new EventStore(Path.Combine(dir.Path, "test.db"));
        var r = reopened.Ingest(col, T.Batch(stream, events), null, now);
        Assert.Equal((0, 10), (r.Stored, r.Duplicates));
    }

    [Fact]
    public void New_stream_after_collector_reinstall_is_accepted()
    {
        using var dir = new TempDir();
        var (store, col) = T.NewStore(dir.Path);
        using var _ = store;
        long now = T.Now;
        store.Ingest(col, T.Batch(Guid.NewGuid(), T.Ev(1, now, "10.0.0.1", "a.pl")), null, now);
        var r = store.Ingest(col, T.Batch(Guid.NewGuid(), T.Ev(1, now, "10.0.0.1", "a.pl")), null, now);
        Assert.Equal(1, r.Stored);
    }

    [Fact]
    public void Loss_notices_are_stored_once()
    {
        using var dir = new TempDir();
        var (store, col) = T.NewStore(dir.Path);
        using var _ = store;
        var batch = T.Batch(Guid.NewGuid());
        batch.Losses.Add(new LossNotice { FromSeq = 1, ToSeq = 500, Count = 500, FromTimestampMs = 1, ToTimestampMs = 2, Reason = "spool-overflow" });
        store.Ingest(col, batch, null, T.Now);
        store.Ingest(col, batch, null, T.Now);
        var loss = Assert.Single(new AdminQuery(store.DatabasePath).DataLoss());
        Assert.Equal((500L, "DC01", "spool-overflow"), (loss.Count, loss.Collector, loss.Reason));
    }
}

public class RetentionTests
{
    [Fact]
    public void Retention_uses_event_time_not_receive_time()
    {
        using var dir = new TempDir();
        var (store, col) = T.NewStore(dir.Path);
        using var _ = store;
        long now = T.Now, day = 86_400_000L;
        // Wszystkie zdarzenia odebrane TERAZ (np. z bufora kolektora), ale wystąpiły w różnym czasie.
        store.Ingest(col, T.Batch(Guid.NewGuid(),
            T.Ev(1, now - 200 * day, "10.0.0.1", "bardzo-stare.example.com"),
            T.Ev(2, now - 181 * day, "10.0.0.1", "stare.example.com"),
            T.Ev(3, now - 179 * day, "10.0.0.1", "w-retencji.example.com"),
            T.Ev(4, now - 1000, "10.0.0.1", "nowe.example.com")), null, now);

        var result = new Maintenance(store).ApplyRetention(now - 180 * day);

        Assert.Equal(2, result.EventsDeleted);
        var left = new EventQuery(store.DatabasePath).Search(new EventFilter(), 10).Rows.Select(r => r.Domain).ToList();
        Assert.Equal(new[] { "nowe.example.com", "w-retencji.example.com" }, left);
        Assert.Equal(2, result.DomainsDeleted);
        Assert.Equal(2, new AdminQuery(store.DatabasePath).EventCount());
    }

    [Fact]
    public void Retention_deletes_in_chunks()
    {
        using var dir = new TempDir();
        var (store, col) = T.NewStore(dir.Path);
        using var _ = store;
        long now = T.Now, old = now - 200L * 86_400_000;
        store.Ingest(col, T.Batch(Guid.NewGuid(), Enumerable.Range(1, 5000).Select(i => T.Ev(i, old + i, "10.0.0.1", "x.example.com")).ToArray()), null, now);
        var r = new Maintenance(store).ApplyRetention(now - 180L * 86_400_000, chunk: 700);
        Assert.Equal(5000, r.EventsDeleted);
        Assert.Equal(0, new EventQuery(store.DatabasePath).Count(new EventFilter()));
    }

    [Fact]
    public void Backup_is_a_consistent_readable_copy_and_old_copies_are_pruned()
    {
        using var dir = new TempDir();
        var (store, col) = T.NewStore(dir.Path);
        using var _ = store;
        store.Ingest(col, T.Batch(Guid.NewGuid(), Enumerable.Range(1, 1000).Select(i => T.Ev(i, T.Now, "10.0.0.1", $"h{i}.pl")).ToArray()), null, T.Now);
        var m = new Maintenance(store);
        var backupDir = dir.Sub("backup");
        string last = "";
        for (int i = 0; i < 4; i++)
        {
            last = m.Backup(backupDir, keepCount: 2);
            Thread.Sleep(1100); // nazwy kopii mają rozdzielczość sekundową
        }
        Assert.Equal(2, Directory.GetFiles(backupDir, "dnsmonitor-*.db").Length);
        Assert.Equal(1000, new EventQuery(last).Count(new EventFilter()));
        using var conn = Database.OpenRead(last);
        Assert.Empty(Database.QuickCheck(conn));
    }

    [Fact]
    public void Corrupted_database_is_detected_and_quarantined()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "test.db");
        File.WriteAllBytes(path, Enumerable.Repeat((byte)0x5A, 8192).ToArray());
        var ex = Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => new EventStore(path));
        Assert.True(Database.IsCorruption(ex));
        var moved = Database.Quarantine(path);
        Assert.True(File.Exists(moved));
        using var fresh = new EventStore(path);
        Assert.Equal(0, new EventQuery(path).Count(new EventFilter()));
    }
}

public class QueryTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly EventStore _store;
    private readonly EventQuery _q;
    private readonly long _now = T.Now;

    public QueryTests()
    {
        var (store, col) = T.NewStore(_dir.Path);
        _store = store;
        var events = new List<DnsEvent>();
        long seq = 0;
        for (int i = 0; i < 300; i++)
        {
            events.Add(T.Ev(++seq, _now - 3_600_000 + i * 1000, $"192.168.10.{10 + i % 5}", $"site{i % 20}.example.com", (ushort)(i % 3 == 0 ? 28 : 1), (short)(i % 10 == 0 ? 3 : 0)));
        }
        events.Add(T.Ev(++seq, _now - 500, "192.168.20.7", "poczta.firma.local", 15, 0));
        events.Add(T.Ev(++seq, _now - 400, "192.168.20.7", "=cmd.evil.example.org", 16, -1));
        _store.Ingest(col, T.Batch(Guid.NewGuid(), events.ToArray()), null, _now);
        new AssignmentStore(_store, 7200).Apply("192.168.20.7", new IdentityResult("KSIEGOWOSC-01", true, "AD+DNS-A"), _now, 600_000);
        _q = new EventQuery(_store.DatabasePath);
    }

    public void Dispose()
    {
        _store.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public void Filter_by_exact_ip() =>
        Assert.All(_q.Search(new EventFilter { ClientIp = "192.168.10.12" }, 1000).Rows, r => Assert.Equal("192.168.10.12", r.ClientIp));

    [Fact]
    public void Filter_by_ip_prefix()
    {
        var rows = _q.Search(new EventFilter { ClientIp = "192.168.20." }, 1000).Rows;
        Assert.Equal(2, rows.Count);
        Assert.Equal(60, _q.Count(new EventFilter { ClientIp = "192.168.10.12" }));
    }

    [Fact]
    public void Filter_by_domain_fragment_and_wildcard()
    {
        Assert.Equal(15, _q.Count(new EventFilter { Domain = "site7.example" }));
        Assert.Equal(300, _q.Count(new EventFilter { Domain = "site*.example.com" }));
        Assert.Equal(1, _q.Count(new EventFilter { Domain = "FIRMA.local" }));
        Assert.Equal(0, _q.Count(new EventFilter { Domain = "100%_brak" }));
    }

    [Fact]
    public void Filter_by_computer_type_status_and_time()
    {
        Assert.Equal(2, _q.Count(new EventFilter { Computer = "ksiegowosc" }));
        Assert.Equal(1, _q.Count(new EventFilter { QType = 15 }));
        Assert.Equal(100, _q.Count(new EventFilter { QType = 28 }));
        Assert.Equal(30, _q.Count(new EventFilter { Status = "error" }));
        Assert.Equal(1, _q.Count(new EventFilter { Status = "unknown" }));
        Assert.Equal(300, _q.Count(new EventFilter { OnlyUnidentified = true }));
        Assert.Equal(60, _q.Count(new EventFilter { FromMs = _now - 3_600_000, ToMs = _now - 3_600_000 + 60_000 }));
        Assert.Equal(15, _q.Count(new EventFilter { ClientIp = "192.168.10.10", Domain = "site0.", Status = "error" }));
        Assert.Equal(0, _q.Count(new EventFilter { ClientIp = "192.168.10.10", Domain = "site5.", Status = "error" }));
        Assert.Equal(15, _q.Count(new EventFilter { ClientIp = "192.168.10.10", Domain = "site5.", Status = "ok" }));
    }

    [Fact]
    public void Free_text_search_matches_ip_domain_or_computer()
    {
        Assert.Equal(2, _q.Count(new EventFilter { Search = "KSIEGOWOSC" }));
        Assert.Equal(2, _q.Count(new EventFilter { Search = "192.168.20" }));
        Assert.Equal(1, _q.Count(new EventFilter { Search = "poczta" }));
    }

    [Fact]
    public void Keyset_paging_visits_every_row_exactly_once_in_time_order()
    {
        var seen = new List<long>();
        PageCursor? cursor = null;
        long lastTs = long.MaxValue;
        while (true)
        {
            var page = _q.Search(new EventFilter(), 37, cursor);
            foreach (var r in page.Rows)
            {
                Assert.True(r.TimestampMs <= lastTs);
                lastTs = r.TimestampMs;
                seen.Add(r.Id);
            }
            if (!page.HasMore) break;
            cursor = page.Next;
        }
        Assert.Equal(302, seen.Count);
        Assert.Equal(302, seen.Distinct().Count());
    }

    [Fact]
    public void Live_tail_returns_only_newer_rows()
    {
        long max = _q.MaxEventId();
        Assert.Empty(_q.ReadAfter(max, 100));
        Assert.Equal(2, _q.ReadAfter(max - 2, 100).Count);
    }

    [Fact]
    public void Csv_export_contains_filtered_rows_and_neutralizes_formulas()
    {
        var file = Path.Combine(_dir.Path, "export.csv");
        long n = _q.ExportCsv(new EventFilter { ClientIp = "192.168.20.7" }, file);
        Assert.Equal(2, n);
        var bytes = File.ReadAllBytes(file);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray()); // BOM dla Excela
        var lines = File.ReadAllLines(file);
        Assert.Equal(3, lines.Length);
        Assert.Equal("Data i godzina;Komputer;IP klienta;Domena;Typ;Status;Serwer DNS", lines[0]);
        Assert.Contains(";KSIEGOWOSC-01;192.168.20.7;'=cmd.evil.example.org;TXT;Nieznany;192.168.10.2", lines[1]);
        Assert.Contains(";KSIEGOWOSC-01;192.168.20.7;poczta.firma.local;MX;NOERROR;", lines[2]);
        Assert.False(File.Exists(file + ".part"));
    }

    [Fact]
    public void Csv_quotes_special_characters()
    {
        Assert.Equal("\"a;b\"", EventQuery.Csv("a;b"));
        Assert.Equal("\"a\"\"b\"", EventQuery.Csv("a\"b"));
        Assert.Equal("'+1", EventQuery.Csv("+1"));
        Assert.Equal("zwykły", EventQuery.Csv("zwykły"));
    }

    [Fact]
    public void Statistics_match_raw_data()
    {
        var stats = new StatsQuery(_store.DatabasePath);
        long from = _now - 2 * 3_600_000, to = _now + 60_000;
        var summary = stats.Summary(from, to);
        Assert.Equal((302L, 30L, 22L, 6L), (summary.Total, summary.Errors, summary.UniqueDomains, summary.ActiveClients));

        var perMinute = stats.Timeline(from, to, 60_000);
        Assert.Equal(302, perMinute.Sum(p => p.Total));
        Assert.Equal(30, perMinute.Sum(p => p.Errors));
        Assert.Equal(302, stats.Timeline(from, to, 3_600_000).Sum(p => p.Total));
        Assert.Equal(302, stats.Timeline(from, to, 1000).Sum(p => p.Total));

        var top = stats.TopClients(from, to);
        Assert.Equal(6, top.Count);
        Assert.Equal(302, top.Sum(t => t.Total));
        Assert.Contains(top, t => t.Name == "KSIEGOWOSC-01" && t.Total == 2);
        Assert.Contains(top, t => t.Name == "192.168.10.10" && t.Detail == "niezidentyfikowany" && t.Total == 60);

        var domains = stats.TopDomains(from, to);
        Assert.Equal(20, domains.Count);
        Assert.Equal(15, domains[0].Total);

        // Długi zakres: wynik z agregatów musi zgadzać się z danymi surowymi.
        long week = 7L * 86_400_000;
        var longSummary = stats.Summary(_now - week, to);
        Assert.Equal((302L, 30L, 22L, 6L), (longSummary.Total, longSummary.Errors, longSummary.UniqueDomains, longSummary.ActiveClients));
        Assert.Equal(302, stats.TopClients(_now - week, to).Sum(t => t.Total));
        Assert.Equal(15, stats.TopDomains(_now - week, to)[0].Total);
        Assert.Equal(2, stats.ClientActivity("KSIEGOWOSC-01", _now - week, to, 3_600_000).Sum(p => p.Total));
        Assert.Equal(60, stats.ClientActivity("192.168.10.11", from, to, 60_000).Sum(p => p.Total));
    }
}
