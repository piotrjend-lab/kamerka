using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DnsMonitor.Data;
using DnsMonitor.Desktop.Services;
using DnsMonitor.Shared;
using Microsoft.Win32;

namespace DnsMonitor.Desktop.ViewModels;

public sealed class CollectorItem(CollectorStatus c)
{
    public long Id => c.Id;
    public string Name => c.Name;
    public string Host => c.Host ?? "—";
    public string RemoteIp => c.RemoteIp ?? "—";
    public string Version => c.Version ?? "—";
    public string LastSeen => Fmt.Time(c.LastSeenMs);
    public string Buffer => $"{c.SpoolPending:N0} zdarzeń ({Fmt.Bytes(c.SpoolBytes)})";
    public string EtwLost => c.EtwLost.ToString("N0");
    public string State => c.Revoked ? "Odwołany"
        : c.LastSeenMs == null ? "Oczekuje na pierwsze połączenie"
        : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - c.LastSeenMs < 120_000 ? "Online" : "Brak łączności";
    public bool Revoked => c.Revoked;
}

public sealed class LossItem(DataLossRow r)
{
    public string Collector => r.Collector;
    public string Count => r.Count.ToString("N0");
    public string Period => $"{Fmt.Time(r.FromTs)} – {Fmt.Time(r.ToTs)}";
    public string Reported => Fmt.Time(r.Received);
    public string Reason => r.Reason switch
    {
        "spool-overflow" => "Przepełnienie bufora kolektora (odbiornik był zbyt długo niedostępny)",
        "etw-lost" => "Zdarzenia zgubione przez ETW lub kolejkę kolektora (przeciążenie)",
        "spool-write-failed" => "Błąd zapisu bufora na dysku serwera",
        _ => r.Reason,
    };
}

public sealed class AuditItem(AuditRow r)
{
    public string Time => Fmt.Time(r.Ts);
    public string User => r.User;
    public string Action => r.Action switch
    {
        "settings-changed" => "Zmiana ustawień",
        "collector-paired" => "Parowanie kolektora",
        "collector-revoked" => "Odwołanie kolektora",
        "backup" => "Kopia zapasowa",
        "retention" => "Retencja",
        "alert-acknowledged" => "Potwierdzenie alertu",
        "database-recovered" => "Odtworzenie bazy",
        _ => r.Action,
    };
    public string Details => r.Details;
}

public partial class SettingsViewModel : PageViewModel
{
    private readonly MainViewModel _main;

    public override string Title => "Ustawienia";
    public override string Glyph => "\uE713";

    public ObservableCollection<CollectorItem> Collectors { get; } = new();
    public ObservableCollection<LossItem> Losses { get; } = new();
    public ObservableCollection<AuditItem> Audit { get; } = new();

    [ObservableProperty] private ReceiverSettings _settings = new();
    [ObservableProperty] private string _excludedClients = "";
    [ObservableProperty] private string _trustedSuffixes = "";
    [ObservableProperty] private bool _isAdmin;
    [ObservableProperty] private bool _notAdmin = true;
    [ObservableProperty] private bool _loaded;
    [ObservableProperty] private string _systemInfo = "";
    [ObservableProperty] private string _pairName = "DC01";
    [ObservableProperty] private string _pairHost = Environment.MachineName;
    [ObservableProperty] private string _pairResult = "";
    [ObservableProperty] private CollectorItem? _selectedCollector;
    [ObservableProperty] private bool _darkTheme = ThemeService.Current == "Dark";

    public SettingsViewModel(Backend backend, MainViewModel main) : base(backend) => _main = main;

    protected override void OnActivated() => _ = LoadAsync();

    partial void OnDarkThemeChanged(bool value)
    {
        string theme = value ? "Dark" : "Light";
        if (ThemeService.Current == theme) return;
        ThemeService.Apply(theme);
        var prefs = UserPrefs.Load();
        prefs.Theme = theme;
        prefs.Save();
    }

    public override void OnThemeChanged() => DarkTheme = ThemeService.Current == "Dark";

