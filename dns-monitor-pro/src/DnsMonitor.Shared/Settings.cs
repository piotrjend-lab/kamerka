using System.Text.Json;
using System.Text.Json.Serialization;

namespace DnsMonitor.Shared;

public static class AppPaths
{
    public const string PipeName = "DnsMonitorPro.Admin";
    public const int DefaultPort = 47853;
    public const string OperatorsGroup = "DnsMonitorPro-Operatorzy";

    /// <summary>Katalog danych programu; można nadpisać zmienną DNSMONITOR_HOME (testy, instalacje niestandardowe).</summary>
    public static string Root
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("DNSMONITOR_HOME");
            if (!string.IsNullOrWhiteSpace(env)) return env;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DnsMonitorPro");
        }
    }

    public static string ReceiverRoot => Path.Combine(Root, "Receiver");
    public static string CollectorRoot => Path.Combine(Root, "Collector");
}

public static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static T Load<T>(string path) where T : new()
    {
        if (!File.Exists(path)) return new T();
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T();
    }

    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>Konfiguracja kolektora (plik collector.json).</summary>
public sealed class CollectorSettings
{
    public List<string> ReceiverUrls { get; set; } = new();
    public string SpoolDirectory { get; set; } = "";
    /// <summary>Limit bufora dyskowego. Po przekroczeniu najstarsze zdarzenia są usuwane i zgłaszana jest utrata danych.</summary>
    public long SpoolMaxBytes { get; set; } = 1024L * 1024 * 1024;
    public int SpoolSegmentBytes { get; set; } = 8 * 1024 * 1024;
    public int BatchMaxEvents { get; set; } = 2000;
    public int SendIntervalMs { get; set; } = 500;
    public int HeartbeatSeconds { get; set; } = 30;
    /// <summary>Górna granica odstępu między ponownymi próbami wysyłki (odstęp rośnie wykładniczo).</summary>
    public int MaxBackoffSeconds { get; set; } = 60;
    /// <summary>Czas oczekiwania na odpowiedź serwera DNS przed zapisaniem zapytania ze statusem „brak odpowiedzi”.</summary>
    public int ResponseWaitMs { get; set; } = 3000;
    public int MaxPendingQueries { get; set; } = 50_000;
    /// <summary>Adresy klientów pomijane przez kolektor (np. sam serwer DNS).</summary>
    public List<string> IgnoredClients { get; set; } = new();
    /// <summary>"Etw" (produkcja) lub "Simulated" (wyłącznie testy).</summary>
    public string Source { get; set; } = "Etw";
    public int SimulatedQps { get; set; } = 50;
    public int EtwBufferSizeMb { get; set; } = 16;

    public static string DefaultPath => Path.Combine(AppPaths.CollectorRoot, "collector.json");
}

/// <summary>Konfiguracja odbiornika (plik receiver.json). Zmieniana wyłącznie przez administratora.</summary>
public sealed class ReceiverSettings
{
    public int ListenPort { get; set; } = AppPaths.DefaultPort;
    /// <summary>Adresy nasłuchu; puste = wszystkie interfejsy. Dostęp i tak ogranicza zapora oraz mTLS.</summary>
    public List<string> ListenAddresses { get; set; } = new();
    public string DataDirectory { get; set; } = "";
    public string BackupDirectory { get; set; } = "";
    public int RetentionDays { get; set; } = 180;
    public int BackupIntervalHours { get; set; } = 24;
    public int BackupKeepCount { get; set; } = 7;
    public bool BackupEnabled { get; set; } = true;
    /// <summary>Próg ostrzeżenia o rozmiarze bazy.</summary>
    public double DatabaseWarnSizeGb { get; set; } = 30;
    /// <summary>Twardy limit rozmiaru bazy; po przekroczeniu odbiornik odmawia przyjmowania danych (kolektor buforuje).</summary>
    public double DatabaseMaxSizeGb { get; set; } = 60;
    public int MinFreeDiskMb { get; set; } = 2048;
    public IdentificationSettings Identification { get; set; } = new();
    public AlertSettings Alerts { get; set; } = new();

    public static string DefaultPath => Path.Combine(AppPaths.ReceiverRoot, "receiver.json");

    public string ResolveDataDirectory() =>
        string.IsNullOrWhiteSpace(DataDirectory) ? Path.Combine(AppPaths.ReceiverRoot, "data") : DataDirectory;

    public string ResolveBackupDirectory() =>
        string.IsNullOrWhiteSpace(BackupDirectory) ? Path.Combine(AppPaths.ReceiverRoot, "backup") : BackupDirectory;

    public string DatabasePath => Path.Combine(ResolveDataDirectory(), "dnsmonitor.db");

