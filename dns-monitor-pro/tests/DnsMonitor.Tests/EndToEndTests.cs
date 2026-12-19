using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using DnsMonitor.Collector;
using DnsMonitor.Data;
using DnsMonitor.Receiver;
using DnsMonitor.Shared;
using DnsMonitor.Shared.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DnsMonitor.Tests;

/// <summary>Prawdziwy odbiornik (Kestrel + mTLS + SQLite) uruchamiany w procesie testu na porcie pętli zwrotnej.</summary>
public sealed class ReceiverHarness : IAsyncDisposable
{
    public string Root { get; }
    public int Port { get; } = T.FreePort();
    public string PipeName { get; } = "dnsmon-test-" + Guid.NewGuid().ToString("N");
    public ReceiverSettings Settings { get; }
    public WebApplication? App { get; private set; }
    public ReceiverState State => App!.Services.GetRequiredService<ReceiverState>();
    public string DbPath => Settings.DatabasePath;

    public ReceiverHarness(string root)
    {
        Root = root;
        Settings = new ReceiverSettings
        {
            ListenPort = Port, DataDirectory = Path.Combine(root, "data"), BackupDirectory = Path.Combine(root, "backup"), MinFreeDiskMb = 100,
            Identification = { Enabled = false },
        };
    }

    public async Task StartAsync(bool pipe = false)
    {
        App = ReceiverApp.Build(new ReceiverOptions
        {
            Root = Root, Settings = Settings, Port = Port, LoopbackOnly = true, BackgroundServices = false, AdminPipe = pipe, PipeName = PipeName,
        });
        await App.StartAsync();
    }

    public async Task StopAsync()
    {
        if (App == null) return;
        await App.StopAsync();
        await App.DisposeAsync();
        App = null;
    }

    public long Count() => new EventQuery(DbPath).Count(new EventFilter());

    public ValueTask DisposeAsync() => new(StopAsync());
}

public sealed class ScriptedSource : IDnsEventSource
{
    private readonly BlockingCollection<RawDnsEvent> _queue = new();
    private int _xid;
    public long EventsLost => 0;

    public void Emit(int count, string prefix, string ip = "192.168.10.50")
    {
        long now = T.Now;
        for (int i = 0; i < count; i++)
        {
            int xid = Interlocked.Increment(ref _xid);
            string name = $"{prefix}{i}.example.com";
            _queue.Add(new RawDnsEvent(RawKind.Query, now, ip, 50000, xid, name, 1, -1, false, "192.168.10.2"));
            _queue.Add(new RawDnsEvent(RawKind.Response, now, ip, 50000, xid, name, 1, 0, false, "192.168.10.2"));
        }
    }

    public void Run(Action<RawDnsEvent> sink, CancellationToken ct)
    {
        try
        {
            foreach (var e in _queue.GetConsumingEnumerable(ct)) sink(e);
        }
        catch (OperationCanceledException) { }
    }
}

/// <summary>Kolektor (potok + bufor + nadajnik mTLS) sparowany z odbiornikiem testowym.</summary>
public sealed class CollectorHarness : IAsyncDisposable
{
    public string Root { get; }
    public CollectorSettings Settings { get; }
    public CollectorIdentity Identity { get; }
    public ScriptedSource Source { get; } = new();
    public CollectorPipeline? Pipeline { get; private set; }
    private CancellationTokenSource? _cts;
    private Task? _run;

    public CollectorHarness(string root, PairResult pairing, long spoolMaxBytes = 64 << 20)
    {
        Root = root;
        var bundle = CollectorIdentity.Import(root, pairing.BundleJson, pairing.Passphrase);
        Identity = CollectorIdentity.Load(root);
        Settings = new CollectorSettings
        {
            ReceiverUrls = bundle.ReceiverUrls, SpoolDirectory = Path.Combine(root, "spool"), SpoolMaxBytes = spoolMaxBytes, SpoolSegmentBytes = 256 * 1024,
            SendIntervalMs = 50, ResponseWaitMs = 200, BatchMaxEvents = 500, HeartbeatSeconds = 1, MaxBackoffSeconds = 1,
        };
    }

