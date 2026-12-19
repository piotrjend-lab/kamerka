using Dapper;
using Microsoft.Data.Sqlite;

namespace DnsMonitor.Data;

// ---------- Kolektory ----------

public sealed class CollectorInfo
{
    public long Id { get; set; }
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Thumbprint { get; set; } = "";
    public long Created { get; set; }
    public bool Revoked { get; set; }
    public long? LastSeen { get; set; }
    public string? Host { get; set; }
    public string? Version { get; set; }
    public string? RemoteIp { get; set; }
    public long? SpoolBytes { get; set; }
    public long? SpoolPending { get; set; }
    public long? EtwLost { get; set; }
}

public sealed class DataLossRow
{
    public long Id { get; set; }
    public string Collector { get; set; } = "";
    public long Count { get; set; }
    public long FromTs { get; set; }
    public long ToTs { get; set; }
    public string Reason { get; set; } = "";
    public long Received { get; set; }
}

public sealed class AuditRow
{
    public long Id { get; set; }
    public long Ts { get; set; }
    public string User { get; set; } = "";
    public string Action { get; set; } = "";
    public string Details { get; set; } = "";
}

public sealed class AlertRow
{
    public long Id { get; set; }
    public long Created { get; set; }
    public long Updated { get; set; }
    public long WindowFrom { get; set; }
    public long WindowTo { get; set; }
    public string ClientIp { get; set; } = "";
    public string? Computer { get; set; }
    public int Severity { get; set; }
    public string Title { get; set; } = "";
    /// <summary>JSON: lista przesłanek (reguła, opis, wartość, próg, przykłady).</summary>
    public string Reasons { get; set; } = "[]";
    public bool Acknowledged { get; set; }
    public string? AckBy { get; set; }
    public long? AckAt { get; set; }
}

public sealed class ComputerRow
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string? Fqdn { get; set; }
    public string? Os { get; set; }
    public string Source { get; set; } = "";
    public long FirstSeen { get; set; }
    public long LastSeen { get; set; }
    public string? CurrentIps { get; set; }
}

public sealed class AssignmentRow
{
    public long Id { get; set; }
    public string Ip { get; set; } = "";
    public string? Computer { get; set; }
    public string? CandidateName { get; set; }
    public bool Confirmed { get; set; }
    public string Source { get; set; } = "";
    public string? Mac { get; set; }
    public long ValidFrom { get; set; }
    public long LastVerified { get; set; }
    public long? ValidTo { get; set; }
}

/// <summary>Odczyty danych administracyjnych (kolektory, alerty, audyt, komputery) dla interfejsu.</summary>
public sealed class AdminQuery(string databasePath)
{
    private const string CollectorCols = """
        id AS Id, guid AS Guid, name AS Name, thumbprint AS Thumbprint, created AS Created, revoked AS Revoked,
        last_seen AS LastSeen, host AS Host, version AS Version, remote_ip AS RemoteIp,
        spool_bytes AS SpoolBytes, spool_pending AS SpoolPending, etw_lost AS EtwLost
        """;

    public List<CollectorInfo> Collectors()
    {
        using var conn = Database.OpenRead(databasePath);
        return conn.Query<CollectorInfo>($"SELECT {CollectorCols} FROM collectors ORDER BY name").AsList();
    }

    public List<DataLossRow> DataLoss(int limit = 200)
    {
        using var conn = Database.OpenRead(databasePath);
        return conn.Query<DataLossRow>("""
            SELECT l.id AS Id, c.name AS Collector, l.count AS Count, l.from_ts AS FromTs, l.to_ts AS ToTs,
                   l.reason AS Reason, l.received AS Received
            FROM data_loss l JOIN collectors c ON c.id = l.collector ORDER BY l.received DESC LIMIT @limit
            """, new { limit }).AsList();
    }

    public List<AuditRow> Audit(int limit = 500)
    {
        using var conn = Database.OpenRead(databasePath);
        return conn.Query<AuditRow>(
            "SELECT id AS Id, ts AS Ts, user AS User, action AS Action, details AS Details FROM audit_log ORDER BY id DESC LIMIT @limit",
            new { limit }).AsList();
    }

    public List<AlertRow> Alerts(long fromMs, bool includeAcknowledged, int limit = 500)
    {
        using var conn = Database.OpenRead(databasePath);
        return conn.Query<AlertRow>($"""
            SELECT id AS Id, created AS Created, updated AS Updated, window_from AS WindowFrom, window_to AS WindowTo,
                   client_ip AS ClientIp, computer AS Computer, severity AS Severity, title AS Title, reasons AS Reasons,
                   acknowledged AS Acknowledged, ack_by AS AckBy, ack_at AS AckAt
            FROM alerts WHERE updated >= @fromMs {(includeAcknowledged ? "" : "AND acknowledged = 0")}
            ORDER BY updated DESC LIMIT @limit
            """, new { fromMs, limit }).AsList();
    }

    public long OpenAlertCount()
    {
        using var conn = Database.OpenRead(databasePath);
        return conn.ExecuteScalar<long>("SELECT COUNT(*) FROM alerts WHERE acknowledged = 0");
    }

    public List<ComputerRow> Computers()
    {
        using var conn = Database.OpenRead(databasePath);
        return conn.Query<ComputerRow>("""
            SELECT c.id AS Id, c.name AS Name, c.fqdn AS Fqdn, c.os AS Os, c.source AS Source,
                   c.first_seen AS FirstSeen, c.last_seen AS LastSeen,
                   (SELECT group_concat(i.ip, ', ') FROM ip_assignments a JOIN ips i ON i.id = a.ip_id
                     WHERE a.computer_id = c.id AND a.valid_to IS NULL AND a.confirmed = 1) AS CurrentIps
            FROM computers c ORDER BY c.name
            """).AsList();
    }

