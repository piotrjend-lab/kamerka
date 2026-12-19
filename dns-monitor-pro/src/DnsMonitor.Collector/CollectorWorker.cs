using System.Threading.Channels;
using DnsMonitor.Shared;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DnsMonitor.Collector;

/// <summary>
/// Potok kolektora: źródło zdarzeń → kolejka w pamięci (ograniczona) → korelacja → bufor dyskowy → nadajnik.
/// Odczyt ETW nigdy nie czeka na dysk ani sieć, więc kolektor nie może spowolnić serwera DNS.
/// </summary>
public sealed class CollectorPipeline : IDisposable
{
    private readonly CollectorSettings _settings;
    private readonly IDnsEventSource _source;
    private readonly ILogger _log;
    private readonly Channel<RawDnsEvent> _queue;
    private readonly HashSet<string> _ignored;
    private long _queueDropped;
    private long _reportedSourceLost;

    public Spool Spool { get; }
    public BatchSender Sender { get; }

    public CollectorPipeline(CollectorSettings settings, CollectorIdentity identity, IDnsEventSource source, ILogger log, HttpMessageHandler? handler = null)
    {
        _settings = settings;
        _source = source;
        _log = log;
        _ignored = new HashSet<string>(settings.IgnoredClients, StringComparer.OrdinalIgnoreCase);
        _queue = Channel.CreateBounded<RawDnsEvent>(new BoundedChannelOptions(200_000)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropWrite,
        }, _ => Interlocked.Increment(ref _queueDropped));
        var spoolDir = string.IsNullOrWhiteSpace(settings.SpoolDirectory) ? Path.Combine(AppPaths.CollectorRoot, "spool") : settings.SpoolDirectory;
        Spool = new Spool(spoolDir, settings.SpoolMaxBytes, settings.SpoolSegmentBytes);
        Sender = new BatchSender(Spool, settings, identity, log, () => _source.EventsLost + Interlocked.Read(ref _queueDropped), handler);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var sourceThread = new Thread(() => RunSource(ct)) { IsBackground = true, Name = "dns-source" };
        sourceThread.Start();
        var sender = Task.Run(() => Sender.RunAsync(ct), CancellationToken.None);
        try
        {
            await ProcessAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await sender.ConfigureAwait(false);
            sourceThread.Join(TimeSpan.FromSeconds(5));
        }
    }

    private void RunSource(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _log.LogInformation("Uruchamianie źródła zdarzeń DNS ({Source}).", _source.GetType().Name);
                _source.Run(e =>
                {
                    if (_ignored.Count > 0 && _ignored.Contains(e.ClientIp)) return;
                    _queue.Writer.TryWrite(e);
                }, ct);
                if (ct.IsCancellationRequested) break;
                // Sesja ETW zakończyła się bez żądania (np. zatrzymana zewnętrznie) — wznawiamy.
                _log.LogWarning("Źródło zdarzeń DNS zakończyło pracę; ponowne uruchomienie za 5 s.");
                failures = 0;
            }
            catch (Exception ex)
            {
                failures++;
                if (failures == 1 || failures % 12 == 0)
                    _log.LogError(ex, "Błąd źródła zdarzeń DNS (próba {Failures}).", failures);
            }
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
        }
    }

    private async Task ProcessAsync(CancellationToken ct)
    {
        var correlator = new QueryCorrelator(_settings.ResponseWaitMs, _settings.MaxPendingQueries);
        var output = new List<DnsEvent>(1024);
        long lastSync = Environment.TickCount64;
        var reader = _queue.Reader;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                int n = 0;
                while (n < 5000 && reader.TryRead(out var raw))
                {
                    correlator.Process(raw, now, output);
                    n++;
                }
                correlator.Sweep(now, output);
                if (output.Count > 0)
                {
                    AppendWithRetry(output, ct);
                    output.Clear();
                }
                ReportSourceLoss(now);
                if (Environment.TickCount64 - lastSync > 5000)
                {
                    try { Spool.Sync(); } catch (IOException ex) { _log.LogWarning("Synchronizacja bufora nie powiodła się: {Error}", ex.Message); }
                    lastSync = Environment.TickCount64;
                }
                if (n == 0)
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(200);
                    try { await reader.WaitToReadAsync(cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { /* limit czasu albo zatrzymanie */ }
                }
            }
        }
        finally
        {
            while (reader.TryRead(out var raw)) correlator.Process(raw, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), output);
            correlator.Drain(output);
            try
            {
                if (output.Count > 0) Spool.Append(output);
                Spool.Sync();
            }
            catch (IOException ex)
            {
                _log.LogError("Nie udało się zapisać ostatnich zdarzeń do bufora: {Error}", ex.Message);
            }
        }
    }

    private void AppendWithRetry(List<DnsEvent> events, CancellationToken ct)
    {
        try
        {
            Spool.Append(events);
        }
        catch (IOException ex)
        {
            // Np. brak miejsca na dysku serwera: nie blokujemy potoku, tylko rejestrujemy utratę.
            _log.LogError("Zapis do bufora dyskowego nie powiódł się ({Error}); utracono {Count} zdarzeń.", ex.Message, events.Count);
            try { Spool.AddLoss("spool-write-failed", events.Count, events[0].TimestampMs); }
            catch (IOException) { /* dysk nadal niedostępny */ }
        }
    }

    private void ReportSourceLoss(long nowMs)
    {
        long lost = _source.EventsLost + Interlocked.Read(ref _queueDropped);
        long delta = lost - _reportedSourceLost;
        if (delta <= 0) return;
        _reportedSourceLost = lost;
        _log.LogWarning("Źródło zgubiło {Count} zdarzeń (przepełnienie buforów ETW lub kolejki).", delta);
        try { Spool.AddLoss("etw-lost", delta, nowMs); }
        catch (IOException ex) { _log.LogWarning("Nie udało się zapisać informacji o utracie danych: {Error}", ex.Message); }
    }

    public void Dispose()
    {
        Sender.Dispose();
        Spool.Dispose();
    }
}