    public void Start(Func<HttpMessageHandler, HttpMessageHandler>? wrapHandler = null)
    {
        HttpMessageHandler handler = BatchSender.CreateHandler(Identity);
        if (wrapHandler != null) handler = wrapHandler(handler);
        Pipeline = new CollectorPipeline(Settings, Identity, Source, NullLogger.Instance, handler);
        _cts = new CancellationTokenSource();
        _run = Task.Run(() => Pipeline.RunAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        if (_cts == null) return;
        _cts.Cancel();
        try { await _run!; } catch (OperationCanceledException) { }
        Pipeline!.Dispose();
        Pipeline = null;
        _cts.Dispose();
        _cts = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        Identity.Dispose();
    }
}

public class EndToEndTests
{
    private static async Task<(ReceiverHarness Receiver, CollectorHarness Collector)> Setup(TempDir dir, long spoolMax = 64 << 20)
    {
        var receiver = new ReceiverHarness(dir.Sub("receiver"));
        await receiver.StartAsync();
        var pairing = receiver.State.PairCollector("DC01", "127.0.0.1", "test");
        return (receiver, new CollectorHarness(dir.Sub("collector"), pairing, spoolMax));
    }

    [Fact]
    public async Task Dns_query_travels_from_collector_to_database_over_mutual_tls()
    {
        using var dir = new TempDir();
        var (receiver, collector) = await Setup(dir);
        await using var _r = receiver;
        await using var _c = collector;
        collector.Start();
        collector.Source.Emit(250, "host");

        await T.WaitUntil(() => receiver.Count() == 250, what: "250 zdarzeń w bazie");
        var row = new EventQuery(receiver.DbPath).Search(new EventFilter { Domain = "host7.example.com" }, 1).Rows.Single();
        Assert.Equal(("192.168.10.50", "host7.example.com", "A", "NOERROR", "192.168.10.2"), (row.ClientIp, row.Domain, row.TypeText, row.StatusText, row.ServerIp));

        await T.WaitUntil(() => collector.Pipeline!.Spool.PendingEvents == 0, what: "pusty bufor");
        var info = new AdminQuery(receiver.DbPath).Collectors().Single();
        Assert.Equal("DC01", info.Name);
        Assert.NotNull(info.LastSeen);
        Assert.Equal(Environment.MachineName, info.Host);
    }

    [Fact]
    public async Task Events_are_buffered_while_receiver_is_down_and_delivered_exactly_once_afterwards()
    {
        using var dir = new TempDir();
        var (receiver, collector) = await Setup(dir);
        await using var _r = receiver;
        await using var _c = collector;
        await receiver.StopAsync(); // komputer z aplikacją wyłączony

        collector.Start();
        collector.Source.Emit(3000, "offline");
        await T.WaitUntil(() => collector.Pipeline!.Spool.PendingEvents == 3000, what: "3000 zdarzeń w buforze");
        Assert.False(collector.Pipeline!.Sender.Status.Connected);

        // Restart usługi kolektora w trakcie awarii: bufor musi przetrwać.
        await collector.StopAsync();
        collector.Start();
        Assert.Equal(3000, collector.Pipeline!.Spool.PendingEvents);
        collector.Source.Emit(500, "po-restarcie");

        await receiver.StartAsync();
        await T.WaitUntil(() => receiver.Count() == 3500, 60_000, "3500 zdarzeń po przywróceniu połączenia");
        await T.WaitUntil(() => collector.Pipeline!.Spool.PendingEvents == 0, what: "pusty bufor");
        await Task.Delay(500);
        Assert.Equal(3500, receiver.Count());
        Assert.Empty(new AdminQuery(receiver.DbPath).DataLoss());
    }

    private sealed class DropResponsesHandler(HttpMessageHandler inner, int dropFirst) : DelegatingHandler(inner)
    {
        public int Dropped;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (response.IsSuccessStatusCode && Interlocked.Increment(ref Dropped) <= dropFirst)
            {
                response.Dispose();
                throw new HttpRequestException("Symulowana utrata potwierdzenia (odpowiedź nie dotarła do kolektora).");
            }
            return response;
        }
    }

