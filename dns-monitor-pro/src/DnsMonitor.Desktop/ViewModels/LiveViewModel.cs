using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DnsMonitor.Data;
using DnsMonitor.Desktop.Services;

namespace DnsMonitor.Desktop.ViewModels;

/// <summary>
/// Podgląd na żywo. Nowe wiersze są pobierane porcjami co 500 ms (po identyfikatorze wiersza) i dokładane
/// do kolekcji o ograniczonej wielkości; tabela jest wirtualizowana, więc nie jest przebudowywana w całości.
/// </summary>
public partial class LiveViewModel : PageViewModel
{
    private const int MaxRows = 5000;
    private const int MaxPerTick = 400;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _filterDebounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly Queue<(long Tick, int Count)> _rateWindow = new();
    private long _lastId = -1;
    private bool _polling;
    private Func<EventRow, bool> _predicate = _ => true;

    public override string Title => "DNS Live";
    public override string Glyph => "\uE9D9";

    public ObservableCollection<EventRow> Rows { get; } = new();
    public List<Option<int?>> Types { get; } = TypeOptions.All();

    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string _filterIp = "";
    [ObservableProperty] private string _filterComputer = "";
    [ObservableProperty] private string _filterDomain = "";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private Option<int?> _selectedType;
    [ObservableProperty] private string _qpsText = "0 zapytań/s";
    [ObservableProperty] private string _countText = "";
    [ObservableProperty] private string _pauseText = "Pauza";

    public LiveViewModel(Backend backend) : base(backend)
    {
        _selectedType = Types[0];
        _timer.Tick += async (_, _) => await PollAsync();
        _filterDebounce.Tick += async (_, _) =>
        {
            _filterDebounce.Stop();
            await ReloadAsync();
        };
    }

    protected override void OnActivated()
    {
        _timer.Start();
        _ = ReloadAsync();
    }

    protected override void OnDeactivated() => _timer.Stop();

    partial void OnFilterIpChanged(string value) => FilterChanged();
    partial void OnFilterComputerChanged(string value) => FilterChanged();
    partial void OnFilterDomainChanged(string value) => FilterChanged();
    partial void OnSearchChanged(string value) => FilterChanged();
    partial void OnSelectedTypeChanged(Option<int?> value) => FilterChanged();

    private void FilterChanged()
    {
        _filterDebounce.Stop();
        _filterDebounce.Start();
    }

    partial void OnIsPausedChanged(bool value)
    {
        PauseText = value ? "Wznów" : "Pauza";
        if (!value) _ = ReloadAsync();
    }

    [RelayCommand]
    private void TogglePause() => IsPaused = !IsPaused;

    [RelayCommand]
    private void ClearFilters()
    {
        FilterIp = FilterComputer = FilterDomain = Search = "";
        SelectedType = Types[0];
    }

    private EventFilter BuildFilter() => new()
    {
        FromMs = DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeMilliseconds(),
        ClientIp = Nz(FilterIp), Computer = Nz(FilterComputer), Domain = Nz(FilterDomain), Search = Nz(Search), QType = SelectedType?.Value,
    };

    private static string? Nz(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Predykat w pamięci odpowiadający filtrom SQL — stosowany do wierszy napływających na żywo.</summary>
    private Func<EventRow, bool> BuildPredicate()
    {
        string? ip = Nz(FilterIp), computer = Nz(FilterComputer), domain = Nz(FilterDomain), search = Nz(Search);
        int? type = SelectedType?.Value;
        Regex? ipRx = ip == null ? null : Wildcard(ip, anchorStart: true, anchorEnd: System.Net.IPAddress.TryParse(ip, out _) && ip.Count(c => c == '.') is 3 or 0);
        Regex? domainRx = domain == null ? null : Wildcard(domain, false, false);
        return r =>
        {
            if (type.HasValue && r.QType != type.Value) return false;
            if (ipRx != null && !ipRx.IsMatch(r.ClientIp)) return false;
            if (domainRx != null && !domainRx.IsMatch(r.Domain)) return false;
            if (computer != null && (r.Computer == null || !r.Computer.Contains(computer, StringComparison.OrdinalIgnoreCase))) return false;
            if (search != null && !(r.Domain.Contains(search, StringComparison.OrdinalIgnoreCase) || r.ClientIp.Contains(search, StringComparison.OrdinalIgnoreCase)
                                    || (r.Computer?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))) return false;
            return true;
        };
    }

    private static Regex Wildcard(string pattern, bool anchorStart, bool anchorEnd) =>
        new((anchorStart ? "^" : "") + Regex.Escape(pattern).Replace("\\*", ".*") + (anchorEnd ? "$" : ""), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private async Task ReloadAsync()
    {
        if (!Backend.HasDatabase || !IsActive) return;
        await Run(async () =>
        {
            var filter = BuildFilter();
            _predicate = BuildPredicate();
            var events = Backend.Events;
            var (page, maxId) = await Task.Run(() => (events.Search(filter, 500), events.MaxEventId()));
            Rows.Clear();
            foreach (var r in page.Rows) Rows.Add(r);
            _lastId = maxId;
            UpdateCount();
            Message = "";
        }, busy: false);
    }

    private async Task PollAsync()
    {
        if (_polling || !Backend.HasDatabase || _lastId < 0) return;
        _polling = true;
        try
        {
            var events = Backend.Events;
            long after = _lastId;
            var fresh = await Task.Run(() => events.ReadAfter(after, 5000));
            long tick = Environment.TickCount64;
            _rateWindow.Enqueue((tick, fresh.Count));
            while (_rateWindow.Count > 0 && tick - _rateWindow.Peek().Tick > 5000) _rateWindow.Dequeue();
            double seconds = Math.Max(1, (tick - _rateWindow.Peek().Tick) / 1000.0 + 0.5);
            QpsText = $"{_rateWindow.Sum(x => x.Count) / seconds:0.#} zapytań/s";
            if (fresh.Count == 0) return;
            _lastId = fresh[^1].Id;
            if (IsPaused) return;

            var matching = fresh.Where(_predicate).ToList();
            // Przy bardzo dużym ruchu pokazujemy najnowsze wiersze z porcji; licznik zapytań/s pozostaje dokładny.
            foreach (var row in matching.Skip(Math.Max(0, matching.Count - MaxPerTick))) Rows.Insert(0, row);
            while (Rows.Count > MaxRows) Rows.RemoveAt(Rows.Count - 1);
            UpdateCount();
        }
        catch (Exception ex)
        {
            Message = "Błąd odczytu: " + ex.Message;
        }
        finally
        {
            _polling = false;
        }
    }

    private void UpdateCount() => CountText = $"Wyświetlane wiersze: {Rows.Count:N0} (maks. {MaxRows:N0})";
}
