using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace DnsMonitor.Collector;

public interface IDnsEventSource
{
    /// <summary>Liczba zdarzeń zgubionych przez źródło (np. przepełnienie buforów ETW).</summary>
    long EventsLost { get; }
    /// <summary>Blokuje do anulowania; każde zdarzenie przekazuje do <paramref name="sink"/>.</summary>
    void Run(Action<RawDnsEvent> sink, CancellationToken ct);
}

/// <summary>
/// Odczyt zdarzeń analitycznych serwera DNS w czasie rzeczywistym przez własną sesję ETW.
///
/// Kanału „Microsoft-Windows-DNSServer/Analytical” nie da się czytać na żywo przez Event Log API
/// (jest to kanał typu analytic zapisywany do pliku .etl; podgląd wymaga jego wyłączenia). Dlatego kolektor
/// włącza dostawcę {EB79061A-A566-4698-9119-3ED2807060E7} we własnej sesji czasu rzeczywistego i prosi
/// wyłącznie o zdarzenia 256–259. Nie zmienia to konfiguracji serwera DNS ani ustawień dziennika.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class EtwDnsEventSource(int bufferSizeMb, Action<string>? diagnostics = null) : IDnsEventSource
{
    public static readonly Guid ProviderGuid = new("EB79061A-A566-4698-9119-3ED2807060E7");
    public const string SessionName = "DnsMonitorPro-Collector";
    public const int QueryReceived = 256, ResponseSuccess = 257, ResponseFailure = 258, IgnoredQuery = 259;

    private long _lost;
    private bool _warnedNoPayload;
    public long EventsLost => Interlocked.Read(ref _lost);

    public void Run(Action<RawDnsEvent> sink, CancellationToken ct)
    {
        using var session = new TraceEventSession(SessionName) { StopOnDispose = true, BufferSizeMB = Math.Clamp(bufferSizeMb, 1, 256) };
        using var reg = ct.Register(() =>
        {
            try { session.Stop(); } catch (Exception) { /* sesja mogła już zostać zatrzymana */ }
        });
        session.EnableProvider(ProviderGuid, TraceEventLevel.Informational, ulong.MaxValue,
            new TraceEventProviderOptions { EventIDsToEnable = new List<int> { QueryReceived, ResponseSuccess, ResponseFailure, IgnoredQuery } });

        session.Source.Dynamic.All += data =>
        {
            if (data.ProviderGuid != ProviderGuid) return;
            int id = (int)data.ID;
            if (id is < QueryReceived or > IgnoredQuery) return;
            try
            {
                if (TryConvert(data, id, out var raw)) sink(raw);
                else if (!_warnedNoPayload)
                {
                    _warnedNoPayload = true;
                    diagnostics?.Invoke($"Zdarzenie {id} bez oczekiwanych pól (dostępne: {string.Join(",", data.PayloadNames ?? Array.Empty<string>())}).");
                }
            }
            catch (Exception ex)
            {
                if (!_warnedNoPayload)
                {
                    _warnedNoPayload = true;
                    diagnostics?.Invoke($"Błąd dekodowania zdarzenia {id}: {ex.Message}");
                }
            }
        };
        // Licznik zgubionych zdarzeń odczytujemy raz na sekundę (to wywołanie systemowe), a nie przy każdym zdarzeniu.
        // Po zatrzymaniu sesji odczyt kończy się błędem, dlatego ostatnia znana wartość pozostaje w _lost.
        using var lostTimer = new Timer(_ =>
        {
            if (TryReadLost(session, out long lost)) Interlocked.Exchange(ref _lost, lost);
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        session.Source.Process();
    }

    private static bool TryReadLost(TraceEventSession session, out long lost)
    {
        lost = 0;
        try
        {
            if (!session.IsActive) return false;
            lost = session.EventsLost;
            return true;
        }
        catch (Exception)
        {
            return false; // sesja została właśnie zatrzymana
        }
    }

    /// <summary>
    /// Pola wg manifestu dostawcy: 256 — TCP, InterfaceIP, Source, RD, QNAME, QTYPE, XID, Port, Flags…;
    /// 257/258 — TCP, InterfaceIP, Destination, QNAME, QTYPE, XID, RCODE, Port…; 259 — TCP, InterfaceIP, Reason, QNAME, QTYPE, XID.
    /// </summary>
    private static bool TryConvert(TraceEvent data, int id, out RawDnsEvent raw)
    {
        raw = default;
        string? qname = data.PayloadByName("QNAME") as string;
        if (qname == null) return false;
        string client = id == QueryReceived
            ? AsString(data.PayloadByName("Source"))
            : AsString(data.PayloadByName("Destination"));
        var kind = id switch
        {
            QueryReceived => RawKind.Query,
            IgnoredQuery => RawKind.Ignored,
            _ => RawKind.Response,
        };
        if (kind == RawKind.Ignored && client.Length == 0) client = AsString(data.PayloadByName("Source"));
        raw = new RawDnsEvent(
            kind,
            new DateTimeOffset(data.TimeStamp.ToUniversalTime()).ToUnixTimeMilliseconds(),
            client,
            AsInt(data.PayloadByName("Port")),
            AsInt(data.PayloadByName("XID")),
            qname,
            (ushort)AsInt(data.PayloadByName("QTYPE")),
            id is ResponseSuccess or ResponseFailure ? (short)AsInt(data.PayloadByName("RCODE")) : (short)-1,
            AsInt(data.PayloadByName("TCP")) != 0,
            AsString(data.PayloadByName("InterfaceIP")));
        return true;
    }

    internal static string AsString(object? v) => v switch
    {
        null => "",
        string s => s,
        System.Net.IPAddress ip => ip.ToString(),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
    };

    internal static int AsInt(object? v)
    {
        switch (v)
        {
            case null: return 0;
            case bool b: return b ? 1 : 0;
            case string s:
                if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)) return n;
                if (bool.TryParse(s, out bool sb)) return sb ? 1 : 0;
                return 0;
            default:
                try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
                catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException) { return 0; }
        }
    }

    /// <summary>Tryb diagnostyczny: wypisuje surowe zdarzenia dostawcy wraz z nazwami pól.</summary>
    public static int Probe(int seconds, TextWriter output)
    {
        int count = 0;
        using var session = new TraceEventSession(SessionName + "-Probe") { StopOnDispose = true };
        session.EnableProvider(ProviderGuid, TraceEventLevel.Informational, ulong.MaxValue,
            new TraceEventProviderOptions { EventIDsToEnable = new List<int> { QueryReceived, ResponseSuccess, ResponseFailure, IgnoredQuery } });
        session.Source.Dynamic.All += data =>
        {
            if (data.ProviderGuid != ProviderGuid) return;
            Interlocked.Increment(ref count);
            var names = data.PayloadNames ?? Array.Empty<string>();
            var fields = names.Where(n => n != "PacketData")
                .Select(n => $"{n}={AsString(data.PayloadByName(n))}({data.PayloadByName(n)?.GetType().Name})");
            output.WriteLine($"{data.TimeStamp:HH:mm:ss.fff} ID={(int)data.ID} {string.Join("; ", fields)}");
        };
        long lost = 0;
        using var timer = new Timer(_ =>
        {
            if (TryReadLost(session, out long l)) lost = l;
            try { session.Stop(); } catch (Exception) { /* sesja mogła już zostać zatrzymana */ }
        }, null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
        session.Source.Process();
        output.WriteLine($"Odebrano zdarzeń: {count}; zgubionych przez ETW: {lost}");
        return count;
    }
}

