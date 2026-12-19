using Dapper;
using Microsoft.Data.Sqlite;

namespace DnsMonitor.Data;

/// <summary>Wynik identyfikacji komputera pod danym adresem IP w danej chwili.</summary>
/// <param name="Name">Krótka nazwa komputera (bez domeny) lub null, gdy nic nie ustalono.</param>
/// <param name="Confirmed">true tylko wtedy, gdy co najmniej dwa niezależne źródła są zgodne (patrz IdentityDecider).</param>
/// <param name="Source">Opis źródeł, np. "AD+DNS-A", "PTR+A", "DHCP".</param>
/// <param name="LeaseStartMs">Początek dzierżawy DHCP, jeśli znany — pozwala bezpiecznie przypisać starsze zapytania.</param>
public sealed record IdentityResult(
    string? Name, bool Confirmed, string Source, string? Fqdn = null, string? Os = null, string? Dn = null, string? Mac = null, long? LeaseStartMs = null);

/// <summary>
/// Historia przypisań adresów IP do komputerów. Zasady:
///  • zapytanie jest przypisywane komputerowi tylko wtedy, gdy w chwili zdarzenia istniało potwierdzone przypisanie;
///  • zmiana właściciela adresu zamyka stare przypisanie na chwilę ostatniej pozytywnej weryfikacji, a zapytania
///    z „niepewnej” przerwy tracą przypisanie (stają się niezidentyfikowane);
///  • wstecz przypisywane jest najwyżej <c>backfillSeconds</c> (albo od początku dzierżawy DHCP, jeśli jest znany).
/// </summary>
public sealed class AssignmentStore(EventStore store, int backfillSeconds)
{
    private sealed class Current
    {
        public long Id { get; set; }
        public long? ComputerId { get; set; }
        public string? CandidateName { get; set; }
        public bool Confirmed { get; set; }
        public long ValidFrom { get; set; }
        public long LastVerified { get; set; }
    }

    /// <param name="result">null = w tej chwili nie udało się niczego ustalić.</param>
    /// <param name="staleAfterMs">Po jakim czasie bez pozytywnej weryfikacji potwierdzone przypisanie jest zamykane.</param>
    public void Apply(string ip, IdentityResult? result, long nowMs, long staleAfterMs)
    {
        long ipId = store.GetOrAddIp(ip);
        long? cacheSetComputer = null;
        long cacheValidFrom = 0;
        bool cacheClear = false;

        store.Write((conn, tx) =>
        {
            var cur = conn.QueryFirstOrDefault<Current>("""
                SELECT id AS Id, computer_id AS ComputerId, candidate_name AS CandidateName, confirmed AS Confirmed,
                       valid_from AS ValidFrom, last_verified AS LastVerified
                FROM ip_assignments WHERE ip_id = @ipId AND valid_to IS NULL ORDER BY valid_from DESC LIMIT 1
                """, new { ipId }, tx);

            if (result == null || string.IsNullOrWhiteSpace(result.Name))
            {
                if (cur != null && nowMs - cur.LastVerified > staleAfterMs)
                {
                    Close(conn, tx, cur, ipId);
                    cacheClear = true;
                }
                return;
            }

            if (result.Confirmed)
            {
                long computerId = UpsertComputer(conn, tx, result, nowMs);
                if (cur is { Confirmed: true } && cur.ComputerId == computerId)
                {
                    conn.Execute("UPDATE ip_assignments SET last_verified = @nowMs, source = @Source, mac = COALESCE(@Mac, mac) WHERE id = @Id",
                        new { nowMs, result.Source, result.Mac, cur.Id }, tx);
                    return;
                }

                long floor = 0;
                if (cur != null) floor = Close(conn, tx, cur, ipId);
                else
                {
                    floor = conn.ExecuteScalar<long?>("SELECT MAX(valid_to) FROM ip_assignments WHERE ip_id = @ipId", new { ipId }, tx) ?? 0;
                }

                long validFrom = result.LeaseStartMs is { } lease && lease <= nowMs ? lease : nowMs - backfillSeconds * 1000L;
                if (validFrom < floor) validFrom = floor;
                conn.Execute("""
                    INSERT INTO ip_assignments(ip_id, computer_id, candidate_name, confirmed, source, mac, valid_from, last_verified)
                    VALUES(@ipId, @computerId, @Name, 1, @Source, @Mac, @validFrom, @nowMs)
                    """, new { ipId, computerId, result.Name, result.Source, result.Mac, validFrom, nowMs }, tx);
                Reattribute(conn, tx, ipId, validFrom, long.MaxValue, 0, computerId);
                cacheSetComputer = computerId;
                cacheValidFrom = validFrom;
                return;
            }

            // Tożsamość niepotwierdzona: zapamiętujemy kandydata wyłącznie informacyjnie.
            if (cur is { Confirmed: false } && string.Equals(cur.CandidateName, result.Name, StringComparison.OrdinalIgnoreCase))
            {
                conn.Execute("UPDATE ip_assignments SET last_verified = @nowMs, source = @Source WHERE id = @Id", new { nowMs, result.Source, cur.Id }, tx);
                return;
            }
            if (cur != null)
            {
                Close(conn, tx, cur, ipId);
                cacheClear = true;
            }
            conn.Execute("""
                INSERT INTO ip_assignments(ip_id, computer_id, candidate_name, confirmed, source, mac, valid_from, last_verified)
                VALUES(@ipId, NULL, @Name, 0, @Source, @Mac, @nowMs, @nowMs)
                """, new { ipId, result.Name, result.Source, result.Mac, nowMs }, tx);
        });

        if (cacheSetComputer.HasValue) store.SetAssignment(ipId, cacheSetComputer.Value, cacheValidFrom);
        else if (cacheClear) store.ClearAssignment(ipId);
    }

