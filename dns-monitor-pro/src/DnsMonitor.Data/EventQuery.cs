using System.Globalization;
using System.Text;
using Dapper;
using DnsMonitor.Shared;
using Microsoft.Data.Sqlite;

namespace DnsMonitor.Data;

public sealed class EventFilter
{
    public long FromMs { get; set; }
    public long ToMs { get; set; } = long.MaxValue;
    /// <summary>Dokładny adres IP albo jego początek (np. "192.168.10."); "*" działa jak wieloznacznik.</summary>
    public string? ClientIp { get; set; }
    /// <summary>Fragment nazwy komputera.</summary>
    public string? Computer { get; set; }
    /// <summary>Fragment nazwy domeny; "*" działa jak wieloznacznik.</summary>
    public string? Domain { get; set; }
    public int? QType { get; set; }
    /// <summary>null = wszystkie, "ok" = NOERROR, "error" = kod błędu, "unknown" = brak danych o odpowiedzi.</summary>
    public string? Status { get; set; }
    /// <summary>Wyszukiwanie swobodne: dopasowuje domenę, adres IP lub nazwę komputera.</summary>
    public string? Search { get; set; }
    public bool OnlyUnidentified { get; set; }

    public EventFilter Clone() => (EventFilter)MemberwiseClone();
}

public sealed class EventRow
{
    public const string UnknownComputer = "Nieznany komputer / identyfikacja niepotwierdzona";

    public long Id { get; set; }
    public long TimestampMs { get; set; }
    public string ClientIp { get; set; } = "";
    public string? Computer { get; set; }
    public string Domain { get; set; } = "";
    public int QType { get; set; }
    public int RCode { get; set; }
    public int Flags { get; set; }
    public string ServerIp { get; set; } = "";

    public DateTime LocalTime => DateTimeOffset.FromUnixTimeMilliseconds(TimestampMs).LocalDateTime;
    public string TimeText => LocalTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
    public string ComputerText => string.IsNullOrEmpty(Computer) ? UnknownComputer : Computer;
    public bool IsIdentified => !string.IsNullOrEmpty(Computer);
    public string TypeText => DnsNames.TypeName(QType);
    public string StatusText => DnsNames.StatusText(RCode, (DnsEventFlags)Flags);
    public bool IsError => RCode > 0;
}

/// <summary>Kursor stronicowania (keyset): ostatni wiersz poprzedniej strony.</summary>
public readonly record struct PageCursor(long TimestampMs, long Id);

public sealed class EventPage
{
    public List<EventRow> Rows { get; init; } = new();
    public bool HasMore { get; init; }
    public PageCursor? Next { get; init; }
}

/// <summary>Zapytania o historię zdarzeń: filtrowanie, stronicowanie i eksport.</summary>
public sealed class EventQuery(string databasePath)
{
    private const string SelectSql = """
        SELECT e.id AS Id, e.ts AS TimestampMs, ci.ip AS ClientIp, c.name AS Computer, d.name AS Domain,
               e.qtype AS QType, e.rcode AS RCode, e.flags AS Flags, si.ip AS ServerIp
        FROM dns_events e
        JOIN ips ci ON ci.id = e.client_id
        JOIN domains d ON d.id = e.domain_id
        JOIN ips si ON si.id = e.server_id
        LEFT JOIN computers c ON c.id = e.computer_id
        """;

    public static string ToLike(string text, bool contains)
    {
        var sb = new StringBuilder();
        foreach (char ch in text.Trim())
        {
            switch (ch)
            {
                case '%': case '_': case '\\': sb.Append('\\').Append(ch); break;
                case '*': sb.Append('%'); break;
                default: sb.Append(ch); break;
            }
        }
        var s = sb.ToString();
        return contains ? "%" + s + "%" : s + "%";
    }

