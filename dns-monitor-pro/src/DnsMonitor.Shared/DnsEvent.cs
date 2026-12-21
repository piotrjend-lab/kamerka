namespace DnsMonitor.Shared;

/// <summary>Flagi zdarzenia DNS.</summary>
[Flags]
public enum DnsEventFlags : byte
{
    None = 0,
    /// <summary>Zapytanie przyszło po TCP.</summary>
    Tcp = 1,
    /// <summary>Serwer nie odesłał odpowiedzi w oknie korelacji (status nieznany).</summary>
    NoResponse = 2,
    /// <summary>Serwer zignorował zapytanie (zdarzenie 259 IGNORED_QUERY).</summary>
    Ignored = 4,
    /// <summary>Zdarzenie odtworzone wyłącznie z odpowiedzi (kolektor nie widział zapytania).</summary>
    ResponseOnly = 8,
}

/// <summary>
/// Pojedyncze zapytanie DNS zaobserwowane przez kolektor.
/// Unikalny identyfikator zdarzenia to trójka (CollectorId, StreamId, Seq).
/// </summary>
public sealed class DnsEvent
{
    /// <summary>Monotoniczny numer sekwencyjny nadawany przez bufor kolektora.</summary>
    public long Seq { get; set; }
    /// <summary>Czas wystąpienia zdarzenia na serwerze DNS, Unix ms (UTC).</summary>
    public long TimestampMs { get; set; }
    public string ClientIp { get; set; } = "";
    public string QName { get; set; } = "";
    public ushort QType { get; set; }
    /// <summary>Kod odpowiedzi DNS; -1 gdy nieznany.</summary>
    public short RCode { get; set; } = -1;
    public DnsEventFlags Flags { get; set; }
    /// <summary>Adres interfejsu serwera DNS, który obsłużył zapytanie.</summary>
    public string ServerIp { get; set; } = "";
}

/// <summary>Informacja o zdarzeniach bezpowrotnie utraconych po stronie kolektora.</summary>
public sealed class LossNotice
{
    public long FromSeq { get; set; }
    public long ToSeq { get; set; }
    public long Count { get; set; }
    public long FromTimestampMs { get; set; }
    public long ToTimestampMs { get; set; }
    /// <summary>"spool-overflow" | "etw-lost" | "spool-corrupt".</summary>
    public string Reason { get; set; } = "";
}

/// <summary>Paczka zdarzeń przesyłana z kolektora do odbiornika.</summary>
public sealed class EventBatch
{
    public Guid CollectorId { get; set; }
    /// <summary>Identyfikator strumienia; zmienia się, gdy bufor kolektora zostanie utworzony od nowa.</summary>
    public Guid StreamId { get; set; }
    public string HostName { get; set; } = "";
    public string AgentVersion { get; set; } = "";
    public long SpoolBytes { get; set; }
    public long SpoolPendingEvents { get; set; }
    public long EtwEventsLost { get; set; }
    public List<DnsEvent> Events { get; set; } = new();
    public List<LossNotice> Losses { get; set; } = new();
}

public sealed class BatchAck
{
    /// <summary>Najwyższy numer sekwencyjny trwale zapisany przez odbiornik dla tego strumienia.</summary>
    public long AckSeq { get; set; }
    public int Stored { get; set; }
    public int Duplicates { get; set; }
}

public static class DnsNames
{
    private static readonly Dictionary<ushort, string> Types = new()
    {
        [1] = "A", [2] = "NS", [5] = "CNAME", [6] = "SOA", [12] = "PTR", [13] = "HINFO", [15] = "MX", [16] = "TXT",
        [17] = "RP", [18] = "AFSDB", [24] = "SIG", [25] = "KEY", [28] = "AAAA", [29] = "LOC", [33] = "SRV",
        [35] = "NAPTR", [36] = "KX", [37] = "CERT", [39] = "DNAME", [41] = "OPT", [43] = "DS", [44] = "SSHFP",
        [46] = "RRSIG", [47] = "NSEC", [48] = "DNSKEY", [50] = "NSEC3", [51] = "NSEC3PARAM", [52] = "TLSA",
        [64] = "SVCB", [65] = "HTTPS", [99] = "SPF", [249] = "TKEY", [250] = "TSIG", [251] = "IXFR", [252] = "AXFR",
        [255] = "ANY", [256] = "URI", [257] = "CAA", [10] = "NULL",
    };

    private static readonly string[] RCodes =
    {
        "NOERROR", "FORMERR", "SERVFAIL", "NXDOMAIN", "NOTIMP", "REFUSED", "YXDOMAIN", "YXRRSET", "NXRRSET", "NOTAUTH", "NOTZONE",
    };

    public static IReadOnlyDictionary<ushort, string> AllTypes => Types;

    public static string TypeName(int qtype) =>
        Types.TryGetValue((ushort)qtype, out var n) ? n : "TYPE" + qtype;

    public static ushort? ParseType(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        foreach (var kv in Types)
            if (string.Equals(kv.Value, text, StringComparison.OrdinalIgnoreCase)) return kv.Key;
        if (text.StartsWith("TYPE", StringComparison.OrdinalIgnoreCase)) text = text[4..];
        return ushort.TryParse(text, out var v) ? v : null;
    }

    public static string RCodeName(int rcode) =>
        rcode < 0 ? "—" : rcode < RCodes.Length ? RCodes[rcode] : "RCODE" + rcode;

    /// <summary>Opis statusu po polsku do wyświetlenia w interfejsie.</summary>
    public static string StatusText(int rcode, DnsEventFlags flags)
    {
        if ((flags & DnsEventFlags.Ignored) != 0) return "Zignorowane";
        if (rcode < 0) return (flags & DnsEventFlags.NoResponse) != 0 ? "Brak odpowiedzi" : "Nieznany";
        return RCodeName(rcode);
    }

    /// <summary>Normalizuje nazwę: małe litery, bez końcowej kropki.</summary>
    public static string Normalize(string? qname)
    {
        if (string.IsNullOrEmpty(qname)) return ".";
        var s = qname.Trim();
        if (s.Length > 1 && s[^1] == '.') s = s[..^1];
        if (s.Length == 0) return ".";
        return s.ToLowerInvariant();
    }

    private static readonly HashSet<string> SecondLevelPublic = new(StringComparer.Ordinal)
    {
        "co", "com", "org", "net", "gov", "edu", "ac", "mil", "info", "biz", "waw", "or", "ne", "go",
    };

    /// <summary>
    /// Przybliżona domena nadrzędna (rejestrowalna). Aplikacja działa offline, więc zamiast pełnej
    /// Public Suffix List stosowana jest heurystyka: dwie ostatnie etykiety, a trzy gdy przedostatnia
    /// to typowy sufiks drugiego poziomu (np. "com.pl", "co.uk").
    /// </summary>
    public static string ParentDomain(string normalizedName)
    {
        var parts = normalizedName.Split('.');
        if (parts.Length <= 2) return normalizedName;
        int take = 2;
        if (parts[^1].Length == 2 && SecondLevelPublic.Contains(parts[^2]) && parts.Length >= 3) take = 3;
        return string.Join('.', parts, parts.Length - take, take);
    }
}
