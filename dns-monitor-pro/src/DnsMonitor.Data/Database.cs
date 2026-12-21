using Microsoft.Data.Sqlite;

namespace DnsMonitor.Data;

/// <summary>Otwieranie połączeń SQLite oraz schemat bazy danych.</summary>
public static class Database
{
    public const int SchemaVersion = 1;

    public static SqliteConnection OpenWrite(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        bool isNew = !File.Exists(path) || new FileInfo(path).Length == 0;
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 30,
        }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        try
        {
            if (isNew) Exec(conn, "PRAGMA auto_vacuum=INCREMENTAL;");
            Exec(conn, """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA busy_timeout=10000;
                PRAGMA cache_size=-65536;
                PRAGMA temp_store=MEMORY;
                PRAGMA wal_autocheckpoint=4000;
                PRAGMA journal_size_limit=268435456;
                """);
            EnsureSchema(conn);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    /// <summary>Połączenie tylko do odczytu (interfejs użytkownika, raporty). Nie blokuje zapisu dzięki WAL.</summary>
    public static SqliteConnection OpenRead(string path)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 60,
        }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        Exec(conn, "PRAGMA busy_timeout=10000; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-32768;");
        return conn;
    }

    public static void Exec(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    public static object? Scalar(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public static void EnsureSchema(SqliteConnection conn)
    {
        Exec(conn, "CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;");
        int version = Convert.ToInt32(Scalar(conn, "SELECT value FROM meta WHERE key='schema_version'") ?? 0);
        if (version > SchemaVersion)
            throw new InvalidOperationException($"Baza danych ma nowszy schemat ({version}) niż obsługiwany przez tę wersję programu ({SchemaVersion}).");
        if (version == SchemaVersion) return;

        using var tx = conn.BeginTransaction();
        if (version < 1) Exec(conn, SchemaV1, tx);
        Exec(conn, $"INSERT INTO meta(key,value) VALUES('schema_version','{SchemaVersion}') ON CONFLICT(key) DO UPDATE SET value=excluded.value;", tx);
        tx.Commit();
    }

    /// <summary>
    /// Schemat zaprojektowany pod dziesiątki milionów wierszy: słowniki domen i adresów IP,
    /// wąski wiersz zdarzenia złożony z liczb całkowitych, agregaty do statystyk długookresowych.
    /// Typy i konstrukcje są przenośne do PostgreSQL (patrz docs/ARCHITEKTURA.md).
    /// </summary>
    private const string SchemaV1 = """
        CREATE TABLE domains(
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL UNIQUE,
            first_seen INTEGER NOT NULL);

        CREATE TABLE ips(
            id INTEGER PRIMARY KEY,
            ip TEXT NOT NULL UNIQUE);

        CREATE TABLE computers(
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL UNIQUE COLLATE NOCASE,
            fqdn TEXT,
            os TEXT,
            dn TEXT,
            source TEXT NOT NULL,
            first_seen INTEGER NOT NULL,
            last_seen INTEGER NOT NULL);

        CREATE TABLE ip_assignments(
            id INTEGER PRIMARY KEY,
            ip_id INTEGER NOT NULL,
            computer_id INTEGER,
            candidate_name TEXT,
            confirmed INTEGER NOT NULL,
            source TEXT NOT NULL,
            mac TEXT,
            valid_from INTEGER NOT NULL,
            last_verified INTEGER NOT NULL,
            valid_to INTEGER);
        CREATE INDEX ix_assign_ip ON ip_assignments(ip_id, valid_from);
        CREATE INDEX ix_assign_computer ON ip_assignments(computer_id, valid_from);

        CREATE TABLE collectors(
            id INTEGER PRIMARY KEY,
            guid TEXT NOT NULL UNIQUE,
            name TEXT NOT NULL,
            thumbprint TEXT NOT NULL,
            created INTEGER NOT NULL,
            revoked INTEGER NOT NULL DEFAULT 0,
            last_seen INTEGER,
            host TEXT,
            version TEXT,
            remote_ip TEXT,
            spool_bytes INTEGER,
            spool_pending INTEGER,
            etw_lost INTEGER);

        CREATE TABLE streams(
            id INTEGER PRIMARY KEY,
            collector INTEGER NOT NULL,
            guid TEXT NOT NULL,
            last_seq INTEGER NOT NULL DEFAULT 0,
            created INTEGER NOT NULL,
            UNIQUE(collector, guid));

        -- Unikalny identyfikator zdarzenia: (stream_id, seq). Ochronę przed duplikatami zapewnia
        -- znacznik streams.last_seq aktualizowany w tej samej transakcji co wstawienie paczki.
        CREATE TABLE dns_events(
            id INTEGER PRIMARY KEY,
            ts INTEGER NOT NULL,
            client_id INTEGER NOT NULL,
            domain_id INTEGER NOT NULL,
            qtype INTEGER NOT NULL,
            rcode INTEGER NOT NULL,
            flags INTEGER NOT NULL,
            server_id INTEGER NOT NULL,
            computer_id INTEGER,
            stream_id INTEGER NOT NULL,
            seq INTEGER NOT NULL);
        CREATE INDEX ix_events_ts ON dns_events(ts);
        CREATE INDEX ix_events_client_ts ON dns_events(client_id, ts);
        CREATE INDEX ix_events_domain_ts ON dns_events(domain_id, ts);
        CREATE INDEX ix_events_computer_ts ON dns_events(computer_id, ts) WHERE computer_id IS NOT NULL;

        CREATE TABLE data_loss(
            id INTEGER PRIMARY KEY,
            collector INTEGER NOT NULL,
            stream_id INTEGER NOT NULL,
            from_seq INTEGER NOT NULL,
            to_seq INTEGER NOT NULL,
            count INTEGER NOT NULL,
            from_ts INTEGER NOT NULL,
            to_ts INTEGER NOT NULL,
            reason TEXT NOT NULL,
            received INTEGER NOT NULL,
            UNIQUE(stream_id, from_seq, reason));

        CREATE TABLE stats_minute(
            minute INTEGER PRIMARY KEY,
            total INTEGER NOT NULL,
            errors INTEGER NOT NULL);

        CREATE TABLE stats_hour_client(
            hour INTEGER NOT NULL,
            ip_id INTEGER NOT NULL,
            computer_id INTEGER NOT NULL,
            total INTEGER NOT NULL,
            errors INTEGER NOT NULL,
            PRIMARY KEY(hour, ip_id, computer_id)) WITHOUT ROWID;

        CREATE TABLE stats_day_domain(
            day INTEGER NOT NULL,
            domain_id INTEGER NOT NULL,
            total INTEGER NOT NULL,
            PRIMARY KEY(day, domain_id)) WITHOUT ROWID;

        CREATE TABLE alerts(
            id INTEGER PRIMARY KEY,
            created INTEGER NOT NULL,
            updated INTEGER NOT NULL,
            window_from INTEGER NOT NULL,
            window_to INTEGER NOT NULL,
            client_ip TEXT NOT NULL,
            computer TEXT,
            severity INTEGER NOT NULL,
            title TEXT NOT NULL,
            reasons TEXT NOT NULL,
            acknowledged INTEGER NOT NULL DEFAULT 0,
            ack_by TEXT,
            ack_at INTEGER);
        CREATE INDEX ix_alerts_created ON alerts(created);

        CREATE TABLE audit_log(
            id INTEGER PRIMARY KEY,
            ts INTEGER NOT NULL,
            user TEXT NOT NULL,
            action TEXT NOT NULL,
            details TEXT NOT NULL);
        """;

    /// <summary>Szybka kontrola integralności. Zwraca listę problemów (pusta = baza poprawna).</summary>
    public static List<string> QuickCheck(SqliteConnection conn, int maxErrors = 20)
    {
        var result = new List<string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA quick_check({maxErrors});";
        cmd.CommandTimeout = 3600;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var line = r.GetString(0);
            if (!string.Equals(line, "ok", StringComparison.OrdinalIgnoreCase)) result.Add(line);
        }
        return result;
    }

    public static bool IsCorruption(SqliteException ex) =>
        ex.SqliteErrorCode is 11 /* SQLITE_CORRUPT */ or 26 /* SQLITE_NOTADB */;

    public static bool IsDiskFull(SqliteException ex) =>
        ex.SqliteErrorCode is 13 /* SQLITE_FULL */ || (ex.SqliteErrorCode == 10 /* SQLITE_IOERR */ && ex.Message.Contains("disk", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Odsuwa uszkodzony plik bazy (wraz z plikami -wal/-shm) do podkatalogu "corrupt", aby usługa mogła
    /// wystartować z czystą bazą, a administrator mógł spróbować odzyskać dane lub przywrócić kopię.
    /// </summary>
    public static string Quarantine(string path)
    {
        var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "corrupt");
        Directory.CreateDirectory(dir);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(path)}-{stamp}.db");
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            if (File.Exists(path + suffix)) File.Move(path + suffix, target + suffix, overwrite: true);
        }
        return target;
    }

    public static long FileSizeBytes(string path)
    {
        long total = 0;
        foreach (var suffix in new[] { "", "-wal" })
        {
            var fi = new FileInfo(path + suffix);
            if (fi.Exists) total += fi.Length;
        }
        return total;
    }
}