    /// <summary>
    /// Buduje klauzulę WHERE. Filtry tekstowe są najpierw rozwiązywane na identyfikatory w małych tabelach
    /// słownikowych (tabele tymczasowe), dzięki czemu główne zapytanie korzysta z indeksów (kolumna, ts).
    /// </summary>
    private static string BuildWhere(SqliteConnection conn, EventFilter f, DynamicParameters p)
    {
        var where = new List<string> { "e.ts >= @from", "e.ts < @to" };
        p.Add("from", f.FromMs);
        p.Add("to", f.ToMs);

        if (!string.IsNullOrWhiteSpace(f.ClientIp))
        {
            var ip = f.ClientIp.Trim();
            bool exact = System.Net.IPAddress.TryParse(ip, out _) && !ip.Contains('*') && ip.Count(c => c == '.') is 3 or 0;
            FillTemp(conn, "f_ips", exact ? "SELECT id FROM ips WHERE ip = @v" : "SELECT id FROM ips WHERE ip LIKE @v ESCAPE '\\'",
                exact ? ip : ToLike(ip, contains: false));
            where.Add("e.client_id IN (SELECT id FROM temp.f_ips)");
        }
        if (!string.IsNullOrWhiteSpace(f.Domain))
        {
            FillTemp(conn, "f_domains", "SELECT id FROM domains WHERE name LIKE @v ESCAPE '\\'", ToLike(f.Domain.ToLowerInvariant(), contains: true));
            where.Add("e.domain_id IN (SELECT id FROM temp.f_domains)");
        }
        if (!string.IsNullOrWhiteSpace(f.Computer))
        {
            FillTemp(conn, "f_computers", "SELECT id FROM computers WHERE name LIKE @v ESCAPE '\\' OR fqdn LIKE @v ESCAPE '\\'", ToLike(f.Computer, contains: true));
            where.Add("e.computer_id IN (SELECT id FROM temp.f_computers)");
        }
        if (!string.IsNullOrWhiteSpace(f.Search))
        {
            var like = ToLike(f.Search.ToLowerInvariant(), contains: true);
            FillTemp(conn, "s_domains", "SELECT id FROM domains WHERE name LIKE @v ESCAPE '\\'", like);
            FillTemp(conn, "s_ips", "SELECT id FROM ips WHERE ip LIKE @v ESCAPE '\\'", like);
            FillTemp(conn, "s_computers", "SELECT id FROM computers WHERE name LIKE @v ESCAPE '\\' OR fqdn LIKE @v ESCAPE '\\'", like);
            where.Add("(e.domain_id IN (SELECT id FROM temp.s_domains) OR e.client_id IN (SELECT id FROM temp.s_ips) OR e.computer_id IN (SELECT id FROM temp.s_computers))");
        }
        if (f.QType.HasValue)
        {
            where.Add("e.qtype = @qtype");
            p.Add("qtype", f.QType.Value);
        }
        switch (f.Status)
        {
            case "ok": where.Add("e.rcode = 0"); break;
            case "error": where.Add("e.rcode > 0"); break;
            case "unknown": where.Add("e.rcode < 0"); break;
        }
        if (f.OnlyUnidentified) where.Add("e.computer_id IS NULL");
        return string.Join(" AND ", where);
    }

    private static void FillTemp(SqliteConnection conn, string table, string selectSql, string value)
    {
        conn.Execute($"CREATE TEMP TABLE IF NOT EXISTS {table}(id INTEGER PRIMARY KEY); DELETE FROM temp.{table};");
        conn.Execute($"INSERT OR IGNORE INTO temp.{table}(id) {selectSql}", new { v = value });
    }

    public EventPage Search(EventFilter filter, int pageSize, PageCursor? after = null, CancellationToken ct = default)
    {
        using var conn = Database.OpenRead(databasePath);
        var p = new DynamicParameters();
        var where = BuildWhere(conn, filter, p);
        if (after.HasValue)
        {
            where += " AND (e.ts < @cts OR (e.ts = @cts AND e.id < @cid))";
            p.Add("cts", after.Value.TimestampMs);
            p.Add("cid", after.Value.Id);
        }
        p.Add("n", pageSize + 1);
        var sql = $"{SelectSql} WHERE {where} ORDER BY e.ts DESC, e.id DESC LIMIT @n";
        var rows = conn.Query<EventRow>(new CommandDefinition(sql, p, commandTimeout: 120, cancellationToken: ct)).AsList();
        bool more = rows.Count > pageSize;
        if (more) rows.RemoveAt(rows.Count - 1);
        return new EventPage
        {
            Rows = rows,
            HasMore = more,
            Next = rows.Count > 0 ? new PageCursor(rows[^1].TimestampMs, rows[^1].Id) : null,
        };
    }

