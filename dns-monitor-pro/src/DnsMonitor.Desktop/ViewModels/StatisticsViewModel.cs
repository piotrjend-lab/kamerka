using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DnsMonitor.Data;
using DnsMonitor.Desktop.Services;
using OxyPlot;

namespace DnsMonitor.Desktop.ViewModels;

public partial class StatisticsViewModel : PageViewModel
{
    private List<TimePoint> _timeline = new(), _activity = new();
    private List<TopItem> _topClients = new(), _topDomains = new();
    private string _timeFormat = "HH:mm", _unit = "zapytań";

    public override string Title => "Statystyki";
    public override string Glyph => "\uE9D2";

    public RangeSelector Range { get; } = new(1);
    /// <summary>0 = automatycznie; pozostałe wartości to długość przedziału w milisekundach.</summary>
    public List<Option<long>> Granularities { get; } = new()
    {
        new("Automatycznie", 0), new("Na sekundę", 1000), new("Na minutę", 60_000), new("Na godzinę", 3_600_000), new("Dziennie", 86_400_000),
    };
    public ObservableCollection<string> Clients { get; } = new();

    [ObservableProperty] private Option<long> _granularity;
    [ObservableProperty] private string _total = "—";
    [ObservableProperty] private string _errors = "—";
    [ObservableProperty] private string _uniqueDomains = "—";
    [ObservableProperty] private string _activeClients = "—";
    [ObservableProperty] private string _timelineTitle = "Zapytania w czasie";
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private string? _selectedClient;
    [ObservableProperty] private PlotModel? _timelineChart;
    [ObservableProperty] private PlotModel? _topClientsChart;
    [ObservableProperty] private PlotModel? _topDomainsChart;
    [ObservableProperty] private PlotModel? _activityChart;

    public StatisticsViewModel(Backend backend) : base(backend)
    {
        _granularity = Granularities[0];
        Range.Changed += () => { if (IsActive) _ = RefreshAsync(); };
    }

    protected override void OnActivated() => _ = RefreshAsync();

    public override void OnThemeChanged() => BuildCharts();

    partial void OnGranularityChanged(Option<long> value)
    {
        if (IsActive) _ = RefreshAsync();
    }

    partial void OnSelectedClientChanged(string? value)
    {
        if (IsActive && value != null) _ = LoadActivityAsync();
    }

    private static readonly long[] AutoBuckets = { 60_000, 300_000, 900_000, 3_600_000, 21_600_000, 86_400_000 };

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (!Backend.HasDatabase) return;
        await Run(async () =>
        {
            var (from, to) = Range.Get();
            long span = to - from;
            long bucket = Granularity.Value;
            var notes = new List<string>();
            if (bucket == 0) bucket = AutoBuckets.FirstOrDefault(b => span / b <= 400, 86_400_000);
            if (bucket == 1000 && span > 3_600_000 + 60_000)
            {
                bucket = 60_000;
                notes.Add("Wykres „na sekundę” jest dostępny dla zakresów do 1 godziny — pokazano dane na minutę.");
            }
            while (span / bucket > 3000)
            {
                bucket = bucket < 3_600_000 ? 3_600_000 : 86_400_000;
                notes.Add("Zakres jest zbyt długi dla wybranej rozdzielczości — zastosowano większy przedział.");
            }
            bool daily = bucket >= 86_400_000;
            long queryBucket = daily ? 3_600_000 : bucket;
            var stats = Backend.Stats;
            var (timeline, summary, clients, domains, known) = await Task.Run(() => (
                stats.Timeline(from, to, queryBucket), stats.Summary(from, to), stats.TopClients(from, to, 20), stats.TopDomains(from, to, 20),
                stats.KnownClients(from, to)));

            // Doby liczone są według czasu lokalnego (agregaty w bazie są w UTC, więc grupujemy godziny po stronie aplikacji).
            _timeline = daily
                ? timeline.GroupBy(p => p.LocalTime.Date)
                    .Select(g => new TimePoint(new DateTimeOffset(g.Key).ToUnixTimeMilliseconds(), g.Sum(p => p.Total), g.Sum(p => p.Errors))).ToList()
                : timeline;
            (_timeFormat, _unit) = bucket switch
            {
                1000 => ("HH:mm:ss", "zapytań/s"),
                < 3_600_000 => (span > 86_400_000 ? "dd.MM HH:mm" : "HH:mm", bucket == 60_000 ? "zapytań/min" : $"zapytań/{bucket / 60_000} min"),
                < 86_400_000 => ("dd.MM HH:mm", bucket == 3_600_000 ? "zapytań/godz." : $"zapytań/{bucket / 3_600_000} godz."),
                _ => ("dd.MM", "zapytań/dzień"),
            };
            TimelineTitle = bucket switch
            {
                1000 => "Zapytania DNS na sekundę",
                60_000 => "Zapytania DNS na minutę",
                3_600_000 => "Zapytania DNS na godzinę",
                >= 86_400_000 => "Zapytania DNS dziennie",
                _ => "Zapytania DNS w czasie",
            };
            _topClients = clients;
            _topDomains = domains;
            Total = Fmt.Number(summary.Total);
            Errors = summary.Total == 0 ? "0" : $"{Fmt.Number(summary.Errors)} ({(double)summary.Errors / summary.Total:P1})";
            UniqueDomains = Fmt.Number(summary.UniqueDomains);
            ActiveClients = Fmt.Number(summary.ActiveClients);
            if (summary.Approximate) notes.Add("Dla długich zakresów liczba unikalnych domen i TOP domen liczone są z agregatów dziennych (pełne doby UTC).");
            if (span > StatsQuery.RawRangeLimitMs) notes.Add("TOP komputerów dla długich zakresów liczony jest z agregatów godzinowych (pełne godziny).");
            Note = string.Join(" ", notes.Distinct());

            var previous = SelectedClient;
            Clients.Clear();
            foreach (var c in known) Clients.Add(c);
            SelectedClient = previous != null && Clients.Contains(previous) ? previous : (clients.FirstOrDefault()?.Name is { } top && Clients.Contains(top) ? top : Clients.FirstOrDefault());
            BuildCharts();
            await LoadActivityAsync();
            Message = summary.Total == 0 ? "Brak danych w wybranym zakresie." : "";
        });
    }

    private async Task LoadActivityAsync()
    {
        if (SelectedClient == null || !Backend.HasDatabase)
        {
            _activity = new();
            ActivityChart = null;
            return;
        }
        await Run(async () =>
        {
            var (from, to) = Range.Get();
            long span = to - from;
            long bucket = span <= 2 * 3_600_000 ? 60_000 : span <= 26 * 3_600_000L ? 300_000 : span <= 31 * 86_400_000L ? 3_600_000 : 86_400_000;
            var stats = Backend.Stats;
            string client = SelectedClient;
            _activity = await Task.Run(() => stats.ClientActivity(client, from, to, bucket));
            ActivityChart = Charts.Timeline(_activity, span > 86_400_000 ? "dd.MM HH:mm" : "HH:mm", "zapytań");
        }, busy: false);
    }

    private void BuildCharts()
    {
        TimelineChart = Charts.Timeline(_timeline, _timeFormat, _unit);
        TopClientsChart = Charts.TopBars(_topClients);
        TopDomainsChart = Charts.TopBars(_topDomains);
        if (_activity.Count > 0) ActivityChart = Charts.Timeline(_activity, "dd.MM HH:mm", "zapytań");
    }
}