public sealed class CollectorWorker(CollectorSettings settings, ILogger<CollectorWorker> log, IHostApplicationLifetime lifetime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (!CollectorIdentity.Exists(AppPaths.CollectorRoot))
            {
                log.LogCritical("Kolektor nie jest sparowany z odbiornikiem. Uruchom: DnsMonitor.Collector.exe import-pairing <plik> i zrestartuj usługę.");
                Environment.ExitCode = 2;
                lifetime.StopApplication();
                return;
            }
            using var identity = CollectorIdentity.Load(AppPaths.CollectorRoot);
            IDnsEventSource source;
            if (string.Equals(settings.Source, "Simulated", StringComparison.OrdinalIgnoreCase))
            {
                log.LogWarning("Kolektor działa ze źródłem SYMULOWANYM — dane nie pochodzą z serwera DNS.");
                source = new SimulatedDnsEventSource(settings.SimulatedQps);
            }
            else if (OperatingSystem.IsWindows())
            {
                source = new EtwDnsEventSource(settings.EtwBufferSizeMb, m => log.LogWarning("{Message}", m));
            }
            else
            {
                throw new PlatformNotSupportedException("Źródło ETW jest dostępne wyłącznie w systemie Windows.");
            }
            using var pipeline = new CollectorPipeline(settings, identity, source, log);
            log.LogInformation("Kolektor {Name} ({Id}) uruchomiony. Bufor: {Pending} oczekujących zdarzeń.", identity.Name, identity.CollectorId, pipeline.Spool.PendingEvents);
            await pipeline.RunAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            log.LogCritical(ex, "Krytyczny błąd kolektora.");
            Environment.ExitCode = 1;
            lifetime.StopApplication();
        }
    }
}