    /// <summary>Liczy pasujące wiersze, najwyżej do <paramref name="cap"/> (wynik równy cap oznacza „co najmniej tyle”).</summary>
    public long Count(EventFilter filter, long cap = 1_000_000, CancellationToken ct = default)
    {
        using var conn = Database.OpenRead(databasePath);
        var p = new DynamicParameters();
        var where = BuildWhere(conn, filter, p);
        p.Add("cap", cap);
        return conn.ExecuteScalar<long>(new CommandDefinition(
            $"SELECT COUNT(*) FROM (SELECT 1 FROM dns_events e WHERE {where} LIMIT @cap)", p, commandTimeout: 300, cancellationToken: ct));
    }

    /// <summary>Wiersze nowsze niż podany identyfikator — do podglądu na żywo (rosnąco).</summary>
    public List<EventRow> ReadAfter(long afterId, int limit)
    {
        using var conn = Database.OpenRead(databasePath);
        return conn.Query<EventRow>($"{SelectSql} WHERE e.id > @afterId ORDER BY e.id LIMIT @limit", new { afterId, limit }).AsList();
    }

    public long MaxEventId()
    {
        using var conn = Database.OpenRead(databasePath);
        return conn.ExecuteScalar<long?>("SELECT MAX(id) FROM dns_events") ?? 0;
    }

    /// <summary>
    /// Eksport do CSV (UTF-8 z BOM, separator ";" — zgodny z polskim Excelem). Wiersze są strumieniowane,
    /// więc eksport milionów rekordów nie obciąża pamięci.
    /// </summary>
    public long ExportCsv(EventFilter filter, string filePath, long maxRows = long.MaxValue, Action<long>? progress = null, CancellationToken ct = default)
    {
        using var conn = Database.OpenRead(databasePath);
        var p = new DynamicParameters();
        var where = BuildWhere(conn, filter, p);
        var sql = $"{SelectSql} WHERE {where} ORDER BY e.ts DESC, e.id DESC";
        long n = 0;
        var tmp = filePath + ".part";
        try
        {
            using (var writer = new StreamWriter(tmp, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 1 << 16))
            {
                writer.WriteLine("Data i godzina;Komputer;IP klienta;Domena;Typ;Status;Serwer DNS");
                foreach (var row in conn.Query<EventRow>(new CommandDefinition(sql, p, commandTimeout: 3600, flags: CommandFlags.None, cancellationToken: ct)))
                {
                    ct.ThrowIfCancellationRequested();
                    writer.Write(row.TimeText); writer.Write(';');
                    writer.Write(Csv(row.ComputerText)); writer.Write(';');
                    writer.Write(Csv(row.ClientIp)); writer.Write(';');
                    writer.Write(Csv(row.Domain)); writer.Write(';');
                    writer.Write(Csv(row.TypeText)); writer.Write(';');
                    writer.Write(Csv(row.StatusText)); writer.Write(';');
                    writer.WriteLine(Csv(row.ServerIp));
                    n++;
                    if (n % 10_000 == 0) progress?.Invoke(n);
                    if (n >= maxRows) break;
                }
            }
            File.Move(tmp, filePath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* plik tymczasowy może nie istnieć */ }
            throw;
        }
        progress?.Invoke(n);
        return n;
    }

    /// <summary>Cytowanie pola CSV oraz neutralizacja formuł arkusza kalkulacyjnego (CSV injection).</summary>
    public static string Csv(string? value)
    {
        value ??= "";
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        if (value.IndexOfAny(new[] { ';', '"', '\n', '\r' }) >= 0)
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }
}
