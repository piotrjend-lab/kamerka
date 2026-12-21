using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace DnsMonitor.Shared;

/// <summary>Protokół lokalnego kanału administracyjnego (nazwany potok): jedno żądanie i jedna odpowiedź JSON na połączenie.</summary>
public sealed class AdminRequest
{
    public string Op { get; set; } = "";
    public JsonElement? Args { get; set; }
}

public sealed class AdminResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public JsonElement? Data { get; set; }
}

public sealed class CollectorStatus
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Guid { get; set; } = "";
    public bool Revoked { get; set; }
    public long? LastSeenMs { get; set; }
    public string? Host { get; set; }
    public string? Version { get; set; }
    public string? RemoteIp { get; set; }
    public long SpoolBytes { get; set; }
    public long SpoolPending { get; set; }
    public long EtwLost { get; set; }
}

public sealed class ServiceStatus
{
    public string Version { get; set; } = "";
    public long StartedMs { get; set; }
    public string DatabasePath { get; set; } = "";
    public long DatabaseBytes { get; set; }
    public long DiskFreeBytes { get; set; }
    public long EventsStored { get; set; }
    public double IngestPerSecond { get; set; }
    public int ListenPort { get; set; }
    public int RetentionDays { get; set; }
    public long? LastBackupMs { get; set; }
    public long? LastRetentionMs { get; set; }
    public long? LastIntegrityCheckMs { get; set; }
    /// <summary>Komunikaty o stanie wymagające uwagi administratora (puste = wszystko w porządku).</summary>
    public List<string> Warnings { get; set; } = new();
    public List<CollectorStatus> Collectors { get; set; } = new();
    /// <summary>Czy wywołujący ma uprawnienia administratora (może zmieniać ustawienia).</summary>
    public bool CallerIsAdmin { get; set; }
    public string CallerName { get; set; } = "";
}

public sealed class PairRequest
{
    public string Name { get; set; } = "";
    /// <summary>Nazwa lub adres IP komputera z odbiornikiem, widziany z serwera DNS.</summary>
    public string ReceiverHost { get; set; } = "";
}

public sealed class PairResult
{
    public Guid CollectorId { get; set; }
    public string BundleJson { get; set; } = "";
    public string Passphrase { get; set; } = "";
}

public sealed class IdRequest
{
    public long Id { get; set; }
}

public sealed class AdminException(string message) : Exception(message);

/// <summary>Klient kanału administracyjnego używany przez aplikację desktopową.</summary>
public sealed class AdminClient(string pipeName = AppPaths.PipeName)
{
    public async Task<T> CallAsync<T>(string op, object? args = null, int timeoutMs = 120_000, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(3000, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            throw new AdminException("Brak połączenia z usługą DNS Monitor Pro (czy usługa odbiornika jest uruchomiona?). " + ex.Message);
        }
        var request = new AdminRequest
        {
            Op = op,
            Args = args == null ? null : JsonSerializer.SerializeToElement(args, JsonFile.Options),
        };
        var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n");
        await pipe.WriteAsync(line, cts.Token).ConfigureAwait(false);
        await pipe.FlushAsync(cts.Token).ConfigureAwait(false);

        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 16 * 1024, leaveOpen: true);
        var responseLine = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false)
                           ?? throw new AdminException("Usługa zamknęła połączenie bez odpowiedzi.");
        var response = JsonSerializer.Deserialize<AdminResponse>(responseLine) ?? throw new AdminException("Nieprawidłowa odpowiedź usługi.");
        if (!response.Ok) throw new AdminException(response.Error ?? "Nieznany błąd usługi.");
        if (response.Data == null || response.Data.Value.ValueKind == JsonValueKind.Null) return default!;
        return response.Data.Value.Deserialize<T>(JsonFile.Options)!;
    }
}
