using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DnsMonitor.Data;
using DnsMonitor.Desktop.Services;
using Microsoft.Win32;

namespace DnsMonitor.Desktop.ViewModels;

public partial class HistoryViewModel : PageViewModel
{
    private readonly Stack<PageCursor?> _previous = new();
    private PageCursor? _current, _next;
    private EventFilter _filter = new();
    private CancellationTokenSource? _cts;

    public override string Title => "Historia";
    public override string Glyph => "\uE81C";

    public RangeSelector Range { get; } = new(1);
    public ObservableCollection<EventRow> Rows { get; } = new();
    public List<Option<int?>> Types { get; } = TypeOptions.All();
    public List<Option<string?>> Statuses { get; } = new()
    {
        new("Każdy status", null), new("Poprawne (NOERROR)", "ok"), new("Błędy", "error"), new("Bez odpowiedzi / nieznany", "unknown"),
    };
    public List<int> PageSizes { get; } = new() { 100, 250, 500, 1000 };

    [ObservableProperty] private string _filterIp = "";
    [ObservableProperty] private string _filterComputer = "";
    [ObservableProperty] private string _filterDomain = "";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private Option<int?> _selectedType;
    [ObservableProperty] private Option<string?> _selectedStatus;
    [ObservableProperty] private bool _onlyUnidentified;
    [ObservableProperty] private int _pageSize = 250;
    [ObservableProperty] private int _pageNumber = 1;
    [ObservableProperty] private string _resultText = "";
    [ObservableProperty] private bool _hasNext;
    [ObservableProperty] private bool _hasPrevious;

    public HistoryViewModel(Backend backend) : base(backend)
    {
        _selectedType = Types[0];
        _selectedStatus = Statuses[0];
    }

    protected override void OnActivated()
    {
        if (Rows.Count == 0) _ = SearchAsync();
    }

    private static string? Nz(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private EventFilter BuildFilter()
    {
        var (from, to) = Range.Get();
        return new EventFilter
        {
            FromMs = from, ToMs = to, ClientIp = Nz(FilterIp), Computer = Nz(FilterComputer), Domain = Nz(FilterDomain), Search = Nz(Search),
            QType = SelectedType?.Value, Status = SelectedStatus?.Value, OnlyUnidentified = OnlyUnidentified,
        };
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        await Run(async () =>
        {
            _filter = BuildFilter();
            _previous.Clear();
            _current = null;
            PageNumber = 1;
            await LoadPageAsync();
            await CountAsync();
        });
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private void Clear()
    {
        FilterIp = FilterComputer = FilterDomain = Search = "";
        SelectedType = Types[0];
        SelectedStatus = Statuses[0];
        OnlyUnidentified = false;
    }

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (!HasNext) return;
        await Run(async () =>
        {
            _previous.Push(_current);
            _current = _next;
            PageNumber++;
            await LoadPageAsync();
        });
    }

    [RelayCommand]
    private async Task PreviousPageAsync()
    {
        if (_previous.Count == 0) return;
        await Run(async () =>
        {
            _current = _previous.Pop();
            PageNumber--;
            await LoadPageAsync();
        });
    }

    [RelayCommand]
    private async Task FirstPageAsync()
    {
        await Run(async () =>
        {
            _previous.Clear();
            _current = null;
            PageNumber = 1;
            await LoadPageAsync();
        });
    }

    private async Task LoadPageAsync()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var events = Backend.Events;
        var (filter, size, cursor) = (_filter, PageSize, _current);
        var page = await Task.Run(() => events.Search(filter, size, cursor, ct), ct);
        Rows.Clear();
        foreach (var r in page.Rows) Rows.Add(r);
        _next = page.Next;
        HasNext = page.HasMore;
        HasPrevious = _previous.Count > 0;
        Message = page.Rows.Count == 0 ? "Brak wyników dla podanych filtrów." : "";
    }

    private async Task CountAsync()
    {
        const long cap = 1_000_000;
        ResultText = "Liczenie wyników…";
        var ct = _cts!.Token;
        var events = Backend.Events;
        var filter = _filter;
        long n = await Task.Run(() => events.Count(filter, cap, ct), ct);
        ResultText = n >= cap ? $"Wyników: ponad {cap:N0}" : $"Wyników: {n:N0}";
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Eksport historii DNS do CSV", Filter = "Plik CSV (*.csv)|*.csv", FileName = $"dns-historia-{DateTime.Now:yyyyMMdd-HHmm}.csv", AddExtension = true,
        };
        if (dialog.ShowDialog() != true) return;
        await Run(async () =>
        {
            var filter = BuildFilter();
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var events = Backend.Events;
            var progress = new Progress<long>(n => Message = $"Eksportowanie… {n:N0} wierszy");
            long total = await Task.Run(() => events.ExportCsv(filter, dialog.FileName, progress: n => ((IProgress<long>)progress).Report(n), ct: ct), ct);
            await Task.Delay(50, CancellationToken.None);
            Message = $"Wyeksportowano {total:N0} wierszy do pliku {dialog.FileName}";
        });
    }
}