    [Fact]
    public async Task Lost_acknowledgements_cause_retransmission_without_duplicates()
    {
        using var dir = new TempDir();
        var (receiver, collector) = await Setup(dir);
        await using var _r = receiver;
        await using var _c = collector;
        DropResponsesHandler? dropper = null;
        collector.Source.Emit(1200, "retry");
        collector.Start(inner => dropper = new DropResponsesHandler(inner, dropFirst: 2));

        await T.WaitUntil(() => collector.Pipeline!.Spool.PendingEvents == 0 && collector.Pipeline.Spool.LastSeq == 1200, 60_000, "bufor opróżniony mimo utraty potwierdzeń");
        Assert.True(dropper!.Dropped > 2);
        Assert.Equal(1200, receiver.Count());
        using var conn = Database.OpenRead(receiver.DbPath);
        Assert.Equal(1200L, Database.Scalar(conn, "SELECT COUNT(DISTINCT seq) FROM dns_events"));
    }

    [Fact]
    public async Task Receiver_restart_mid_stream_loses_and_duplicates_nothing()
    {
        using var dir = new TempDir();
        var (receiver, collector) = await Setup(dir);
        await using var _r = receiver;
        await using var _c = collector;
        collector.Start();
        collector.Source.Emit(1000, "a");
        await T.WaitUntil(() => receiver.Count() == 1000, what: "pierwsza partia");
        await receiver.StopAsync();
        collector.Source.Emit(1000, "b");
        await Task.Delay(300);
        await receiver.StartAsync();
        await T.WaitUntil(() => receiver.Count() == 2000, 60_000, "druga partia po restarcie odbiornika");
    }

    [Fact]
    public async Task Spool_overflow_is_reported_to_receiver_as_data_loss()
    {
        using var dir = new TempDir();
        var (receiver, collector) = await Setup(dir, spoolMax: 1 << 20);
        await using var _r = receiver;
        await using var _c = collector;
        await receiver.StopAsync();
        collector.Start();
        collector.Source.Emit(40_000, "overflow");
        await T.WaitUntil(() => collector.Pipeline!.Spool.LastSeq == 40_000, 30_000, "zapis do bufora");
        Assert.NotEmpty(collector.Pipeline!.Spool.PendingLosses());

        await receiver.StartAsync();
        await T.WaitUntil(() => collector.Pipeline!.Spool.PendingEvents == 0 && collector.Pipeline.Spool.PendingLosses().Count == 0, 60_000, "dostarczenie po przepełnieniu");
        var losses = new AdminQuery(receiver.DbPath).DataLoss();
        Assert.NotEmpty(losses);
        Assert.All(losses, l => Assert.Equal("spool-overflow", l.Reason));
        Assert.Equal(40_000, receiver.Count() + losses.Sum(l => l.Count)); // każde brakujące zdarzenie jest zgłoszone
    }

    [Fact]
    public async Task Low_disk_space_pauses_ingest_and_collector_keeps_buffering()
    {
        using var dir = new TempDir();
        var (receiver, collector) = await Setup(dir);
        await using var _r = receiver;
        await using var _c = collector;
        receiver.State.Settings.MinFreeDiskMb = int.MaxValue; // symulacja: „za mało miejsca”
        collector.Start();
        collector.Source.Emit(300, "disk");
        await T.WaitUntil(() => collector.Pipeline!.Spool.PendingEvents == 300, what: "zdarzenia w buforze");
        await T.WaitUntil(() => receiver.State.Warnings().Any(w => w.Contains("Brak miejsca")), what: "ostrzeżenie o braku miejsca");
        Assert.Equal(0, receiver.Count());

        receiver.State.Settings.MinFreeDiskMb = 100;
        await T.WaitUntil(() => receiver.Count() == 300, 90_000, "wznowienie po zwolnieniu miejsca");
    }

    [Fact]
    public async Task Corrupted_database_is_replaced_on_start_and_collectors_stay_paired()
    {
        using var dir = new TempDir();
        var (receiver, collector) = await Setup(dir);
        await using var _r = receiver;
        await using var _c = collector;
        await receiver.StopAsync();
        foreach (var f in Directory.GetFiles(Path.GetDirectoryName(receiver.DbPath)!, "dnsmonitor.db*")) File.Delete(f);
        File.WriteAllBytes(receiver.DbPath, Enumerable.Repeat((byte)0x33, 16384).ToArray());

        await receiver.StartAsync();
        Assert.Contains(receiver.State.Warnings(), w => w.Contains("uszkodzona"));
        Assert.Single(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(receiver.DbPath)!, "corrupt"), "*.db"));
        collector.Start();
        collector.Source.Emit(100, "after-recovery");
        await T.WaitUntil(() => receiver.Count() == 100, 30_000, "odbiór po odtworzeniu bazy");
        Assert.Contains(new AdminQuery(receiver.DbPath).Audit(), a => a.Action == "database-recovered");
    }
}

