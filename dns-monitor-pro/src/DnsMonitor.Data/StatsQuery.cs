using Dapper;

namespace DnsMonitor.Data;

public sealed class TimePoint
{
    public TimePoint() { }
    public TimePoint(long timestampMs, long total, long errors)
    {
        TimestampMs = timestampMs;
        Total = total;
        Errors = errors;
    }

    public long TimestampMs { get; set; }
    public long Total { get; set; }
    public long Errors { get; set; }
    public DateTime LocalTime => DateTimeOffset.FromUnixTimeMilliseconds(TimestampMs).LocalDateTime;
}

public sealed class TopItem
{
    public string Name { get; set; } = "";
    public string? Detail { get; set; }
    public long Total { get; set; }
    public long Errors { get; set; }
}

public sealed class SummaryStats
{
    public long Total { get; set; }
    public long Errors { get; set; }
    public long UniqueDomains { get; set; }
    public long ActiveClients { get; set; }
    /// <summary>true, gdy wartości pochodzą z agregatów godzinowych/dziennych (zakres zaokrąglony).</summary>
    public bool Approximate { get; set; }
}

/// <summary>
/// Statystyki. Krótkie zakresy liczone są z surowych zdarzeń (dokładnie), długie — z agregatów
/// minutowych/godzinowych/dziennych utrzymywanych przy zapisie (bez skanowania milionów wierszy).
/// </summary>
public sealed class StatsQuery(string databasePath)
{
    /// <summary>Zakresy do tej długości liczone są z surowych zdarzeń.</summary>
    public const long RawRangeLimitMs = 6 * 3_600_000L;
    /// <summary>Zakresy do tej długości liczą domeny z surowych zdarzeń (agregat domen jest dzienny).</summary>
    public const long RawDomainRangeLimitMs = 26 * 3_600_000L;

    /// <summary>Szereg czasowy. bucketMs: 1000 (sekundy, z surowych zdarzeń) albo wielokrotność 60000.</summary>
    public List<TimePoint> Timeline(long fromMs, long toMs, long bucketMs)
    {
        using var conn = Database.OpenRead(databasePath);
        List<TimePoint> rows;
        if (bucketMs < 60_000)
        {
            rows = conn.Query<TimePoint>("""
                SELECT (ts / @b) * @b AS TimestampMs, COUNT(*) AS Total, SUM(CASE WHEN rcode > 0 THEN 1 ELSE 0 END) AS Errors
                FROM dns_events WHERE ts >= @fromMs AND ts < @toMs GROUP BY ts / @b ORDER BY 1
                """, new { fromMs, toMs, b = bucketMs }).AsList();
        }
        else
        {
            long bm = bucketMs / 60_000;
            rows = conn.Query<TimePoint>("""
                SELECT (minute / @bm) * @bm * 60000 AS TimestampMs, SUM(total) AS Total, SUM(errors) AS Errors
                FROM stats_minute WHERE minute >= @fromMin AND minute < @toMin GROUP BY minute / @bm ORDER BY 1
                """, new { bm, fromMin = fromMs / 60_000, toMin = CeilDiv(toMs, 60_000) }).AsList();
        }
        return FillGaps(rows, fromMs, toMs, bucketMs);
    }

    private static long CeilDiv(long a, long b) => a == long.MaxValue ? a / b : (a + b - 1) / b;

    private static List<TimePoint> FillGaps(List<TimePoint> rows, long fromMs, long toMs, long bucketMs)
    {
        long start = fromMs / bucketMs * bucketMs;
        long count = (toMs - start + bucketMs - 1) / bucketMs;
        if (count <= 0 || count > 200_000) return rows;
        var map = rows.ToDictionary(r => r.TimestampMs);
        var result = new List<TimePoint>((int)count);
        for (long t = start; t < toMs; t += bucketMs)
            result.Add(map.TryGetValue(t, out var p) ? p : new TimePoint(t, 0, 0));
        return result;
    }