/// <summary>Źródło syntetyczne — wyłącznie do testów i pokazów poza serwerem DNS.</summary>
public sealed class SimulatedDnsEventSource(int qps, int clients = 60) : IDnsEventSource
{
    private static readonly string[] Domains =
    {
        "www.example.com", "login.microsoftonline.com", "outlook.office365.com", "teams.microsoft.com", "dc01.firma.local",
        "update.googleapis.com", "ocsp.digicert.com", "ctldl.windowsupdate.com", "github.com", "api.nuget.org",
        "wpad.firma.local", "fileserver.firma.local", "nieistniejaca-domena.test", "cdn.jsdelivr.net", "time.windows.com",
    };

    public long EventsLost => 0;

    public void Run(Action<RawDnsEvent> sink, CancellationToken ct)
    {
        var rnd = new Random(12345);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long produced = 0;
        while (!ct.IsCancellationRequested)
        {
            long due = (long)(sw.Elapsed.TotalSeconds * qps);
            while (produced < due)
            {
                produced++;
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                string client = $"192.168.{10 + rnd.Next(0, 4)}.{10 + rnd.Next(0, Math.Max(1, clients / 4))}";
                string domain = rnd.Next(100) < 5 ? $"host{rnd.Next(100000)}.example.net" : Domains[rnd.Next(Domains.Length)];
                ushort qtype = rnd.Next(10) switch { 0 => 28, 1 => 12, 2 => 16, _ => 1 };
                int port = 49152 + rnd.Next(16000);
                int xid = rnd.Next(65536);
                sink(new RawDnsEvent(RawKind.Query, now, client, port, xid, domain, qtype, -1, false, "192.168.10.2"));
                short rcode = domain.EndsWith(".test", StringComparison.Ordinal) ? (short)3 : (short)0;
                if (rnd.Next(200) != 0)
                    sink(new RawDnsEvent(RawKind.Response, now, client, port, xid, domain, qtype, rcode, false, "192.168.10.2"));
            }
            ct.WaitHandle.WaitOne(10);
        }
    }
}