    public List<string> Validate()
    {
        var errors = new List<string>();
        if (ListenPort is < 1024 or > 65535) errors.Add("Port nasłuchu musi mieścić się w zakresie 1024–65535.");
        if (RetentionDays is < 1 or > 3650) errors.Add("Retencja musi wynosić od 1 do 3650 dni.");
        if (BackupIntervalHours is < 1 or > 24 * 30) errors.Add("Odstęp kopii zapasowych musi wynosić od 1 do 720 godzin.");
        if (BackupKeepCount is < 1 or > 365) errors.Add("Liczba przechowywanych kopii musi wynosić od 1 do 365.");
        if (DatabaseMaxSizeGb <= 0 || DatabaseWarnSizeGb <= 0) errors.Add("Limity rozmiaru bazy muszą być dodatnie.");
        if (MinFreeDiskMb < 100) errors.Add("Minimalna ilość wolnego miejsca to 100 MB.");
        errors.AddRange(Alerts.Validate());
        return errors;
    }
}

public sealed class IdentificationSettings
{
    public bool Enabled { get; set; } = true;
    public bool UseActiveDirectory { get; set; } = true;
    public bool UseReverseDns { get; set; } = true;
    /// <summary>Serwer LDAP (kontroler domeny). Puste = wykryj z domeny komputera.</summary>
    public string LdapServer { get; set; } = "";
    /// <summary>
    /// Opcjonalny plik CSV z dzierżawami DHCP (kolumny: ip,hostname,mac,lease_start,lease_end) eksportowany
    /// przez administratora, np. z kontrolera Omada lub Windows DHCP.
    /// </summary>
    public string DhcpLeaseFile { get; set; } = "";
    public int VerifyIntervalMinutes { get; set; } = 10;
    public int DirectoryRefreshMinutes { get; set; } = 30;
    /// <summary>
    /// Ile sekund wstecz od chwili potwierdzenia tożsamości wolno przypisać zapytania z danego adresu IP
    /// (pokrywa czas potrzebny na samo sprawdzenie). 0 wyłącza przypisywanie wstecz.
    /// </summary>
    public int BackfillSeconds { get; set; } = 120;
}

public sealed class AlertSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Długość okna analizy w minutach.</summary>
    public int WindowMinutes { get; set; } = 10;
    public int HighVolumeQueries { get; set; } = 6000;
    public int LongNameLength { get; set; } = 80;
    public int LongNameCount { get; set; } = 30;
    public int FailureCount { get; set; } = 300;
    public double FailureRatio { get; set; } = 0.4;
    public double SpikeFactor { get; set; } = 6;
    public int SpikeMinQueries { get; set; } = 1500;
    public int NewDomainCount { get; set; } = 150;
    public int TunnelUniqueSubdomains { get; set; } = 120;
    public double TunnelAvgLabelLength { get; set; } = 28;
    public int TunnelTxtQueries { get; set; } = 100;
    public double TunnelEntropy { get; set; } = 3.6;
    /// <summary>Ile niezależnych przesłanek musi wystąpić, by alert dostał poziom „Podejrzane”.</summary>
    public int IndicatorsForSuspicious { get; set; } = 2;
    public int IndicatorsForHigh { get; set; } = 3;
    public int CooldownMinutes { get; set; } = 30;
    /// <summary>Adresy IP wyłączone z analizy (np. serwery pocztowe, skanery).</summary>
    public List<string> ExcludedClients { get; set; } = new();
    /// <summary>Sufiksy domen pomijane przy wykrywaniu tunelowania (np. usługi antywirusowe używające DNS).</summary>
    public List<string> TrustedDomainSuffixes { get; set; } = new();

    public List<string> Validate()
    {
        var e = new List<string>();
        if (WindowMinutes is < 1 or > 120) e.Add("Okno analizy musi wynosić od 1 do 120 minut.");
        if (HighVolumeQueries < 1 || LongNameCount < 1 || FailureCount < 1 || NewDomainCount < 1 || TunnelUniqueSubdomains < 1 || SpikeMinQueries < 1 || TunnelTxtQueries < 1)
            e.Add("Progi liczbowe reguł muszą być dodatnie.");
        if (FailureRatio is <= 0 or > 1) e.Add("Udział nieudanych zapytań musi mieścić się w zakresie (0, 1].");
        if (SpikeFactor <= 1) e.Add("Współczynnik wzrostu musi być większy niż 1.");
        if (IndicatorsForSuspicious < 2) e.Add("Poziom „Podejrzane” wymaga co najmniej dwóch przesłanek.");
        if (IndicatorsForHigh < IndicatorsForSuspicious) e.Add("Próg poziomu „Wysokie” nie może być niższy niż próg „Podejrzane”.");
        return e;
    }
}