    public SummaryStats Summary(long fromMs, long toMs)
    {
        using var conn = Database.OpenRead(databasePath);
        var s = new SummaryStats();
        if (toMs - fromMs <= RawRangeLimitMs)
        {
            var r = conn.QuerySingle<(long Total, long? Errors, long Domains, long Clients)>("""
                SELECT COUNT(*), SUM(CASE WHEN rcode > 0 THEN 1 ELSE 0 END), COUNT(DISTINCT domain_id), COUNT(DISTINCT client_id)
                FROM dns_events WHERE ts >= @fromMs AND ts < @toMs
                """, new { fromMs, toMs });
            s.Total = r.Total; s.Errors = r.Errors ?? 0; s.UniqueDomains = r.Domains; s.ActiveClients = r.Clients;
            return s;
        }
        var m = conn.QuerySingle<(long? Total, long? Errors)>(
            "SELECT SUM(total), SUM(errors) FROM stats_minute WHERE minute >= @a AND minute < @b",
            new { a = fromMs / 60_000, b = CeilDiv(toMs, 60_000) });
        s.Total = m.Total ?? 0;
        s.Errors = m.Errors ?? 0;
        s.ActiveClients = conn.ExecuteScalar<long>(
            "SELECT COUNT(DISTINCT ip_id) FROM stats_hour_client WHERE hour >= @a AND hour < @b",
            new { a = fromMs / 3_600_000, b = CeilDiv(toMs, 3_600_000) });
        if (toMs - fromMs <= RawDomainRangeLimitMs)
        {
            s.UniqueDomains = conn.ExecuteScalar<long>(
                "SELECT COUNT(DISTINCT domain_id) FROM dns_events WHERE ts >= @fromMs AND ts < @toMs", new { fromMs, toMs });
        }
        else
        {
            s.UniqueDomains = conn.ExecuteScalar<long>(
                "SELECT COUNT(DISTINCT domain_id) FROM stats_day_domain WHERE day >= @a AND day < @b",
                new { a = fromMs / 86_400_000, b = CeilDiv(toMs, 86_400_000) });
            s.Approximate = true;
        }
        return s;
    }

    /// <summary>
    /// Najaktywniejsze komputery. Zapytania bez potwierdzonej tożsamości są grupowane według adresu IP
    /// i opisywane jako niezidentyfikowane — nie są doliczane do żadnego komputera.
    /// </summary>
    public List<TopItem> TopClients(long fromMs, long toMs, int limit = 20)
    {
        using var conn = Database.OpenRead(databasePath);
        if (toMs - fromMs <= RawRangeLimitMs)
        {
            return conn.Query<TopItem>("""
                SELECT COALESCE(c.name, i.ip) AS Name,
                       CASE WHEN c.name IS NULL THEN 'niezidentyfikowany' ELSE group_concat(DISTINCT i.ip) END AS Detail,
                       SUM(x.n) AS Total, SUM(x.err) AS Errors
                FROM (SELECT client_id, computer_id, COUNT(*) AS n, SUM(CASE WHEN rcode > 0 THEN 1 ELSE 0 END) AS err
                      FROM dns_events WHERE ts >= @fromMs AND ts < @toMs GROUP BY client_id, computer_id) x
                JOIN ips i ON i.id = x.client_id
                LEFT JOIN computers c ON c.id = x.computer_id
                GROUP BY COALESCE('c' || c.id, 'i' || i.id)
                ORDER BY Total DESC LIMIT @limit
                """, new { fromMs, toMs, limit }).AsList();
        }
        return conn.Query<TopItem>("""
            SELECT COALESCE(c.name, i.ip) AS Name,
                   CASE WHEN c.name IS NULL THEN 'niezidentyfikowany' ELSE group_concat(DISTINCT i.ip) END AS Detail,
                   SUM(s.total) AS Total, SUM(s.errors) AS Errors
            FROM stats_hour_client s
            JOIN ips i ON i.id = s.ip_id
            LEFT JOIN computers c ON c.id = s.computer_id
            WHERE s.hour >= @a AND s.hour < @b
            GROUP BY COALESCE('c' || c.id, 'i' || i.id)
            ORDER BY Total DESC LIMIT @limit
            """, new { a = fromMs / 3_600_000, b = CeilDiv(toMs, 3_600_000), limit }).AsList();
    }