/// <summary>Bezpieczeństwo komunikacji: bez ważnego, sparowanego certyfikatu nic nie da się wysłać.</summary>
public class SecurityTests
{
    private static ByteArrayContent Body(Guid collectorId)
    {
        var batch = T.Batch(Guid.NewGuid(), T.Ev(1, T.Now, "10.0.0.1", "intruz.example.com"));
        batch.CollectorId = collectorId;
        var c = new ByteArrayContent(BatchCodec.Encode(batch));
        c.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return c;
    }

    private static HttpClient Client(System.Security.Cryptography.X509Certificates.X509Certificate2? cert)
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true; // atakujący nie weryfikuje serwera
        handler.SslOptions.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        if (cert != null)
        {
            handler.SslOptions.ClientCertificates = new() { cert };
            handler.SslOptions.LocalCertificateSelectionCallback = (_, _, _, _, _) => cert;
        }
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    private static async Task<bool> Rejected(HttpClient client, string url, Guid id)
    {
        try
        {
            using var response = await client.PostAsync(url, Body(id));
            return !response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return true; }
        catch (IOException) { return true; }
        catch (AuthenticationException) { return true; }
    }

    [Fact]
    public async Task Unauthenticated_and_foreign_clients_are_rejected()
    {
        using var dir = new TempDir();
        await using var receiver = new ReceiverHarness(dir.Sub("receiver"));
        await receiver.StartAsync();
        var pairing = receiver.State.PairCollector("DC01", "127.0.0.1", "test");
        string url = $"https://127.0.0.1:{receiver.Port}/ingest/v1/batch";

        // 1. Brak certyfikatu klienta.
        using (var anonymous = Client(null)) Assert.True(await Rejected(anonymous, url, pairing.CollectorId));

        // 2. Certyfikat z obcego CA (nawet z poprawnym identyfikatorem kolektora).
        using var foreignCa = Pki.CreateCa("Obce CA");
        using var foreignCert = Pki.IssueClientCertificate(foreignCa, pairing.CollectorId, "DC01");
        using (var foreign = Client(foreignCert)) Assert.True(await Rejected(foreign, url, pairing.CollectorId));

        // 3. Certyfikat podpisany przez właściwe CA, ale niezarejestrowany przy parowaniu.
        using var unregistered = Pki.IssueClientCertificate(receiver.State.Pki.Ca, Guid.NewGuid(), "podrobiony");
        using (var c = Client(unregistered)) Assert.True(await Rejected(c, url, pairing.CollectorId));

        // 4. Zwykły HTTP na porcie TLS.
        using (var plain = new HttpClient { Timeout = TimeSpan.FromSeconds(5) })
            Assert.True(await Rejected(plain, $"http://127.0.0.1:{receiver.Port}/ingest/v1/batch", pairing.CollectorId));

        Assert.Equal(0, receiver.Count());
    }

    [Fact]
    public async Task Paired_collector_is_accepted_until_revoked_and_cannot_impersonate_another()
    {
        using var dir = new TempDir();
        await using var receiver = new ReceiverHarness(dir.Sub("receiver"));
        await receiver.StartAsync();
        var pairing = receiver.State.PairCollector("DC01", "127.0.0.1", "test");
        var other = receiver.State.PairCollector("DC02", "127.0.0.1", "test");
        string url = $"https://127.0.0.1:{receiver.Port}/ingest/v1/batch";
        var bundle = PairingBundle.FromJson(pairing.BundleJson);
        using var cert = Pki.LoadPfx(Convert.FromBase64String(bundle.ClientPfx), pairing.Passphrase);

        using (var ok = Client(cert))
        {
            using var response = await ok.PostAsync(url, Body(pairing.CollectorId));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            // Podszycie się pod inny kolektor własnym certyfikatem.
            using var spoof = await ok.PostAsync(url, Body(other.CollectorId));
            Assert.Equal(HttpStatusCode.Forbidden, spoof.StatusCode);

            // Uszkodzona paczka.
            using var garbage = await ok.PostAsync(url, new ByteArrayContent(new byte[] { 1, 2, 3 }));
            Assert.Equal(HttpStatusCode.BadRequest, garbage.StatusCode);
        }
        Assert.Equal(1, receiver.Count());

        long id = new AdminQuery(receiver.DbPath).Collectors().Single(c => c.Name == "DC01").Id;
        Assert.True(receiver.State.Db!.Admin.RevokeCollector(id));
        receiver.State.ReloadCollectors();
        using (var revoked = Client(cert)) Assert.True(await Rejected(revoked, url, pairing.CollectorId));
        Assert.Equal(1, receiver.Count());
    }

