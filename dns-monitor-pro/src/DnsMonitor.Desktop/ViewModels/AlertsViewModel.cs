using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DnsMonitor.Data;
using DnsMonitor.Desktop.Services;
using DnsMonitor.Shared;

namespace DnsMonitor.Desktop.ViewModels;

public sealed class AlertReason
{
    public string Rule { get; set; } = "";
    public string Description { get; set; } = "";
    public double Value { get; set; }
    public double Threshold { get; set; }
    public List<string> Examples { get; set; } = new();
    public string ExamplesText => Examples.Count == 0 ? "" : "Przykłady: " + string.Join(", ", Examples);
    public bool HasExamples => Examples.Count > 0;
}

public sealed class AlertItem
{
    public required AlertRow Row { get; init; }
    public List<AlertReason> Reasons { get; init; } = new();
    public string SeverityText => Row.Severity switch { 3 => "Wysokie", 2 => "Podejrzane", _ => "Obserwacja" };
    public string Time => Fmt.Time(Row.Updated);
    public string Window => $"{Fmt.Time(Row.WindowFrom)} – {Fmt.Time(Row.WindowTo)}";
    public string ComputerText => string.IsNullOrEmpty(Row.Computer) ? EventRow.UnknownComputer : Row.Computer;
    public string StateText => Row.Acknowledged ? $"Potwierdzony przez {Row.AckBy} ({Fmt.Time(Row.AckAt)})" : "Nowy";
    public string Explanation => Row.Severity switch
    {
        1 => "Pojedyncza przesłanka — wpis informacyjny. Sama w sobie nie świadczy o zagrożeniu.",
        2 => "Kilka niezależnych przesłanek wystąpiło jednocześnie. Aktywność warta sprawdzenia; nie jest to potwierdzenie złośliwego działania.",
        _ => "Wiele niezależnych przesłanek jednocześnie. Zalecana pilna weryfikacja komputera; alert nie przesądza o złośliwym charakterze ruchu.",
    };
}

public partial class AlertsViewModel : PageViewModel
{
    public override string Title => "Bezpieczeństwo";
    public override string Glyph => "\uE83D";

    public ObservableCollection<AlertItem> Alerts { get; } = new();
    public RangeSelector Range { get; } = new(2);

    [ObservableProperty] private AlertItem? _selected;
    [ObservableProperty] private bool _showAcknowledged;
    [ObservableProperty] private string _summary = "";

    public AlertsViewModel(Backend backend) : base(backend)
    {
        Range.Changed += () => { if (IsActive) _ = RefreshAsync(); };
    }

    protected override void OnActivated() => _ = RefreshAsync();

    partial void OnShowAcknowledgedChanged(bool value)
    {
        if (IsActive) _ = RefreshAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (!Backend.HasDatabase) return;
        await Run(async () =>
        {
            var (from, _) = Range.Get();
            var data = Backend.AdminData;
            bool all = ShowAcknowledged;
            var rows = await Task.Run(() => data.Alerts(from, all));
            long? keep = Selected?.Row.Id;
            Alerts.Clear();
            foreach (var r in rows)
            {
                List<AlertReason> reasons;
                try { reasons = JsonSerializer.Deserialize<List<AlertReason>>(r.Reasons) ?? new(); }
                catch (JsonException) { reasons = new(); }
                Alerts.Add(new AlertItem { Row = r, Reasons = reasons });
            }
            Selected = Alerts.FirstOrDefault(a => a.Row.Id == keep) ?? Alerts.FirstOrDefault();
            Summary = Alerts.Count == 0 ? "Brak alertów w wybranym zakresie." : $"Alertów: {Alerts.Count} (w tym niepotwierdzonych: {Alerts.Count(a => !a.Row.Acknowledged)})";
            Message = "";
        });
    }

    [RelayCommand]
    private async Task AcknowledgeAsync()
    {
        if (Selected == null || Selected.Row.Acknowledged) return;
        await Run(async () =>
        {
            await Backend.Admin.CallAsync<string>("ackAlert", new IdRequest { Id = Selected.Row.Id });
            await RefreshAsync();
        });
    }
}
