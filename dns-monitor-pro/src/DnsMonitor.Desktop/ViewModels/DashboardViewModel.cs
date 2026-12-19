using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DnsMonitor.Data;
using DnsMonitor.Desktop.Services;
using DnsMonitor.Shared;
using OxyPlot;

namespace DnsMonitor.Desktop.ViewModels;

public partial class DashboardViewModel : PageViewModel
{
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private int _tick;
    private bool _loading;
    private List<TimePoint> _perSecond = new(), _perHour = new();
    private List<TopItem> _topClients = new(), _topDomains = new();

    public override string Title => "Dashboard";
    public override string Glyph => "\uE80F";

    [ObservableProperty] private string _qpsNow = "0";
    [ObservableProperty] private string _queries24h = "—";
    [ObservableProperty] private string _errors24h = "—";
    [ObservableProperty] private string _uniqueDomains24h = "—";
    [ObservableProperty] private string _activeClients24h = "—";
    [ObservableProperty] private string _openAlerts = "—";
    [ObservableProperty] private string _databaseInfo = "—";
    [ObservableProperty] private PlotModel? _perSecondChart;
    [ObservableProperty] private PlotModel? _perHourChart;
    [ObservableProperty] private PlotModel? _topClientsChart;
    [ObservableProperty] private PlotModel? _topDomainsChart;

    public ObservableCollection<CollectorStatus> Collectors { get; } = new();

    public DashboardViewModel(Backend backend, MainViewModel main) : base(backend)
    {
        _main = main;
        _timer.Tick += async (_, _) => await RefreshAsync();
        _main.StatusChanged += OnStatus;
    }

    private void OnStatus(ServiceStatus? status)
    {
        if (!IsActive) return;
        Collectors.Clear();
        if (status == null)
        {
            DatabaseInfo = "—";
            return;
        }
        foreach (var c in status.Collectors) Collectors.Add(c);
        DatabaseInfo = $"{Fmt.Number(status.EventsStored)} zapytań · {Fmt.Bytes(status.DatabaseBytes)} · wolne {Fmt.Bytes(status.DiskFreeBytes)} · retencja {status.RetentionDays} dni";
    }

    protected override void OnActivated()
    {
        _tick = 0;
        OnStatus(_main.Status);
        _timer.Start();
        _ = RefreshAsync();
    }

    protected override void OnDeactivated() => _timer.Stop();

    public override void OnThemeChanged() => BuildCharts(all: true);

    [RelayCommand]
    private void ShowAlerts() => _main.Navigate<AlertsViewModel>();

    private async Task RefreshAsync()
    {
        if (_loading || !Backend.HasDatabase) return;
        _loading = true;
        bool full = _tick++ % 5 == 0;
        await Run(async () =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var stats = Backend.Stats;
            _perSecond = await Task.Run(() => stats.Timeline(now - 5 * 60_000, now, 1000));
            var lastSeconds = _perSecond.Where(p => p.TimestampMs >= now - 6000 && p.TimestampMs < now - 1000).ToList();
            QpsNow = lastSeconds.Count == 0 ? "0" : (lastSeconds.Sum(p => p.Total) / 5.0).ToString("0.#");
            if (full)
            {
                var (summary, hours, clients, domains, alerts) = await Task.Run(() => (
                    stats.Summary(now - 86_400_000, now),
                    stats.Timeline(now - 86_400_000, now, 3_600_000),
                    stats.TopClients(now - 3_600_000, now, 8),
                    stats.TopDomains(now - 3_600_000, now, 8),
                    Backend.AdminData.OpenAlertCount()));
                Queries24h = Fmt.Number(summary.Total);
                Errors24h = summary.Total == 0 ? "0" : $"{Fmt.Number(summary.Errors)} ({(double)summary.Errors / summary.Total:P1})";
                UniqueDomains24h = Fmt.Number(summary.UniqueDomains);
                ActiveClients24h = Fmt.Number(summary.ActiveClients);
                OpenAlerts = Fmt.Number(alerts);
                _perHour = hours;
                _topClients = clients;
                _topDomains = domains;
            }
            BuildCharts(full);
            Message = "";
        }, busy: false);
        _loading = false;
    }

    private void BuildCharts(bool all)
    {
        PerSecondChart = Charts.Timeline(_perSecond, "HH:mm:ss", "zapytań/s", showErrors: false);
        if (!all) return;
        PerHourChart = Charts.Timeline(_perHour, "HH:mm", "zapytań/godz.");
        TopClientsChart = Charts.TopBars(_topClients);
        TopDomainsChart = Charts.TopBars(_topDomains);
    }
}
