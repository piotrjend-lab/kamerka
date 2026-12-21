using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using DnsMonitor.Data;
using DnsMonitor.Shared;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Data.Sqlite;
using Serilog;

namespace DnsMonitor.Receiver;

public sealed class ReceiverOptions
{
    public required string Root { get; init; }
    public ReceiverSettings? Settings { get; init; }
    /// <summary>Nadpisanie portu (0 = port z ustawień). W testach podaje się port dynamiczny.</summary>
    public int Port { get; init; }
    public bool LoopbackOnly { get; init; }
    public bool BackgroundServices { get; init; } = true;
    public string PipeName { get; init; } = AppPaths.PipeName;
    public bool AdminPipe { get; init; } = true;
    public bool WindowsService { get; init; }
}

/// <summary>Składa usługę odbiornika: endpoint HTTPS (mTLS) dla kolektorów + usługi tła.</summary>
public static class ReceiverApp
{
    public static WebApplication Build(ReceiverOptions options, string[]? args = null)
    {
        var settingsPath = Path.Combine(options.Root, "receiver.json");
        var settings = options.Settings ?? JsonFile.Load<ReceiverSettings>(settingsPath);
        if (string.IsNullOrWhiteSpace(settings.DataDirectory)) settings.DataDirectory = Path.Combine(options.Root, "data");
        if (string.IsNullOrWhiteSpace(settings.BackupDirectory)) settings.BackupDirectory = Path.Combine(options.Root, "backup");

        var builder = WebApplication.CreateSlimBuilder(args ?? Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.Services.AddSerilog();
        if (options.WindowsService) builder.Services.AddWindowsService(o => o.ServiceName = "DnsMonitorReceiver");

        var state = new ReceiverState(options.Root, settings, new Serilog.Extensions.Logging.SerilogLoggerFactory().CreateLogger("ReceiverState"));
        builder.Services.AddSingleton(state);
        builder.Services.AddSingleton(options);
        if (options.BackgroundServices)
        {
            builder.Services.AddHostedService<MaintenanceService>();
            builder.Services.AddHostedService<AlertService>();
            builder.Services.AddHostedService<IdentificationService>();
        }
        if (options.AdminPipe) builder.Services.AddHostedService<AdminPipeServer>();

        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 32 * 1024 * 1024;
            k.Limits.MaxConcurrentConnections = 64;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
            int port = options.Port != 0 ? options.Port : settings.ListenPort;
            void Https(ListenOptions lo)
            {
                lo.Protocols = HttpProtocols.Http1AndHttp2;
                lo.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = state.Pki.Server,
                    SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                    // Akceptowane są wyłącznie certyfikaty wystawione przez lokalne CA odbiornika i zarejestrowane przy parowaniu.
                    ClientCertificateValidation = (cert, _, _) =>
                        Shared.Security.Pki.ValidateAgainstCa(cert, state.Pki.Ca, serverAuth: false, out _)
                        && state.FindCollector(Shared.Security.Pki.Thumbprint(cert)) != null,
                });
            }
            if (options.LoopbackOnly) k.Listen(IPAddress.Loopback, port, Https);
            else if (settings.ListenAddresses.Count == 0) k.Listen(IPAddress.Any, port, Https);
            else
                foreach (var a in settings.ListenAddresses)
                    if (IPAddress.TryParse(a, out var ip)) k.Listen(ip, port, Https);
        });

        var app = builder.Build();
        app.Lifetime.ApplicationStopped.Register(state.Dispose);
        Func<HttpContext, Task<IResult>> ingest = ctx => Ingest(ctx, state);
        app.MapPost("/ingest/v1/batch", (Delegate)ingest);
        return app;
    }

    private static async Task<IResult> Ingest(HttpContext ctx, ReceiverState state)
    {
        var cert = ctx.Connection.ClientCertificate;
        if (cert == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
        var collector = state.FindCollector(Shared.Security.Pki.Thumbprint(cert));
        if (collector == null) return Results.Text("Kolektor nie jest sparowany lub został odwołany.", statusCode: StatusCodes.Status403Forbidden);

        var settings = state.Settings;
        var db = state.Db;
        if (db == null || state.RecoveryNeeded)
            return Results.Text("Baza danych jest chwilowo niedostępna.", statusCode: StatusCodes.Status503ServiceUnavailable);
        if (state.DiskFreeBytes() < settings.MinFreeDiskMb * 1024L * 1024L)
        {
            state.SetWarning("disk", "Brak miejsca na dysku z bazą danych — odbiór zdarzeń wstrzymany, kolektor buforuje dane.");
            return Results.Text("Brak miejsca na dysku odbiornika.", statusCode: StatusCodes.Status507InsufficientStorage);
        }
        if (Database.FileSizeBytes(settings.DatabasePath) > settings.DatabaseMaxSizeGb * 1024 * 1024 * 1024)
        {
            state.SetWarning("dbsize", "Baza danych przekroczyła maksymalny rozmiar — odbiór zdarzeń wstrzymany. Zmniejsz retencję lub zwiększ limit.");
            return Results.Text("Przekroczono limit rozmiaru bazy danych.", statusCode: StatusCodes.Status507InsufficientStorage);
        }

        EventBatch batch;
        try
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            ms.Position = 0;
            batch = BatchCodec.Decode(ms);
        }
        catch (InvalidDataException ex)
        {
            return Results.Text(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        if (batch.CollectorId != collector.Value.Guid)
            return Results.Text("Identyfikator kolektora nie zgadza się z certyfikatem.", statusCode: StatusCodes.Status403Forbidden);

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            var result = db.Store.Ingest(collector.Value.Id, batch, ctx.Connection.RemoteIpAddress?.ToString(), now);
            state.CountIngested(result.Stored);
            state.SetWarning("disk", null);
            state.SetWarning("dbsize", null);
            if (result.Stored > 0)
            {
                state.Alerts.Observe(result.Events, now);
                state.NoteClients(result.ClientIpIds);
            }
            if (batch.Losses.Count > 0)
                Log.Warning("Kolektor {Collector} zgłosił utratę {Count} zdarzeń.", batch.HostName, batch.Losses.Sum(l => l.Count));
            return Results.Text(JsonSerializer.Serialize(new BatchAck { AckSeq = result.AckSeq, Stored = result.Stored, Duplicates = result.Duplicates }),
                "application/json");
        }
        catch (SqliteException ex) when (Database.IsDiskFull(ex))
        {
            state.SetWarning("disk", "Brak miejsca na dysku z bazą danych — odbiór zdarzeń wstrzymany, kolektor buforuje dane.");
            return Results.Text("Brak miejsca na dysku odbiornika.", statusCode: StatusCodes.Status507InsufficientStorage);
        }
        catch (SqliteException ex) when (Database.IsCorruption(ex))
        {
            Log.Fatal(ex, "Wykryto uszkodzenie bazy danych podczas zapisu.");
            state.RecoveryNeeded = true;
            return Results.Text("Baza danych wymaga naprawy.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (SqliteException ex)
        {
            Log.Error(ex, "Błąd zapisu paczki zdarzeń.");
            return Results.Text("Błąd zapisu do bazy danych.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
