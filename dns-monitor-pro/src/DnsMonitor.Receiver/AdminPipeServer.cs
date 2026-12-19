using System.IO.Pipes;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using DnsMonitor.Data;
using DnsMonitor.Shared;

namespace DnsMonitor.Receiver;

/// <summary>
/// Lokalny kanał administracyjny dla aplikacji desktopowej (nazwany potok, bez dostępu z sieci).
/// Odczyt stanu jest dostępny dla zalogowanych lokalnie użytkowników; operacje zmieniające konfigurację
/// wymagają, by wywołujący był administratorem z podniesionymi uprawnieniami — sprawdzane przez
/// personifikację klienta potoku. Każda zmiana trafia do dziennika audytu z nazwą użytkownika.
/// </summary>
public sealed class AdminPipeServer(ReceiverState state, ReceiverOptions options, ILogger<AdminPipeServer> log) : BackgroundService
{
    private static readonly HashSet<string> AdminOps = new(StringComparer.OrdinalIgnoreCase)
    {
        "setSettings", "pairCollector", "revokeCollector", "backupNow", "runRetention", "exportConfig",
    };

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() => AcceptLoop(ct), ct)).ToArray();
        await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private NamedPipeServerStream CreatePipe()
    {
        if (OperatingSystem.IsWindows()) return CreateWindowsPipe();
        return new NamedPipeServerStream(options.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    [SupportedOSPlatform("windows")]
    private NamedPipeServerStream CreateWindowsPipe()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        // Żadnego dostępu przez sieć (SMB): potok jest wyłącznie lokalny.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(options.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromMinutes(30));
                await HandleAsync(pipe, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (IOException) { /* klient rozłączył się w trakcie */ }
            catch (Exception ex)
            {
                log.LogError(ex, "Błąd kanału administracyjnego.");
                await Task.Delay(1000, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 16 * 1024, leaveOpen: true);
        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (line == null || line.Length > 1024 * 1024) return;

        AdminResponse response;
        try
        {
            var request = JsonSerializer.Deserialize<AdminRequest>(line) ?? throw new AdminException("Puste żądanie.");
            var (user, isAdmin) = Caller(pipe);
            if (AdminOps.Contains(request.Op) && !isAdmin)
                throw new AdminException("Ta operacja wymaga uprawnień administratora. Uruchom DNS Monitor Pro jako administrator.");
            object? data = Execute(request, user, isAdmin);
            response = new AdminResponse { Ok = true, Data = data == null ? null : JsonSerializer.SerializeToElement(data, JsonFile.Options) };
        }
        catch (Exception ex) when (ex is AdminException or ArgumentException or JsonException or InvalidOperationException or IOException)
        {
            response = new AdminResponse { Ok = false, Error = ex.Message };
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Nieobsłużony błąd operacji administracyjnej.");
            response = new AdminResponse { Ok = false, Error = "Błąd wewnętrzny usługi: " + ex.Message };
        }
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response) + "\n");
        await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);
        if (OperatingSystem.IsWindows()) pipe.WaitForPipeDrain();
    }

    private static (string User, bool IsAdmin) Caller(NamedPipeServerStream pipe)
    {
        if (!OperatingSystem.IsWindows()) return (Environment.UserName, true);
        return WindowsCaller(pipe);
    }

    [SupportedOSPlatform("windows")]
    private static (string User, bool IsAdmin) WindowsCaller(NamedPipeServerStream pipe)
    {
        string user = "?";
        bool admin = false;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent();
            user = identity.Name;
            admin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) || identity.IsSystem;
        });
        return (user, admin);
    }

    private static T Args<T>(AdminRequest r) where T : new() =>
        r.Args == null ? new T() : r.Args.Value.Deserialize<T>(JsonFile.Options) ?? new T();

    private object? Execute(AdminRequest request, string user, bool isAdmin)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var db = state.Db ?? throw new AdminException("Baza danych jest chwilowo niedostępna.");
        switch (request.Op)
        {
            case "status":
                return BuildStatus(user, isAdmin);

            case "getSettings":
                return state.Settings;

            case "setSettings":
            {
                var updated = Args<ReceiverSettings>(request);
                var errors = updated.Validate();
                if (errors.Count > 0) throw new AdminException(string.Join(" ", errors));
                var old = state.Settings;
                string before = JsonSerializer.Serialize(old), after = JsonSerializer.Serialize(updated);
                if (before == after) return "Brak zmian.";
                if (!string.Equals(Path.GetFullPath(old.ResolveDataDirectory()), Path.GetFullPath(updated.ResolveDataDirectory()), StringComparison.OrdinalIgnoreCase))
                    throw new AdminException("Zmiana lokalizacji bazy wymaga zatrzymania usługi i przeniesienia plików (patrz dokumentacja wdrożeniowa).");
                JsonFile.Save(state.SettingsPath, updated);
                state.Settings = updated;
                db.Admin.Audit(user, "settings-changed", DescribeChanges(old, updated), now);
                return updated.ListenPort != old.ListenPort || !updated.ListenAddresses.SequenceEqual(old.ListenAddresses)
                    ? "Zapisano. Zmiana portu lub adresu nasłuchu wymaga restartu usługi."
                    : "Zapisano.";
            }

            case "pairCollector":
            {
                var a = Args<PairRequest>(request);
                return state.PairCollector(a.Name, a.ReceiverHost, user);
            }

            case "revokeCollector":
            {
                long id = Args<IdRequest>(request).Id;
                if (!db.Admin.RevokeCollector(id)) throw new AdminException("Nie znaleziono kolektora.");
                db.Admin.Audit(user, "collector-revoked", $"Odwołano kolektor o identyfikatorze {id}.", now);
                state.ReloadCollectors();
                state.SaveCollectorMirror();
                return "Odwołano.";
            }

            case "backupNow":
            {
                var path = db.Maintenance.Backup(state.Settings.ResolveBackupDirectory(), state.Settings.BackupKeepCount);
                state.LastBackupMs = now;
                db.Admin.Audit(user, "backup", $"Ręczna kopia zapasowa: {path}", now);
                return path;
            }

            case "runRetention":
            {
                long cutoff = DateTimeOffset.UtcNow.AddDays(-state.Settings.RetentionDays).ToUnixTimeMilliseconds();
                var r = db.Maintenance.ApplyRetention(cutoff);
                state.LastRetentionMs = now;
                db.Admin.Audit(user, "retention", $"Ręczne uruchomienie retencji: usunięto {r.EventsDeleted} zdarzeń.", now);
                return r.EventsDeleted;
            }

            case "ackAlert":
            {
                long id = Args<IdRequest>(request).Id;
                if (!db.Admin.AcknowledgeAlert(id, user, now)) throw new AdminException("Alert nie istnieje lub został już potwierdzony.");
                db.Admin.Audit(user, "alert-acknowledged", $"Potwierdzono alert {id}.", now);
                return "Potwierdzono.";
            }

            default:
                throw new AdminException("Nieznana operacja: " + request.Op);
        }
    }

    private ServiceStatus BuildStatus(string user, bool isAdmin)
    {
        var s = state.Settings;
        var query = new AdminQuery(s.DatabasePath);
        return new ServiceStatus
        {
            Version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "",
            StartedMs = state.StartedMs,
            DatabasePath = s.DatabasePath,
            DatabaseBytes = Database.FileSizeBytes(s.DatabasePath),
            DiskFreeBytes = state.DiskFreeBytes(),
            EventsStored = query.EventCount(),
            IngestPerSecond = state.IngestPerSecond(),
            ListenPort = options.Port != 0 ? options.Port : s.ListenPort,
            RetentionDays = s.RetentionDays,
            LastBackupMs = state.LastBackupMs,
            LastRetentionMs = state.LastRetentionMs,
            LastIntegrityCheckMs = state.LastIntegrityMs,
            Warnings = state.Warnings(),
            CallerIsAdmin = isAdmin,
            CallerName = user,
            Collectors = query.Collectors().Select(c => new CollectorStatus
            {
                Id = c.Id, Name = c.Name, Guid = c.Guid, Revoked = c.Revoked, LastSeenMs = c.LastSeen, Host = c.Host, Version = c.Version,
                RemoteIp = c.RemoteIp, SpoolBytes = c.SpoolBytes ?? 0, SpoolPending = c.SpoolPending ?? 0, EtwLost = c.EtwLost ?? 0,
            }).ToList(),
        };
    }

    /// <summary>Opis zmian ustawień do dziennika audytu: „Klucz: stara → nowa”.</summary>
    public static string DescribeChanges(ReceiverSettings before, ReceiverSettings after)
    {
        var a = Flatten(JsonSerializer.SerializeToElement(before));
        var b = Flatten(JsonSerializer.SerializeToElement(after));
        var changes = b.Where(kv => !a.TryGetValue(kv.Key, out var old) || old != kv.Value)
            .Select(kv => $"{kv.Key}: {(a.TryGetValue(kv.Key, out var old) ? old : "—")} → {kv.Value}").ToList();
        return changes.Count == 0 ? "Brak zmian." : string.Join("; ", changes);
    }

    private static Dictionary<string, string> Flatten(JsonElement e, string prefix = "")
    {
        var result = new Dictionary<string, string>();
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
                foreach (var kv in Flatten(p.Value, prefix.Length == 0 ? p.Name : prefix + "." + p.Name))
                    result[kv.Key] = kv.Value;
        }
        else
        {
            result[prefix] = e.GetRawText();
        }
        return result;
    }
}