    [Fact]
    public async Task Collector_refuses_to_talk_to_an_impostor_receiver()
    {
        using var dir = new TempDir();
        await using var real = new ReceiverHarness(dir.Sub("real"));
        await real.StartAsync();
        var pairing = real.State.PairCollector("DC01", "127.0.0.1", "test");

        // Podstawiony odbiornik z własnym CA nasłuchuje pod adresem, na który kolektor wysyła dane.
        await using var impostor = new ReceiverHarness(dir.Sub("impostor"));
        await impostor.StartAsync();

        var collectorRoot = dir.Sub("collector");
        var bundle = CollectorIdentity.Import(collectorRoot, pairing.BundleJson, pairing.Passphrase);
        using var identity = CollectorIdentity.Load(collectorRoot);
        var settings = new CollectorSettings { ReceiverUrls = { $"https://127.0.0.1:{impostor.Port}" }, SpoolDirectory = Path.Combine(collectorRoot, "spool") };
        using var spool = new Spool(settings.SpoolDirectory, 1 << 20, 64 * 1024);
        spool.Append(new[] { T.Ev(0, T.Now, "10.0.0.1", "tajne.firma.local") });
        using var sender = new BatchSender(spool, settings, identity, NullLogger.Instance);

        await Assert.ThrowsAsync<HttpRequestException>(() => sender.SendOnceAsync(default));
        Assert.Equal(1, spool.PendingEvents);
        Assert.Equal(0, impostor.Count());
    }

    [Fact]
    public void Pairing_bundle_protects_private_key_with_passphrase()
    {
        using var dir = new TempDir();
        using var ca = Pki.CreateCa("Test CA");
        var id = Guid.NewGuid();
        using var cert = Pki.IssueClientCertificate(ca, id, "DC01");
        var bundle = new PairingBundle
        {
            CollectorId = id, Name = "DC01", ReceiverUrls = { "https://10.0.0.5:47853" },
            CaCertificate = Convert.ToBase64String(ca.RawData), ClientPfx = Convert.ToBase64String(Pki.ExportPfx(cert, "DOBRE-HASLO")),
        };
        Assert.DoesNotContain("PRIVATE KEY", bundle.ToJson());
        Assert.Throws<InvalidOperationException>(() => CollectorIdentity.Import(dir.Path, bundle.ToJson(), "ZLE-HASLO"));
        Assert.False(CollectorIdentity.Exists(dir.Path));
        CollectorIdentity.Import(dir.Path, bundle.ToJson(), "DOBRE-HASLO");
        using var loaded = CollectorIdentity.Load(dir.Path);
        Assert.True(loaded.ClientCertificate.HasPrivateKey);
        Assert.Equal(id, loaded.CollectorId);
    }

    [Fact]
    public void Certificates_are_validated_only_against_the_pinned_ca()
    {
        using var ca1 = Pki.CreateCa("CA 1");
        using var ca2 = Pki.CreateCa("CA 2");
        using var server = Pki.IssueServerCertificate(ca1, new[] { "receiver", "10.0.0.5" });
        using var client = Pki.IssueClientCertificate(ca1, Guid.NewGuid(), "DC01");
        Assert.True(Pki.ValidateAgainstCa(server, ca1, serverAuth: true, out _));
        Assert.False(Pki.ValidateAgainstCa(server, ca2, serverAuth: true, out _));
        Assert.False(Pki.ValidateAgainstCa(client, ca1, serverAuth: true, out _)); // certyfikat kliencki nie może udawać serwera
        Assert.True(Pki.ValidateAgainstCa(client, ca1, serverAuth: false, out _));
    }
}