    [RelayCommand]
    private async Task LoadAsync()
    {
        await Run(async () =>
        {
            var status = await Backend.Admin.CallAsync<ServiceStatus>("status");
            IsAdmin = status.CallerIsAdmin;
            NotAdmin = !IsAdmin;
            var s = await Backend.Admin.CallAsync<ReceiverSettings>("getSettings");
            Settings = s;
            ExcludedClients = string.Join(Environment.NewLine, s.Alerts.ExcludedClients);
            TrustedSuffixes = string.Join(Environment.NewLine, s.Alerts.TrustedDomainSuffixes);
            Loaded = true;

            Collectors.Clear();
            foreach (var c in status.Collectors) Collectors.Add(new CollectorItem(c));
            SystemInfo =
                $"Użytkownik: {status.CallerName} ({(status.CallerIsAdmin ? "administrator" : "bez uprawnień administratora")})\n" +
                $"Baza danych: {status.DatabasePath}\n" +
                $"Rozmiar bazy: {Fmt.Bytes(status.DatabaseBytes)} · zapisanych zapytań: {Fmt.Number(status.EventsStored)} · wolne miejsce: {Fmt.Bytes(status.DiskFreeBytes)}\n" +
                $"Port odbiornika: {status.ListenPort}/TCP (TLS, wzajemne uwierzytelnianie certyfikatami)\n" +
                $"Ostatnia kopia zapasowa: {Fmt.Time(status.LastBackupMs)} · ostatnia retencja: {Fmt.Time(status.LastRetentionMs)} · kontrola integralności: {Fmt.Time(status.LastIntegrityCheckMs)}\n" +
                $"Usługa działa od: {Fmt.Time(status.StartedMs)} · wersja {status.Version}";

            if (Backend.HasDatabase)
            {
                var data = Backend.AdminData;
                var (losses, audit) = await Task.Run(() => (data.DataLoss(), data.Audit()));
                Losses.Clear();
                foreach (var l in losses) Losses.Add(new LossItem(l));
                Audit.Clear();
                foreach (var a in audit) Audit.Add(new AuditItem(a));
            }
            Message = "";
        });
    }

    private static List<string> Lines(string text) =>
        text.Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();

    [RelayCommand]
    private async Task SaveAsync()
    {
        await Run(async () =>
        {
            Settings.Alerts.ExcludedClients = Lines(ExcludedClients);
            Settings.Alerts.TrustedDomainSuffixes = Lines(TrustedSuffixes);
            var errors = Settings.Validate();
            if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
            string result = await Backend.Admin.CallAsync<string>("setSettings", Settings);
            await LoadAsync();
            Message = result;
            await _main.RefreshStatusAsync();
        });
    }

    [RelayCommand]
    private void Elevate() => Backend.RestartElevated();

    [RelayCommand]
    private async Task PairAsync()
    {
        await Run(async () =>
        {
            var result = await Backend.Admin.CallAsync<PairResult>("pairCollector", new PairRequest { Name = PairName, ReceiverHost = PairHost });
            var dialog = new SaveFileDialog
            {
                Title = "Zapisz plik parowania kolektora", Filter = "Plik parowania DNS Monitor Pro (*.dnsmpair)|*.dnsmpair",
                FileName = $"{PairName}.dnsmpair", AddExtension = true,
            };
            string saved = "(nie zapisano — sparuj ponownie, aby wygenerować nowy plik)";
            if (dialog.ShowDialog() == true)
            {
                File.WriteAllText(dialog.FileName, result.BundleJson);
                saved = dialog.FileName;
            }
            PairResult = $"Plik parowania: {saved}\nHasło parowania (wyświetlane tylko raz): {result.Passphrase}\n" +
                         "Przenieś plik na serwer DNS i podaj hasło w instalatorze kolektora. Hasło przekaż innym kanałem niż plik.";
            await LoadAsync();
            await _main.RefreshStatusAsync();
        });
    }

    [RelayCommand]
    private async Task RevokeAsync()
    {
        if (SelectedCollector == null) return;
        if (MessageBox.Show($"Odwołać kolektor „{SelectedCollector.Name}”? Przestanie on dostarczać dane do czasu ponownego sparowania.",
                "DNS Monitor Pro", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await Run(async () =>
        {
            await Backend.Admin.CallAsync<string>("revokeCollector", new IdRequest { Id = SelectedCollector.Id });
            await LoadAsync();
        });
    }

    [RelayCommand]
    private async Task BackupAsync()
    {
        await Run(async () =>
        {
            string path = await Backend.Admin.CallAsync<string>("backupNow", timeoutMs: 3_600_000);
            await LoadAsync();
            Message = "Wykonano kopię zapasową: " + path;
        });
    }

    [RelayCommand]
    private async Task RetentionAsync()
    {
        await Run(async () =>
        {
            long deleted = await Backend.Admin.CallAsync<long>("runRetention", timeoutMs: 3_600_000);
            await LoadAsync();
            Message = $"Retencja zakończona. Usunięto zdarzeń: {deleted:N0}.";
        });
    }
}
