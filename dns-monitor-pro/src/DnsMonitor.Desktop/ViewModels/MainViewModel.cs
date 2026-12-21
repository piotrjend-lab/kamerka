using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DnsMonitor.Desktop.Services;
using DnsMonitor.Shared;

namespace DnsMonitor.Desktop.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly Backend _backend = new();
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _refreshing;

    public ObservableCollection<PageViewModel> Pages { get; } = new();
    public ObservableCollection<string> Warnings { get; } = new();

    [ObservableProperty] private PageViewModel? _currentPage;
    [ObservableProperty] private string _serviceText = "Łączenie z usługą…";
    [ObservableProperty] private string _collectorText = "";
    [ObservableProperty] private string _rateText = "";
    [ObservableProperty] private bool _serviceOk;
    [ObservableProperty] private bool _collectorOk;
    [ObservableProperty] private bool _hasWarnings;
    [ObservableProperty] private bool _isDark = ThemeService.Current == "Dark";

    public ServiceStatus? Status { get; private set; }
    public event Action<ServiceStatus?>? StatusChanged;

    public MainViewModel()
    {
        Pages.Add(new DashboardViewModel(_backend, this));
        Pages.Add(new LiveViewModel(_backend));
        Pages.Add(new HistoryViewModel(_backend));
        Pages.Add(new StatisticsViewModel(_backend));
        Pages.Add(new AlertsViewModel(_backend));
        Pages.Add(new ComputersViewModel(_backend));
        Pages.Add(new SettingsViewModel(_backend, this));
        ThemeService.Changed += () =>
        {
            IsDark = ThemeService.Current == "Dark";
            foreach (var p in Pages) p.OnThemeChanged();
        };
        _statusTimer.Tick += async (_, _) => await RefreshStatusAsync();
    }

    public async Task StartAsync()
    {
        await RefreshStatusAsync();
        CurrentPage = Pages[0];
        _statusTimer.Start();
    }

    partial void OnCurrentPageChanged(PageViewModel? oldValue, PageViewModel? newValue)
    {
        oldValue?.Deactivate();
        newValue?.Activate();
    }

    public async Task RefreshStatusAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            ServiceStatus? status = null;
            string? error = null;
            try
            {
                status = await _backend.Admin.CallAsync<ServiceStatus>("status", timeoutMs: 8000);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            Status = status;
            if (!_backend.HasDatabase || status == null) await Task.Run(() => _backend.Resolve(status));

            var warnings = new List<string>();
            if (status == null)
            {
                ServiceOk = false;
                ServiceText = "Usługa odbiornika: brak połączenia";
                CollectorOk = false;
                CollectorText = "";
                RateText = "";
                warnings.Add("Usługa odbiornika nie odpowiada — dane nie są zbierane. " + error);
            }
            else
            {
                ServiceOk = true;
                ServiceText = $"Usługa odbiornika: działa (v{status.Version})";
                var active = status.Collectors.Where(c => !c.Revoked).ToList();
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                int online = active.Count(c => c.LastSeenMs != null && now - c.LastSeenMs < 120_000);
                CollectorOk = active.Count > 0 && online == active.Count;
                CollectorText = active.Count == 0 ? "Kolektor: nie sparowano" : $"Kolektory online: {online}/{active.Count}";
                RateText = $"{status.IngestPerSecond:0.#} zapytań/s";
                warnings.AddRange(status.Warnings);
                if (active.Count == 0) warnings.Add("Nie sparowano żadnego kolektora. Przejdź do Ustawień, aby wygenerować plik parowania dla serwera DNS.");
                foreach (var c in active.Where(c => c.SpoolPending > 50_000))
                    warnings.Add($"Kolektor {c.Name} ma {c.SpoolPending:N0} zdarzeń w buforze (nadrabianie zaległości).");
            }
            if (_backend.DatabaseError != null) warnings.Add(_backend.DatabaseError);

            if (!warnings.SequenceEqual(Warnings))
            {
                Warnings.Clear();
                foreach (var w in warnings) Warnings.Add(w);
            }
            HasWarnings = Warnings.Count > 0;
            StatusChanged?.Invoke(status);
        }
        finally
        {
            _refreshing = false;
        }
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        var theme = ThemeService.Current == "Dark" ? "Light" : "Dark";
        ThemeService.Apply(theme);
        var prefs = UserPrefs.Load();
        prefs.Theme = theme;
        prefs.Save();
    }

    public void Navigate<T>() where T : PageViewModel => CurrentPage = Pages.OfType<T>().First();
}
