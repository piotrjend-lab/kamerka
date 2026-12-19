using Dapper;
using DnsMonitor.Data;
using DnsMonitor.Shared;
using Microsoft.Data.Sqlite;

namespace DnsMonitor.Receiver;

/// <summary>Retencja, kopie zapasowe, kontrola integralności i rozmiaru bazy, naprawa po uszkodzeniu.</summary>
public sealed class MaintenanceService(ReceiverState state, ILogger<MaintenanceService> log) : BackgroundService
{
    private DateTime _backupRetryAfter = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        DateTime lastRetention = DateTime.MinValue, lastIntegrity = DateTime.UtcNow, lastCheckpoint = DateTime.UtcNow;
        state.LastBackupMs = ToMs(Maintenance.LastBackupTime(state.Settings.ResolveBackupDirectory()));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (state.RecoveryNeeded)
                {
                    log.LogWarning("Odtwarzanie bazy danych po wykryciu uszkodzenia.");
                    state.OpenDatabase();
                }
                var s = state.Settings;
                var db = state.Db;
                if (db != null)
                {
                    UpdateHealth(s);
                    var now = DateTime.UtcNow;
                    if ((now - lastRetention).TotalMinutes >= 60)
                    {
                        lastRetention = now;
                        long cutoff = DateTimeOffset.UtcNow.AddDays(-s.RetentionDays).ToUnixTimeMilliseconds();
                        var r = db.Maintenance.ApplyRetention(cutoff, ct: ct);
                        state.LastRetentionMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        if (r.EventsDeleted > 0)
                            log.LogInformation("Retencja: usunięto {Events} zdarzeń i {Domains} nieużywanych domen starszych niż {Days} dni.", r.EventsDeleted, r.DomainsDeleted, s.RetentionDays);
                    }
                    if ((now - lastCheckpoint).TotalMinutes >= 10)
                    {
                        lastCheckpoint = now;
                        db.Maintenance.Checkpoint();
                    }
                    if (s.BackupEnabled)
                    {
                        var last = Maintenance.LastBackupTime(s.ResolveBackupDirectory());
                        if ((last == null || (now - last.Value).TotalHours >= s.BackupIntervalHours) && now >= _backupRetryAfter)
                            RunBackup(db, s);
                    }
                    if ((now - lastIntegrity).TotalDays >= 7)
                    {
                        lastIntegrity = now;
                        RunIntegrityCheck(s);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (SqliteException ex) when (Database.IsCorruption(ex))
            {
                log.LogCritical(ex, "Uszkodzenie bazy wykryte podczas konserwacji.");
                state.RecoveryNeeded = true;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Błąd zadań konserwacyjnych.");
            }
            await Task.Delay(TimeSpan.FromSeconds(state.RecoveryNeeded ? 2 : 60), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static long? ToMs(DateTime? utc) => utc == null ? null : new DateTimeOffset(DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private void UpdateHealth(ReceiverSettings s)
    {
        double sizeGb = Database.FileSizeBytes(s.DatabasePath) / 1024d / 1024d / 1024d;
        state.SetWarning("dbwarn", sizeGb >= s.DatabaseWarnSizeGb
            ? $"Baza danych ma {sizeGb:N1} GB (próg ostrzeżenia: {s.DatabaseWarnSizeGb:N0} GB, limit: {s.DatabaseMaxSizeGb:N0} GB)."
            : null);
        long freeMb = state.DiskFreeBytes() / 1024 / 1024;
        state.SetWarning("disklow", freeMb < s.MinFreeDiskMb * 2L
            ? $"Mało wolnego miejsca na dysku z bazą: {freeMb:N0} MB (odbiór zatrzyma się poniżej {s.MinFreeDiskMb:N0} MB)."
            : null);

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var silent = new AdminQuery(s.DatabasePath).Collectors()
            .Where(c => !c.Revoked && c.LastSeen != null && now - c.LastSeen > 5 * 60_000).Select(c => c.Name).ToList();
        state.SetWarning("collectors", silent.Count > 0 ? "Brak łączności z kolektorem: " + string.Join(", ", silent) + "." : null);
    }

    public void RunBackup(DbBundle db, ReceiverSettings s)
    {
        try
        {
            var path = db.Maintenance.Backup(s.ResolveBackupDirectory(), s.BackupKeepCount);
            state.LastBackupMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            state.SetWarning("backup", null);
            log.LogInformation("Wykonano kopię zapasową bazy: {Path}", path);
        }
        catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException)
        {
            state.SetWarning("backup", "Kopia zapasowa nie powiodła się: " + ex.Message);
            log.LogError("Kopia zapasowa nie powiodła się: {Error}", ex.Message);
            _backupRetryAfter = DateTime.UtcNow.AddHours(1);
        }
    }

    private void RunIntegrityCheck(ReceiverSettings s)
    {
        using var conn = Database.OpenRead(s.DatabasePath);
        var problems = Database.QuickCheck(conn);
        state.LastIntegrityMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (problems.Count == 0)
        {
            log.LogInformation("Kontrola integralności bazy: OK.");
            return;
        }
        log.LogCritical("Kontrola integralności bazy wykryła problemy: {Problems}", string.Join("; ", problems.Take(5)));
        state.RecoveryNeeded = true;
    }
}

/// <summary>Co minutę ocenia okno aktywności i zapisuje alerty wraz z uzasadnieniem.</summary>
public sealed class AlertService(ReceiverState state, ILogger<AlertService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ct.IsCancellationRequested) break;
            try
            {
                Evaluate(state, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Błąd oceny reguł bezpieczeństwa.");
            }
        }
    }

    public static int Evaluate(ReceiverState state, long now)
    {
        var db = state.Db;
        var s = state.Settings.Alerts;
        if (db == null || !s.Enabled) return 0;
        string path = state.Settings.DatabasePath;

        Dictionary<string, double> baseline;
        Dictionary<string, string> computers;
        using (var conn = Database.OpenRead(path))
        {
            long hourNow = now / 3_600_000;
            double windowsPerDay = 24 * 60.0 / s.WindowMinutes;
            baseline = conn.Query<(string Ip, long Total)>("""
                SELECT i.ip, SUM(h.total) FROM stats_hour_client h JOIN ips i ON i.id = h.ip_id
                WHERE h.hour >= @a AND h.hour < @b GROUP BY i.ip
                """, new { a = hourNow - 24, b = hourNow }).ToDictionary(r => r.Ip, r => r.Total / windowsPerDay);
            computers = conn.Query<(string Ip, string Name)>("""
                SELECT i.ip, c.name FROM ip_assignments a JOIN ips i ON i.id = a.ip_id JOIN computers c ON c.id = a.computer_id
                WHERE a.valid_to IS NULL AND a.confirmed = 1
                """).GroupBy(r => r.Ip).ToDictionary(g => g.Key, g => g.First().Name);
        }

        var candidates = state.Alerts.Evaluate(now, ip => baseline.TryGetValue(ip, out var b) ? b : null);
        foreach (var c in candidates)
        {
            computers.TryGetValue(c.ClientIp, out var computer);
            db.Admin.UpsertAlert(AlertEngine.ToRow(c, computer, now), s.CooldownMinutes * 60_000L);
        }
        return candidates.Count;
    }
}