    public List<TopItem> TopDomains(long fromMs, long toMs, int limit = 20)
    {
        using var conn = Database.OpenRead(databasePath);
        if (toMs - fromMs <= RawDomainRangeLimitMs)
        {
            return conn.Query<TopItem>("""
                SELECT d.name AS Name, NULL AS Detail, x.n AS Total, x.err AS Errors
                FROM (SELECT domain_id, COUNT(*) AS n, SUM(CASE WHEN rcode > 0 THEN 1 ELSE 0 END) AS err
                      FROM dns_events WHERE ts >= @fromMs AND ts < @toMs GROUP BY domain_id ORDER BY n DESC LIMIT @limit) x
                JOIN domains d ON d.id = x.domain_id ORDER BY x.n DESC
                """, new { fromMs, toMs, limit }).AsList();
        }
        return conn.Query<TopItem>("""
            SELECT d.name AS Name, NULL AS Detail, x.n AS Total, 0 AS Errors
            FROM (SELECT domain_id, SUM(total) AS n FROM stats_day_domain WHERE day >= @a AND day < @b
                  GROUP BY domain_id ORDER BY n DESC LIMIT @limit) x
            JOIN domains d ON d.id = x.domain_id ORDER BY x.n DESC
            """, new { a = fromMs / 86_400_000, b = CeilDiv(toMs, 86_400_000), limit }).AsList();
    }

    /// <summary>Aktywność jednego komputera (po nazwie) albo adresu IP w czasie.</summary>
    public List<TimePoint> ClientActivity(string computerOrIp, long fromMs, long toMs, long bucketMs)
    {
        using var conn = Database.OpenRead(databasePath);
        long? computerId = conn.ExecuteScalar<long?>("SELECT id FROM computers WHERE name = @n", new { n = computerOrIp });
        long? ipId = computerId == null ? conn.ExecuteScalar<long?>("SELECT id FROM ips WHERE ip = @n", new { n = computerOrIp }) : null;
        if (computerId == null && ipId == null) return FillGaps(new List<TimePoint>(), fromMs, toMs, bucketMs);

        List<TimePoint> rows;
        if (bucketMs < 3_600_000)
        {
            string cond = computerId != null ? "computer_id = @id" : "client_id = @id";
            rows = conn.Query<TimePoint>($"""
                SELECT (ts / @b) * @b AS TimestampMs, COUNT(*) AS Total, SUM(CASE WHEN rcode > 0 THEN 1 ELSE 0 END) AS Errors
                FROM dns_events WHERE {cond} AND ts >= @fromMs AND ts < @toMs GROUP BY ts / @b ORDER BY 1
                """, new { id = computerId ?? ipId, fromMs, toMs, b = bucketMs }).AsList();
        }
        else
        {
            string cond = computerId != null ? "computer_id = @id" : "ip_id = @id";
            long bh = bucketMs / 3_600_000;
            rows = conn.Query<TimePoint>($"""
                SELECT (hour / @bh) * @bh * 3600000 AS TimestampMs, SUM(total) AS Total, SUM(errors) AS Errors
                FROM stats_hour_client WHERE {cond} AND hour >= @a AND hour < @b GROUP BY hour / @bh ORDER BY 1
                """, new { id = computerId ?? ipId, bh, a = fromMs / 3_600_000, b = CeilDiv(toMs, 3_600_000) }).AsList();
        }
        return FillGaps(rows, fromMs, toMs, bucketMs);
    }

    /// <summary>Lista nazw do wyboru w interfejsie: zidentyfikowane komputery oraz adresy IP widziane w zakresie.</summary>
    public List<string> KnownClients(long fromMs, long toMs)
    {
        using var conn = Database.OpenRead(databasePath);
        return conn.Query<string>("""
            SELECT DISTINCT COALESCE(c.name, i.ip) FROM stats_hour_client s
            JOIN ips i ON i.id = s.ip_id LEFT JOIN computers c ON c.id = s.computer_id
            WHERE s.hour >= @a AND s.hour < @b ORDER BY 1
            """, new { a = fromMs / 3_600_000, b = CeilDiv(toMs, 3_600_000) }).AsList();
    }
}
