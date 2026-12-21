using DnsMonitor.Shared;

namespace DnsMonitor.Collector;

public enum RawKind : byte { Query, Response, Ignored }

/// <summary>Surowe zdarzenie dostawcy Microsoft-Windows-DNSServer (256/257/258/259).</summary>
public readonly record struct RawDnsEvent(
    RawKind Kind, long TimestampMs, string ClientIp, int Port, int Xid, string QName, ushort QType, short RCode, bool Tcp, string ServerIp);

/// <summary>
/// Łączy zapytanie (zdarzenie 256) z odpowiedzią serwera (257/258), żeby jedno zapytanie dawało jeden
/// rekord z kodem odpowiedzi. Zapytanie bez odpowiedzi w zadanym czasie jest zapisywane ze statusem
/// „brak odpowiedzi”. Pamięć jest ograniczona limitem oczekujących zapytań.
/// </summary>
public sealed class QueryCorrelator(int waitMs, int maxPending)
{
    private readonly record struct Key(string ClientIp, int Port, int Xid, string QName, ushort QType);

    private readonly Dictionary<Key, (DnsEvent Event, long ArrivedMs)> _pending = new();
    private readonly Queue<(Key Key, DnsEvent Event, long ArrivedMs)> _order = new();

    public int PendingCount => _pending.Count;

    public void Process(in RawDnsEvent raw, long nowMs, List<DnsEvent> output)
    {
        string name = DnsNames.Normalize(raw.QName);
        var key = new Key(raw.ClientIp, raw.Port, raw.Xid, name, raw.QType);
        switch (raw.Kind)
        {
            case RawKind.Query:
            {
                var ev = new DnsEvent
                {
                    TimestampMs = raw.TimestampMs,
                    ClientIp = raw.ClientIp,
                    QName = name,
                    QType = raw.QType,
                    RCode = -1,
                    Flags = raw.Tcp ? DnsEventFlags.Tcp : DnsEventFlags.None,
                    ServerIp = raw.ServerIp,
                };
                if (_pending.Remove(key, out var previous))
                {
                    // Retransmisja z tym samym identyfikatorem: poprzednie zapytanie zostaje bez odpowiedzi.
                    previous.Event.Flags |= DnsEventFlags.NoResponse;
                    output.Add(previous.Event);
                }
                if (_pending.Count >= maxPending)
                {
                    ev.Flags |= DnsEventFlags.NoResponse;
                    output.Add(ev);
                    return;
                }
                _pending[key] = (ev, nowMs);
                _order.Enqueue((key, ev, nowMs));
                break;
            }
            case RawKind.Response:
            case RawKind.Ignored:
            {
                if (_pending.Remove(key, out var q))
                {
                    q.Event.RCode = raw.Kind == RawKind.Ignored ? (short)-1 : raw.RCode;
                    if (raw.Kind == RawKind.Ignored) q.Event.Flags |= DnsEventFlags.Ignored;
                    output.Add(q.Event);
                }
                else
                {
                    // Kolektor nie widział zapytania (np. start w trakcie pracy serwera) — rekord z samej odpowiedzi.
                    output.Add(new DnsEvent
                    {
                        TimestampMs = raw.TimestampMs,
                        ClientIp = raw.ClientIp,
                        QName = name,
                        QType = raw.QType,
                        RCode = raw.Kind == RawKind.Ignored ? (short)-1 : raw.RCode,
                        Flags = (raw.Tcp ? DnsEventFlags.Tcp : DnsEventFlags.None)
                                | (raw.Kind == RawKind.Ignored ? DnsEventFlags.Ignored : DnsEventFlags.ResponseOnly),
                        ServerIp = raw.ServerIp,
                    });
                }
                break;
            }
        }
    }

    /// <summary>Emituje zapytania, które zbyt długo czekają na odpowiedź.</summary>
    public void Sweep(long nowMs, List<DnsEvent> output)
    {
        while (_order.Count > 0)
        {
            var head = _order.Peek();
            bool stillPending = _pending.TryGetValue(head.Key, out var cur) && ReferenceEquals(cur.Event, head.Event);
            if (!stillPending)
            {
                _order.Dequeue();
                continue;
            }
            if (nowMs - head.ArrivedMs < waitMs) break;
            _order.Dequeue();
            _pending.Remove(head.Key);
            head.Event.Flags |= DnsEventFlags.NoResponse;
            output.Add(head.Event);
        }
    }

    /// <summary>Emituje wszystkie oczekujące zapytania (zatrzymanie usługi).</summary>
    public void Drain(List<DnsEvent> output)
    {
        foreach (var kv in _pending)
        {
            kv.Value.Event.Flags |= DnsEventFlags.NoResponse;
            output.Add(kv.Value.Event);
        }
        _pending.Clear();
        _order.Clear();
    }
}