    /// <summary>Historia przypisań adresów IP; filtr po fragmencie nazwy komputera lub adresu IP.</summary>
    public List<AssignmentRow> Assignments(string? search, int limit = 1000)
    {
        using var conn = Database.OpenRead(databasePath);
        string where = "";
        object args = new { limit };
        if (!string.IsNullOrWhiteSpace(search))
        {
            where = "WHERE i.ip LIKE @p ESCAPE '\\' OR c.name LIKE @p ESCAPE '\\' OR a.candidate_name LIKE @p ESCAPE '\\'";
            args = new { limit, p = EventQuery.ToLike(search, contains: true) };
        }
        return conn.Query<AssignmentRow>($"""
            SELECT a.id AS Id, i.ip AS Ip, c.name AS Computer, a.candidate_name AS CandidateName, a.confirmed AS Confirmed,
                   a.source AS Source, a.mac AS Mac, a.valid_from AS ValidFrom, a.last_verified AS LastVerified, a.valid_to AS ValidTo
            FROM ip_assignments a JOIN ips i ON i.id = a.ip_id LEFT JOIN computers c ON c.id = a.computer_id
            {where} ORDER BY a.valid_from DESC LIMIT @limit
            """, args).AsList();
    }

    public long EventCount()
    {
        using var conn = Database.OpenRead(databasePath);
        return conn.ExecuteScalar<long?>("SELECT SUM(total) FROM stats_minute") ?? 0;
    }

    public (long? Oldest, long? Newest) EventTimeRange()
    {
        using var conn = Database.OpenRead(databasePath);
        return conn.QuerySingle<(long?, long?)>("SELECT MIN(minute) * 60000, MAX(minute) * 60000 FROM stats_minute");
    }
}

/// <summary>Modyfikacje danych administracyjnych — zawsze przez wspólną blokadę zapisu.</summary>
public sealed class AdminStore(EventStore store)
{
    public void Audit(string user, string action, string details, long nowMs) =>
        store.Write((conn, tx) => conn.Execute(
            "INSERT INTO audit_log(ts, user, action, details) VALUES(@nowMs, @user, @action, @details)",
            new { nowMs, user, action, details }, tx));

    public long RegisterCollector(Guid guid, string name, string thumbprint, long nowMs) =>
        store.Write((conn, tx) => conn.ExecuteScalar<long>("""
            INSERT INTO collectors(guid, name, thumbprint, created) VALUES(@g, @name, @thumbprint, @nowMs);
            SELECT last_insert_rowid();
            """, new { g = guid.ToString("D"), name, thumbprint, nowMs }, tx));

    public bool RevokeCollector(long id) =>
        store.Write((conn, tx) => conn.Execute("UPDATE collectors SET revoked = 1 WHERE id = @id", new { id }, tx)) > 0;

    /// <summary>Zwraca kolektory dopuszczone do połączenia: odcisk certyfikatu → identyfikator.</summary>
    public Dictionary<string, (long Id, Guid Guid)> ActiveCollectors() =>
        store.Write((conn, tx) => conn.Query<(long Id, string Guid, string Thumbprint)>(
                "SELECT id, guid, thumbprint FROM collectors WHERE revoked = 0", transaction: tx)
            .ToDictionary(r => r.Thumbprint, r => (r.Id, System.Guid.Parse(r.Guid)), StringComparer.OrdinalIgnoreCase));

    public bool AcknowledgeAlert(long id, string user, long nowMs) =>
        store.Write((conn, tx) => conn.Execute(
            "UPDATE alerts SET acknowledged = 1, ack_by = @user, ack_at = @nowMs WHERE id = @id AND acknowledged = 0",
            new { id, user, nowMs }, tx)) > 0;

    /// <summary>
    /// Zapisuje alert. Jeżeli dla tego samego klienta istnieje niepotwierdzony alert zaktualizowany
    /// w okresie wyciszenia, jest on aktualizowany zamiast tworzenia kolejnego.
    /// </summary>
    public long UpsertAlert(AlertRow alert, long cooldownMs) =>
        store.Write((conn, tx) =>
        {
            long? existing = conn.ExecuteScalar<long?>("""
                SELECT id FROM alerts WHERE client_ip = @ClientIp AND acknowledged = 0 AND updated >= @since
                ORDER BY updated DESC LIMIT 1
                """, new { alert.ClientIp, since = alert.Updated - cooldownMs }, tx);
            if (existing.HasValue)
            {
                conn.Execute("""
                    UPDATE alerts SET updated = @Updated, window_to = @WindowTo, computer = @Computer,
                        severity = MAX(severity, @Severity), title = @Title, reasons = @Reasons WHERE id = @id
                    """, new { alert.Updated, alert.WindowTo, alert.Computer, alert.Severity, alert.Title, alert.Reasons, id = existing.Value }, tx);
                return existing.Value;
            }
            return conn.ExecuteScalar<long>("""
                INSERT INTO alerts(created, updated, window_from, window_to, client_ip, computer, severity, title, reasons)
                VALUES(@Created, @Updated, @WindowFrom, @WindowTo, @ClientIp, @Computer, @Severity, @Title, @Reasons);
                SELECT last_insert_rowid();
                """, alert, tx);
        });
}
