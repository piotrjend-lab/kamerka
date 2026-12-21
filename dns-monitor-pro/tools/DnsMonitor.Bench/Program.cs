// Narzędzie pomiarowe DNS Monitor Pro.
//   pipeline --qps 1000 --seconds 60   pełna ścieżka: źródło -> korelacja -> bufor dyskowy -> HTTPS/mTLS -> odbiornik -> SQLite
//   db --rows 5000000                  zapis dużej bazy (180 dni danych) i pomiar czasów zapytań
// Wyniki są wypisywane w formacie Markdown; narzędzie niczego nie zakłada — raportuje wyłącznie to, co zmierzyło.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using DnsMonitor.Collector;
using DnsMonitor.Data;
using DnsMonitor.Receiver;
using DnsMonitor.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string mode = args.Length > 0 ? args[0] : "";
string Arg(string name, string def)
{
    int i = Array.IndexOf(args, "--" + name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
}

string root = Arg("dir", Path.Combine(Path.GetTempPath(), "dnsmon-bench-" + Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(root);
try
{
    switch (mode)
    {
        case "pipeline":
            await Bench.PipelineAsync(root, int.Parse(Arg("qps", "1000")), int.Parse(Arg("seconds", "60")));
            return 0;
        case "db":
            Bench.Db(root, long.Parse(Arg("rows", "5000000")));
            return 0;
        default:
            Console.Error.WriteLine("Użycie: DnsMonitor.Bench pipeline --qps N --seconds S | db --rows N  [--dir katalog]");
            return 2;
    }
}
finally
{
    if (Arg("keep", "0") != "1")
    {
        try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Źródło symulowane działające przez zadany czas i liczące wyemitowane zapytania.</summary>
sealed class TimedSource(int qps, int seconds) : IDnsEventSource
{
    private readonly SimulatedDnsEventSource _inner = new(qps);
    private long _queries;
    public long Queries => Interlocked.Read(ref _queries);
    public long EventsLost => 0;
    public volatile bool Finished;

    public void Run(Action<RawDnsEvent> sink, CancellationToken ct)
    {
        using var timed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timed.CancelAfter(TimeSpan.FromSeconds(seconds));
        _inner.Run(e =>
        {
            if (e.Kind == RawKind.Query) Interlocked.Increment(ref _queries);
            sink(e);
        }, timed.Token);
        Finished = true;
        ct.WaitHandle.WaitOne(); // potok ma dalej działać i opróżnić bufor
    }
}

static class Bench
{
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    static long Stored(string db)
    {
        using var conn = Database.OpenRead(db);
        return Convert.ToInt64(Database.Scalar(conn, "SELECT COUNT(*) FROM dns_events"));
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public static async Task PipelineAsync(string root, int qps, int seconds)
    {
        int port = FreePort();
        var settings = new ReceiverSettings
        {
            ListenPort = port, DataDirectory = Path.Combine(root, "data"), BackupDirectory = Path.Combine(root, "backup"), MinFreeDiskMb = 100,
            Identification = { Enabled = false },
        };
        var app = ReceiverApp.Build(new ReceiverOptions
        {
            Root = Path.Combine(root, "receiver"), Settings = settings, Port = port, LoopbackOnly = true, BackgroundServices = true, AdminPipe = false,
        });
        await app.StartAsync();
        var state = app.Services.GetRequiredService<ReceiverState>();
        var pairing = state.PairCollector("BENCH", "127.0.0.1", "bench");

        string croot = Path.Combine(root, "collector");
        Directory.CreateDirectory(croot);
        var bundle = CollectorIdentity.Import(croot, pairing.BundleJson, pairing.Passphrase);
        using var identity = CollectorIdentity.Load(croot);
        var cs = new CollectorSettings { ReceiverUrls = bundle.ReceiverUrls, SpoolDirectory = Path.Combine(croot, "spool") }; // ustawienia domyślne produktu
        var source = new TimedSource(qps, seconds);
        using var pipeline = new CollectorPipeline(cs, identity, source, NullLogger.Instance);
        using var cts = new CancellationTokenSource();

        var proc = Process.GetCurrentProcess();
        var cpu0 = proc.TotalProcessorTime;
        var sw = Stopwatch.StartNew();
        var run = Task.Run(() => pipeline.RunAsync(cts.Token));

        long peakBacklog = 0, peakWs = 0;
        var lagSamples = new List<long>();
        while (!source.Finished)
        {
            await Task.Delay(1000);
            long stored = Stored(settings.DatabasePath);
            long backlog = source.Queries - stored;
            peakBacklog = Math.Max(peakBacklog, backlog);
            lagSamples.Add(backlog);
            proc.Refresh();
            peakWs = Math.Max(peakWs, proc.WorkingSet64);
        }
        double genSeconds = sw.Elapsed.TotalSeconds;
        var cpuGen = proc.TotalProcessorTime - cpu0;
        long produced = source.Queries;

        // Opróżnianie: zapytania bez odpowiedzi czekają ResponseWaitMs na korelację.
        var drain = Stopwatch.StartNew();
        long final = 0;
        while (drain.Elapsed < TimeSpan.FromSeconds(60))
        {
            final = Stored(settings.DatabasePath);
            if (final >= produced) break;
            await Task.Delay(100);
        }
        double drainSeconds = drain.Elapsed.TotalSeconds;
        long spoolPending = pipeline.Spool.PendingEvents;
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        long dbBytes = Database.FileSizeBytes(settings.DatabasePath);
        long dup;
        using (var conn = Database.OpenRead(settings.DatabasePath))
            dup = Convert.ToInt64(Database.Scalar(conn, "SELECT COUNT(*) FROM (SELECT 1 FROM dns_events GROUP BY stream_id, seq HAVING COUNT(*) > 1)"));
        await app.StopAsync();
        await app.DisposeAsync();

        lagSamples.Sort();
        long median = lagSamples.Count > 0 ? lagSamples[lagSamples.Count / 2] : 0;
        Console.WriteLine($"| {qps} | {seconds} | {produced} | {final} | {produced - final} | {dup} | {produced / genSeconds:F0} | {median} | {peakBacklog} | {drainSeconds:F1} | " +
                          $"{cpuGen.TotalSeconds / genSeconds * 100:F1}% | {peakWs / 1048576.0:F0} | {dbBytes / 1048576.0:F1} | {(final > 0 ? dbBytes / (double)final : 0):F0} | {spoolPending} |");
    }

    static double Time(Action a)
    {
        var sw = Stopwatch.StartNew();
        a();
        return sw.Elapsed.TotalMilliseconds;
    }

    public static void Db(string root, long rows)
    {
        string db = Path.Combine(root, "dnsmonitor.db");
        long now = Now;
        long span = 180L * 86_400_000;
        long start = now - span;
        var rnd = new Random(42);
        // 60 komputerów w 4 VLAN-ach, 20 000 powtarzalnych domen o rozkładzie skośnym + 3% nazw jednorazowych.
        var clients = Enumerable.Range(0, 60).Select(i => $"192.168.{10 + i % 4}.{20 + i / 4}").ToArray();
        string[] tlds = { "com", "net", "pl", "org", "io" };
        string[] subs = { "www", "api", "cdn", "login", "mail", "static", "img", "app" };
        var domains = Enumerable.Range(0, 20_000).Select(i => $"{subs[i % subs.Length]}.serwis{i / 8}.{tlds[i % tlds.Length]}").ToArray();
        domains[0] = "login.microsoftonline.com";
        domains[1] = "outlook.office365.com";

        Console.WriteLine($"### Baza SQLite — {rows:N0} zdarzeń w oknie 180 dni");
        Console.WriteLine();
        double ingestMs = 0;
        bool reuse = File.Exists(db);
        if (reuse)
        {
            using var conn = Database.OpenRead(db);
            now = Convert.ToInt64(Database.Scalar(conn, "SELECT MAX(ts) FROM dns_events"));
            start = now - span;
            Console.WriteLine("- użyto istniejącej bazy (bez ponownego zapisu)");
        }
        else using (var store = new EventStore(db))
        {
            long col = new AdminStore(store).RegisterCollector(Guid.NewGuid(), "BENCH", "00", now);
            var stream = Guid.NewGuid();
            const int batchSize = 2000;
            var sw = Stopwatch.StartNew();
            long seq = 0;
            var events = new List<DnsEvent>(batchSize);
            while (seq < rows)
            {
                events.Clear();
                for (int i = 0; i < batchSize && seq < rows; i++)
                {
                    seq++;
                    long ts = start + (long)(span * (seq / (double)rows));
                    double u = rnd.NextDouble();
                    string name = rnd.Next(100) < 3 ? $"h{rnd.Next(int.MaxValue):x}.jednorazowa.example.net" : domains[(int)(u * u * u * domains.Length)];
                    events.Add(new DnsEvent
                    {
                        Seq = seq, TimestampMs = ts, ClientIp = clients[rnd.Next(clients.Length)], QName = name,
                        QType = rnd.Next(10) switch { 0 => (ushort)28, 1 => (ushort)12, 2 => (ushort)16, _ => (ushort)1 },
                        RCode = rnd.Next(25) == 0 ? (short)3 : (short)0, ServerIp = "192.168.10.2",
                    });
                }
                store.Ingest(col, new EventBatch { StreamId = stream, HostName = "BENCH", AgentVersion = "bench", Events = events }, null, now);
            }
            ingestMs = sw.Elapsed.TotalMilliseconds;
            new Maintenance(store).Checkpoint();
        }
        long size = Database.FileSizeBytes(db);
        if (!reuse) Console.WriteLine($"- zapis: {rows:N0} zdarzeń w {ingestMs / 1000:F1} s = **{rows / (ingestMs / 1000):F0} zdarzeń/s** (paczki po 2000, jedna transakcja na paczkę, z agregatami)");
        Console.WriteLine($"- rozmiar pliku bazy: **{size / 1073741824.0:F2} GB** ({size / (double)rows:F0} B/zdarzenie łącznie z indeksami i agregatami)");
        Console.WriteLine();

        var q = new EventQuery(db);
        var s = new StatsQuery(db);
        long h = 3_600_000, d = 24 * h;
        Console.WriteLine("| Operacja | Czas [ms] | Wynik |");
        Console.WriteLine("|---|---:|---|");
        void Report(string name, double ms, string info)
        {
            Console.WriteLine($"| {name} | {ms:F1} | {info} |");
            Console.Out.Flush();
        }
        void Measure(string name, Func<string> f)
        {
            string info = "";
            f(); // rozgrzanie pamięci podręcznej stron — drugi przebieg jest raportowany osobno
            double warm = Time(() => info = f());
            Report(name, warm, info);
        }
        void Cold(string name, Func<string> f)
        {
            string info = "";
            double ms = Time(() => info = f());
            Report(name + " (pierwsze wykonanie)", ms, info);
        }

        Cold("Historia: pierwsza strona, 24 h, bez filtrów", () => q.Search(new EventFilter { FromMs = now - d }, 200).Rows.Count + " wierszy");
        Measure("Historia: pierwsza strona, 24 h, bez filtrów", () => q.Search(new EventFilter { FromMs = now - d }, 200).Rows.Count + " wierszy");
        Measure("Historia: pierwsza strona, 180 dni, bez filtrów", () => q.Search(new EventFilter { FromMs = start }, 200).Rows.Count + " wierszy");
        Cold("Historia: jeden adres IP, 180 dni", () => q.Search(new EventFilter { FromMs = start, ClientIp = clients[7] }, 200).Rows.Count + " wierszy");
        Measure("Historia: jeden adres IP, 30 dni", () => q.Search(new EventFilter { FromMs = now - 30 * d, ClientIp = clients[7] }, 200).Rows.Count + " wierszy");
        Measure("Historia: dokładna domena, 180 dni", () => q.Search(new EventFilter { FromMs = start, Domain = "login.microsoftonline.com" }, 200).Rows.Count + " wierszy");
        Measure("Historia: fragment domeny „serwis12”, 180 dni", () => q.Search(new EventFilter { FromMs = start, Domain = "serwis12" }, 200).Rows.Count + " wierszy");
        Measure("Historia: rzadka domena (fragment „serwis2499.”), 180 dni", () => q.Search(new EventFilter { FromMs = start, Domain = "serwis2499." }, 200).Rows.Count + " wierszy");
        Measure("Historia: IP + typ TXT + status NXDOMAIN, 90 dni", () => q.Search(new EventFilter { FromMs = now - 90 * d, ClientIp = clients[3], QType = 16, Status = "nxdomain" }, 200).Rows.Count + " wierszy");
        Measure("Historia: wyszukiwanie tekstowe „office365”, 180 dni", () => q.Search(new EventFilter { FromMs = start, Search = "office365" }, 200).Rows.Count + " wierszy");
        Measure("Historia: strona nr 50 (stronicowanie kluczem), 180 dni", () =>
        {
            PageCursor? c = null;
            int n = 0;
            for (int i = 0; i < 50; i++)
            {
                var page = q.Search(new EventFilter { FromMs = start }, 200, c);
                c = page.Next;
                n = page.Rows.Count;
            }
            return "50 stron po 200, ostatnia: " + n;
        });
        Measure("Historia: liczba wyników dla jednego IP, 7 dni", () => q.Count(new EventFilter { FromMs = now - 7 * d, ClientIp = clients[7] }).ToString("N0") + " zdarzeń");
        Measure("Statystyki: podsumowanie 24 h", () => s.Summary(now - d, now).Total.ToString("N0") + " zapytań");
        Measure("Statystyki: podsumowanie 180 dni", () => s.Summary(start, now).Total.ToString("N0") + " zapytań");
        Measure("Statystyki: oś czasu 1 h co minutę", () => s.Timeline(now - h, now, 60_000).Count + " punktów");
        Measure("Statystyki: oś czasu 180 dni co dzień", () => s.Timeline(start, now, d).Count + " punktów");
        Measure("Statystyki: TOP 20 komputerów, 30 dni", () => s.TopClients(now - 30 * d, now).Count + " pozycji");
        Measure("Statystyki: TOP 20 domen, 24 h", () => s.TopDomains(now - d, now).Count + " pozycji");
        Measure("Statystyki: TOP 20 domen, 180 dni", () => s.TopDomains(start, now).Count + " pozycji");
        Measure("Statystyki: aktywność jednego komputera, 30 dni co godzinę", () => s.ClientActivity(clients[7], now - 30 * d, now, h).Count + " punktów");
        string csv = Path.Combine(root, "export.csv");
        Cold("Eksport CSV: jeden adres IP, 30 dni", () =>
        {
            long n = q.ExportCsv(new EventFilter { FromMs = now - 30 * d, ClientIp = clients[7] }, csv);
            return $"{n:N0} wierszy, {new FileInfo(csv).Length / 1048576.0:F1} MB";
        });
        using (var store = new EventStore(db))
        {
            var m = new Maintenance(store);
            Cold("Retencja: usunięcie najstarszych 10 dni", () => m.ApplyRetention(start + 10 * d).EventsDeleted.ToString("N0") + " usuniętych zdarzeń");
            Cold("Kopia zapasowa (Online Backup API)", () =>
            {
                string p = m.Backup(Path.Combine(root, "backup"), 2);
                return $"{new FileInfo(p).Length / 1073741824.0:F2} GB";
            });
            Cold("Kontrola integralności (quick_check)", () =>
            {
                using var conn = Database.OpenRead(db);
                var errs = Database.QuickCheck(conn);
                return errs.Count == 0 ? "ok" : errs.Count + " błędów";
            });
        }

    }
}
