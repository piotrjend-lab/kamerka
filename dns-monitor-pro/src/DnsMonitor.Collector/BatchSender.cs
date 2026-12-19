using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DnsMonitor.Shared;
using DnsMonitor.Shared.Security;
using Microsoft.Extensions.Logging;

namespace DnsMonitor.Collector;

/// <summary>Tożsamość kolektora: identyfikator, certyfikat kliencki i przypięte CA odbiornika.</summary>
public sealed class CollectorIdentity : IDisposable
{
    public required Guid CollectorId { get; init; }
    public required string Name { get; init; }
    public required X509Certificate2 ClientCertificate { get; init; }
    public required X509Certificate2 CaCertificate { get; init; }

    private sealed class IdentityFile
    {
        public Guid CollectorId { get; set; }
        public string Name { get; set; } = "";
    }

    public static string IdentityPath(string root) => Path.Combine(root, "identity.json");
    public static string ClientPfxPath(string root) => Path.Combine(root, "client.pfx.sec");
    public static string CaPath(string root) => Path.Combine(root, "receiver-ca.cer");

    public static bool Exists(string root) =>
        File.Exists(IdentityPath(root)) && File.Exists(ClientPfxPath(root)) && File.Exists(CaPath(root));

    public static CollectorIdentity Load(string root)
    {
        var id = JsonFile.Load<IdentityFile>(IdentityPath(root));
        if (id.CollectorId == Guid.Empty) throw new InvalidOperationException("Kolektor nie został sparowany z odbiornikiem.");
        return new CollectorIdentity
        {
            CollectorId = id.CollectorId,
            Name = id.Name,
            ClientCertificate = Pki.LoadPfx(SecretFile.Read(ClientPfxPath(root)), null),
            CaCertificate = X509CertificateLoader.LoadCertificate(File.ReadAllBytes(CaPath(root))),
        };
    }

    /// <summary>Importuje plik parowania: odszyfrowuje klucz hasłem jednorazowym i zapisuje go chroniony przez DPAPI.</summary>
    public static PairingBundle Import(string root, string bundleJson, string passphrase)
    {
        var bundle = PairingBundle.FromJson(bundleJson);
        X509Certificate2 cert;
        try
        {
            cert = Pki.LoadPfx(Convert.FromBase64String(bundle.ClientPfx), passphrase);
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            throw new InvalidOperationException("Nie udało się odszyfrować klucza kolektora — nieprawidłowe hasło parowania?", ex);
        }
        using (cert)
        using (var ca = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(bundle.CaCertificate)))
        {
            if (!Pki.ValidateAgainstCa(cert, ca, serverAuth: false, out var error))
                throw new InvalidOperationException("Certyfikat kolektora nie pochodzi od CA z pliku parowania: " + error);
            Directory.CreateDirectory(root);
            SecretFile.Write(ClientPfxPath(root), Pki.ExportPfx(cert, null));
            File.WriteAllBytes(CaPath(root), ca.RawData);
            JsonFile.Save(IdentityPath(root), new IdentityFile { CollectorId = bundle.CollectorId, Name = bundle.Name });
        }
        return bundle;
    }

    public void Dispose()
    {
        ClientCertificate.Dispose();
        CaCertificate.Dispose();
    }
}

public sealed class SenderStatus
{
    public bool Connected { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    public string? LastError { get; set; }
    public long SentEvents { get; set; }
}

/// <summary>
/// Wysyła paczki z bufora do odbiornika przez HTTPS z wzajemnym uwierzytelnieniem certyfikatami (mTLS).
/// Zdarzenia opuszczają bufor dopiero po potwierdzeniu trwałego zapisu; ponowienia są bezpieczne,
/// bo odbiornik odrzuca numery sekwencyjne, które już zapisał.
/// </summary>
public sealed class BatchSender : IDisposable
{
    private readonly Spool _spool;
    private readonly CollectorSettings _settings;
    private readonly CollectorIdentity _identity;
    private readonly HttpClient _http;
    private readonly ILogger _log;
    private readonly Func<long> _etwLost;
    private readonly string _version;
    private int _urlIndex;
    private DateTime _lastSendUtc = DateTime.MinValue;

    public SenderStatus Status { get; } = new();

    public BatchSender(Spool spool, CollectorSettings settings, CollectorIdentity identity, ILogger log, Func<long>? etwLost = null, HttpMessageHandler? handler = null)
    {
        _spool = spool;
        _settings = settings;
        _identity = identity;
        _log = log;
        _etwLost = etwLost ?? (() => 0);
        _version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0";
        _http = new HttpClient(handler ?? CreateHandler(identity), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(60) };
    }