public class AdminChannelTests
{
    [Fact]
    public async Task Status_settings_audit_pairing_and_alert_acknowledgement_work_over_pipe()
    {
        using var dir = new TempDir();
        await using var receiver = new ReceiverHarness(dir.Sub("receiver"));
        await receiver.StartAsync(pipe: true);
        var client = new AdminClient(receiver.PipeName);

        var status = await client.CallAsync<ServiceStatus>("status");
        Assert.Equal(receiver.DbPath, status.DatabasePath);
        Assert.Equal(180, status.RetentionDays);
        Assert.Empty(status.Collectors);

        var settings = await client.CallAsync<ReceiverSettings>("getSettings");
        settings.RetentionDays = 90;
        settings.Alerts.HighVolumeQueries = 9999;
        await client.CallAsync<string>("setSettings", settings);
        Assert.Equal(90, receiver.State.Settings.RetentionDays);
        Assert.Equal(90, JsonFile.Load<ReceiverSettings>(Path.Combine(receiver.Root, "receiver.json")).RetentionDays);
        var audit = new AdminQuery(receiver.DbPath).Audit().Single(a => a.Action == "settings-changed");
        Assert.Contains("RetentionDays: 180 → 90", audit.Details);
        Assert.Contains("Alerts.HighVolumeQueries: 6000 → 9999", audit.Details);
        Assert.False(string.IsNullOrEmpty(audit.User));

        settings.RetentionDays = 0;
        var ex = await Assert.ThrowsAsync<AdminException>(() => client.CallAsync<string>("setSettings", settings));
        Assert.Contains("Retencja", ex.Message);
        Assert.Equal(90, receiver.State.Settings.RetentionDays);

        var pair = await client.CallAsync<PairResult>("pairCollector", new PairRequest { Name = "DC01", ReceiverHost = "192.168.10.20" });
        Assert.Contains("https://192.168.10.20:", pair.BundleJson);
        Assert.Matches("^[A-Z2-9]{5}(-[A-Z2-9]{5}){4}$", pair.Passphrase);
        Assert.Single((await client.CallAsync<ServiceStatus>("status")).Collectors);
        Assert.Contains(new AdminQuery(receiver.DbPath).Audit(), a => a.Action == "collector-paired");

        long alertId = receiver.State.Db!.Admin.UpsertAlert(new AlertRow { Created = T.Now, Updated = T.Now, ClientIp = "10.0.0.1", Severity = 2, Title = "Test" }, 0);
        await client.CallAsync<string>("ackAlert", new IdRequest { Id = alertId });
        Assert.Equal(0, new AdminQuery(receiver.DbPath).OpenAlertCount());

        var backup = await client.CallAsync<string>("backupNow");
        Assert.True(File.Exists(backup));
        await Assert.ThrowsAsync<AdminException>(() => client.CallAsync<string>("nieznana-operacja"));
    }

    [Fact]
    public async Task Alert_service_writes_alert_with_identified_computer()
    {
        using var dir = new TempDir();
        await using var receiver = new ReceiverHarness(dir.Sub("receiver"));
        receiver.Settings.Alerts.HighVolumeQueries = 500;
        await receiver.StartAsync();
        var state = receiver.State;
        long now = T.Now;
        long col = state.Db!.Admin.RegisterCollector(Guid.NewGuid(), "DC01", "T", now);
        state.Db.Assignments.Apply("192.168.10.77", new IdentityResult("PC-77", true, "AD+DNS-A"), now - 60_000, 600_000);
        var result = state.Db.Store.Ingest(col, T.Batch(Guid.NewGuid(),
            Enumerable.Range(1, 800).Select(i => T.Ev(i, now - i, "192.168.10.77", "www.example.com")).ToArray()), null, now);
        state.Alerts.Observe(result.Events, now);

        Assert.Equal(1, AlertService.Evaluate(state, now));
        var alert = new AdminQuery(receiver.DbPath).Alerts(0, false).Single();
        Assert.Equal(("192.168.10.77", "PC-77", AlertSeverity.Observation), (alert.ClientIp, alert.Computer, alert.Severity));
        Assert.Contains("800", alert.Reasons);
    }
}