    /// <summary>Zamyka przypisanie; zwraca chwilę zamknięcia. Zapytania po ostatniej weryfikacji tracą przypisanie.</summary>
    private static long Close(SqliteConnection conn, SqliteTransaction tx, Current cur, long ipId)
    {
        long end = Math.Max(cur.LastVerified, cur.ValidFrom);
        conn.Execute("UPDATE ip_assignments SET valid_to = @end WHERE id = @Id", new { end, cur.Id }, tx);
        if (cur.Confirmed && cur.ComputerId.HasValue)
            Reattribute(conn, tx, ipId, end + 1, long.MaxValue, cur.ComputerId.Value, 0);
        return end;
    }

    /// <summary>
    /// Zmienia przypisanie zdarzeń danego adresu IP w zakresie czasu [fromMs, toMs) z komputera
    /// <paramref name="oldComputer"/> na <paramref name="newComputer"/> (0 = brak) i koryguje agregaty godzinowe.
    /// </summary>
    private static void Reattribute(SqliteConnection conn, SqliteTransaction tx, long ipId, long fromMs, long toMs, long oldComputer, long newComputer)
    {
        string oldCond = oldComputer == 0 ? "computer_id IS NULL" : "computer_id = @oldComputer";
        var groups = conn.Query<(long Hour, long Total, long Errors)>($"""
            SELECT ts / 3600000, COUNT(*), SUM(CASE WHEN rcode > 0 THEN 1 ELSE 0 END)
            FROM dns_events WHERE client_id = @ipId AND ts >= @fromMs AND ts < @toMs AND {oldCond} GROUP BY ts / 3600000
            """, new { ipId, fromMs, toMs, oldComputer }, tx).AsList();
        if (groups.Count == 0) return;

        conn.Execute($"UPDATE dns_events SET computer_id = @nc WHERE client_id = @ipId AND ts >= @fromMs AND ts < @toMs AND {oldCond}",
            new { ipId, fromMs, toMs, oldComputer, nc = newComputer == 0 ? (long?)null : newComputer }, tx);

        foreach (var g in groups)
        {
            conn.Execute("""
                UPDATE stats_hour_client SET total = total - @Total, errors = errors - @Errors
                WHERE hour = @Hour AND ip_id = @ipId AND computer_id = @oldComputer
                """, new { g.Total, g.Errors, g.Hour, ipId, oldComputer }, tx);
            conn.Execute("""
                INSERT INTO stats_hour_client(hour, ip_id, computer_id, total, errors) VALUES(@Hour, @ipId, @newComputer, @Total, @Errors)
                ON CONFLICT(hour, ip_id, computer_id) DO UPDATE SET total = total + excluded.total, errors = errors + excluded.errors
                """, new { g.Hour, ipId, newComputer, g.Total, g.Errors }, tx);
        }
        conn.Execute("DELETE FROM stats_hour_client WHERE ip_id = @ipId AND total <= 0", new { ipId }, tx);
    }

    private static long UpsertComputer(SqliteConnection conn, SqliteTransaction tx, IdentityResult r, long nowMs)
    {
        long? id = conn.ExecuteScalar<long?>("SELECT id FROM computers WHERE name = @Name", new { r.Name }, tx);
        if (id.HasValue)
        {
            conn.Execute("""
                UPDATE computers SET last_seen = @nowMs, fqdn = COALESCE(@Fqdn, fqdn), os = COALESCE(@Os, os), dn = COALESCE(@Dn, dn)
                WHERE id = @id
                """, new { nowMs, r.Fqdn, r.Os, r.Dn, id }, tx);
            return id.Value;
        }
        return conn.ExecuteScalar<long>("""
            INSERT INTO computers(name, fqdn, os, dn, source, first_seen, last_seen) VALUES(@Name, @Fqdn, @Os, @Dn, @Source, @nowMs, @nowMs);
            SELECT last_insert_rowid();
            """, new { r.Name, r.Fqdn, r.Os, r.Dn, r.Source, nowMs }, tx);
    }

    /// <summary>Adresy IP klientów aktywnych od <paramref name="sinceMs"/> wraz z czasem ostatniej weryfikacji.</summary>
    public List<(string Ip, long? LastVerified)> ActiveClientIps(long sinceMs) =>
        store.Write((conn, tx) => conn.Query<(string, long?)>("""
            SELECT i.ip, (SELECT MAX(a.last_verified) FROM ip_assignments a WHERE a.ip_id = i.id AND a.valid_to IS NULL)
            FROM (SELECT DISTINCT ip_id FROM stats_hour_client WHERE hour >= @h) s JOIN ips i ON i.id = s.ip_id
            """, new { h = sinceMs / 3_600_000 }, tx).AsList());
}