    public static SocketsHttpHandler CreateHandler(CollectorIdentity identity)
    {
        var ca = identity.CaCertificate;
        return new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(30),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificates = new X509CertificateCollection { identity.ClientCertificate },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity.ClientCertificate,
                // Zaufanie wyłącznie do CA odbiornika z pliku parowania. Nazwa hosta nie jest sprawdzana celowo:
                // certyfikat jest przypięty do prywatnego CA, a adres komputera z odbiornikiem może się zmieniać.
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is X509Certificate2 c2
                        ? Pki.ValidateAgainstCa(c2, ca, serverAuth: true, out _)
                        : cert != null && Pki.ValidateAgainstCa(new X509Certificate2(cert), ca, serverAuth: true, out _),
            },
        };
    }

    public async Task RunAsync(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                bool sentSomething = await SendOnceAsync(ct).ConfigureAwait(false);
                if (failures > 0) _log.LogInformation("Połączenie z odbiornikiem przywrócone.");
                failures = 0;
                if (!sentSomething || _spool.PendingEvents == 0)
                    await Task.Delay(_settings.SendIntervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                failures++;
                Status.Connected = false;
                Status.LastError = ex.Message;
                if (failures == 1 || failures % 20 == 0)
                    _log.LogWarning("Wysyłka do odbiornika nie powiodła się (próba {Failures}): {Error}. Zdarzenia pozostają w buforze ({Pending}).",
                        failures, ex.Message, _spool.PendingEvents);
                _urlIndex++;
                var delay = TimeSpan.FromSeconds(Math.Min(Math.Max(1, _settings.MaxBackoffSeconds), Math.Pow(2, Math.Min(failures, 6)))) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 500));
                try { await Task.Delay(delay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>Wysyła jedną paczkę (lub sygnał życia). Zwraca true, jeśli wysłano zdarzenia.</summary>
    public async Task<bool> SendOnceAsync(CancellationToken ct)
    {
        var events = _spool.ReadBatch(Math.Min(_settings.BatchMaxEvents, BatchCodec.MaxEventsPerBatch));
        var losses = _spool.PendingLosses();
        bool heartbeatDue = (DateTime.UtcNow - _lastSendUtc).TotalSeconds >= _settings.HeartbeatSeconds;
        if (events.Count == 0 && losses.Count == 0 && !heartbeatDue) return false;
        if (_settings.ReceiverUrls.Count == 0) throw new InvalidOperationException("Brak adresu odbiornika w konfiguracji.");

        var batch = new EventBatch
        {
            CollectorId = _identity.CollectorId,
            StreamId = _spool.StreamId,
            HostName = Environment.MachineName,
            AgentVersion = _version,
            SpoolBytes = _spool.TotalBytes,
            SpoolPendingEvents = _spool.PendingEvents,
            EtwEventsLost = _etwLost(),
            Events = events,
            Losses = losses,
        };
        var url = _settings.ReceiverUrls[(int)((uint)_urlIndex % (uint)_settings.ReceiverUrls.Count)].TrimEnd('/') + "/ingest/v1/batch";
        using var content = new ByteArrayContent(BatchCodec.Encode(batch));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await _http.PostAsync(url, content, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string body = "";
            try { body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false); } catch (HttpRequestException) { }
            if (body.Length > 300) body = body[..300];
            string hint = response.StatusCode switch
            {
                HttpStatusCode.InsufficientStorage => " (odbiornik zgłasza brak miejsca na dysku lub limit rozmiaru bazy)",
                HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => " (kolektor nie jest sparowany lub został odwołany)",
                _ => "",
            };
            throw new HttpRequestException($"Odbiornik odpowiedział {(int)response.StatusCode}{hint}: {body}");
        }
        var ack = JsonSerializer.Deserialize<BatchAck>(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), JsonFile.Options)
                  ?? throw new HttpRequestException("Pusta odpowiedź odbiornika.");

        _spool.Ack(ack.AckSeq);
        _spool.AckLosses(losses);
        _lastSendUtc = DateTime.UtcNow;
        Status.Connected = true;
        Status.LastSuccessUtc = _lastSendUtc;
        Status.LastError = null;
        Status.SentEvents += events.Count;
        return events.Count > 0;
    }

    public void Dispose() => _http.Dispose();
}
