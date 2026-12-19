using System.Net;
using System.Net.Sockets;
using DnsMonitor.Data;
using DnsMonitor.Shared;

namespace DnsMonitor.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dnsmon-tests", Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public string Sub(string name)
    {
        var p = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(p);
        return p;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public static class T
{
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static DnsEvent Ev(long seq, long ts, string ip, string name, ushort qtype = 1, short rcode = 0) => new()
    {
        Seq = seq, TimestampMs = ts, ClientIp = ip, QName = name, QType = qtype, RCode = rcode, ServerIp = "192.168.10.2",
    };

    public static EventBatch Batch(Guid stream, params DnsEvent[] events) => new()
    {
        CollectorId = Guid.Empty, StreamId = stream, HostName = "DC01", AgentVersion = "1.0.0", Events = events.ToList(),
    };

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>Tworzy magazyn z jednym zarejestrowanym kolektorem; zwraca jego identyfikator.</summary>
    public static (EventStore Store, long Collector) NewStore(string dir)
    {
        var store = new EventStore(System.IO.Path.Combine(dir, "test.db"));
        long id = new AdminStore(store).RegisterCollector(Guid.NewGuid(), "DC01", "THUMB", Now);
        return (store, id);
    }

    public static async Task WaitUntil(Func<bool> condition, int timeoutMs = 15000, string? what = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Warunek nie został spełniony w czasie: " + what);
            await Task.Delay(50);
        }
    }
}
