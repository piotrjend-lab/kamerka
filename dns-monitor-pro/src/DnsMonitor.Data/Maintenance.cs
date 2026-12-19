using Microsoft.Data.Sqlite;

namespace DnsMonitor.Data;

public sealed class RetentionResult
{
    public long EventsDeleted { get; set; }
    public long DomainsDeleted { get; set; }
}

/// <summary>Retencja, kopie zapasowe i kontrola rozmiaru bazy.</summary>
public sealed class Maintenance(EventStore store)
{
    /// <summary>
    /// Usuwa dane starsze niż <paramref name="cutoffMs"/>. Retencja liczona jest według czasu wystąpienia
    /// zdarzenia (kolumna ts), a nie czasu odebrania. Usuwanie odbywa się porcjami, żeby nie blokować zapisu.
    /// </summary>
    public RetentionResult ApplyRetention(long cutoffMs, int chunk = 20_000, CancellationToken ct = default)
    {
        var result = new RetentionResult();
        while (!ct.IsCancellationRequested)
        {
            int n = store.Write((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM dns_events WHERE id IN (SELECT id FROM dns_events WHERE ts < $cut ORDER BY ts LIMIT $n)";
                cmd.Parameters.AddWithValue("$cut", cutoffMs);
                cmd.Parameters.AddWithValue("$n", chunk);
                return cmd.ExecuteNonQuery();
            });
            result.EventsDeleted += n;
            if (n < chunk) break;
            Thread.Sleep(20);
        }

        store.Write((conn, tx) =>
        {
            Exec(conn, tx, "DELETE FROM stats_minute WHERE minute < $v", cutoffMs / 60_000);
            Exec(conn, tx, "DELETE FROM stats_hour_client WHERE hour < $v", cutoffMs / 3_600_000);
            Exec(conn, tx, "DELETE FROM stats_day_domain WHERE day < $v", cutoffMs / 86_400_000);
            Exec(conn, tx, "DELETE FROM ip_assignments WHERE valid_to IS NOT NULL AND valid_to < $v", cutoffMs);
            Exec(conn, tx, "DELETE FROM alerts WHERE updated < $v", cutoffMs);
            Exec(conn, tx, "DELETE FROM data_loss WHERE to_ts < $v AND received < $v", cutoffMs);
            Exec(conn, tx, "DELETE FROM audit_log WHERE ts < $v", cutoffMs);
        });

        // Domeny, do których nie odwołuje się już żadne zdarzenie ani agregat.
        // Zbiór domen obecnych w agregatach dziennych budujemy jednym przebiegiem (tabela ma klucz (day, domain_id),
        // więc sprawdzanie jej osobno dla każdej domeny oznaczałoby pełny skan na domenę).
        store.Write((conn, tx) =>
        {
            Database.Exec(conn, "CREATE TEMP TABLE IF NOT EXISTS keep_domains(id INTEGER PRIMARY KEY)", tx);
            Database.Exec(conn, "DELETE FROM temp.keep_domains", tx);
            Database.Exec(conn, "INSERT OR IGNORE INTO temp.keep_domains SELECT domain_id FROM stats_day_domain", tx);
        });
        long lastId = 0;
        while (!ct.IsCancellationRequested)
        {
            // Przegląd słownika porcjami po kluczu głównym; warunki są sprawdzane w transakcji zapisu,
            // więc domena, która w międzyczasie dostała nowe zdarzenie, nie zostanie usunięta.
            var (scanned, deleted, maxId) = store.Write((conn, tx) =>
            {
                using var range = conn.CreateCommand();
                range.Transaction = tx;
                range.CommandText = "SELECT COUNT(*), COALESCE(MAX(id), 0) FROM (SELECT id FROM domains WHERE id > $last ORDER BY id LIMIT 20000)";
                range.Parameters.AddWithValue("$last", lastId);
                long count, max;
                using (var r = range.ExecuteReader())
                {
                    r.Read();
                    count = r.GetInt64(0);
                    max = r.GetInt64(1);
                }
                if (count == 0) return (0L, 0, lastId);
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    DELETE FROM domains
                    WHERE id > $last AND id <= $max AND first_seen < $cut
                      AND NOT EXISTS (SELECT 1 FROM temp.keep_domains k WHERE k.id = domains.id)
                      AND NOT EXISTS (SELECT 1 FROM dns_events e WHERE e.domain_id = domains.id)
                    """;
                cmd.Parameters.AddWithValue("$last", lastId);
                cmd.Parameters.AddWithValue("$max", max);
                cmd.Parameters.AddWithValue("$cut", cutoffMs);
                return (count, cmd.ExecuteNonQuery(), max);
            });
            if (scanned == 0) break;
            lastId = maxId;
            result.DomainsDeleted += deleted;
            if (deleted > 0) store.ClearDomainCache();
        }
        store.Write((conn, tx) => Database.Exec(conn, "DELETE FROM temp.keep_domains", tx));

        if (result.EventsDeleted > 0)
        {
            // Zwrot zwolnionych stron do systemu plików (auto_vacuum=INCREMENTAL), porcjami.
            store.Maintenance(conn => Database.Exec(conn, "PRAGMA incremental_vacuum(20000);"));
        }
        return result;
    }

    private static void Exec(SqliteConnection conn, SqliteTransaction tx, string sql, long value)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    public void Checkpoint() =>
        store.Maintenance(conn => Database.Exec(conn, "PRAGMA wal_checkpoint(PASSIVE);"));

    /// <summary>
    /// Spójna kopia bazy wykonywana na żywo przez SQLite Online Backup API. Zwraca ścieżkę utworzonego pliku.
    /// </summary>
    public string Backup(string backupDirectory, int keepCount)
    {
        Directory.CreateDirectory(backupDirectory);
        long needed = Database.FileSizeBytes(store.DatabasePath);
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(backupDirectory))!);
        if (drive.AvailableFreeSpace < needed + 256L * 1024 * 1024)
            throw new IOException($"Za mało wolnego miejsca na kopię zapasową (potrzeba ok. {needed / 1048576} MB).");

        var name = $"dnsmonitor-{DateTime.Now:yyyyMMdd-HHmmss}.db";
        var target = Path.Combine(backupDirectory, name);
        var tmp = target + ".part";
        try
        {
            using (var source = Database.OpenRead(store.DatabasePath))
            using (var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = tmp, Pooling = false }.ToString()))
            {
                dest.Open();
                source.BackupDatabase(dest);
            }
            File.Move(tmp, target, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* najlepszy wysiłek */ }
            throw;
        }

        var old = new DirectoryInfo(backupDirectory).GetFiles("dnsmonitor-*.db")
            .OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(Math.Max(1, keepCount)).ToList();
        foreach (var f in old)
        {
            try { f.Delete(); } catch (IOException) { /* plik w użyciu — usuniemy przy następnej kopii */ }
        }
        return target;
    }

    public static DateTime? LastBackupTime(string backupDirectory)
    {
        if (!Directory.Exists(backupDirectory)) return null;
        var f = new DirectoryInfo(backupDirectory).GetFiles("dnsmonitor-*.db").OrderByDescending(x => x.LastWriteTimeUtc).FirstOrDefault();
        return f?.LastWriteTimeUtc;
    }
}
