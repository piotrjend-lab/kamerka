using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DnsMonitor.Data;
using DnsMonitor.Desktop.Services;

namespace DnsMonitor.Desktop.ViewModels;

public sealed class ComputerItem(ComputerRow row)
{
    public string Name => row.Name;
    public string Fqdn => row.Fqdn ?? "";
    public string Os => row.Os ?? "";
    public string Source => row.Source;
    public string CurrentIps => string.IsNullOrEmpty(row.CurrentIps) ? "—" : row.CurrentIps;
    public string FirstSeen => Fmt.Time(row.FirstSeen);
    public string LastSeen => Fmt.Time(row.LastSeen);
}

public sealed class AssignmentItem(AssignmentRow row)
{
    public string Ip => row.Ip;
    public string Computer => row.Confirmed && row.Computer != null ? row.Computer : EventRow.UnknownComputer;
    public string Candidate => row.Confirmed ? "" : row.CandidateName ?? "";
    public string Status => row.Confirmed ? "Potwierdzona" : "Niepotwierdzona";
    public string Source => row.Source;
    public string Mac => row.Mac ?? "";
    public string ValidFrom => Fmt.Time(row.ValidFrom);
    public string LastVerified => Fmt.Time(row.LastVerified);
    public string ValidTo => row.ValidTo == null ? "trwa" : Fmt.Time(row.ValidTo);
}

public partial class ComputersViewModel : PageViewModel
{
    public override string Title => "Komputery";
    public override string Glyph => "\uE7F4";

    public ObservableCollection<ComputerItem> Computers { get; } = new();
    public ObservableCollection<AssignmentItem> Assignments { get; } = new();

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _summary = "";

    public ComputersViewModel(Backend backend) : base(backend) { }

    protected override void OnActivated() => _ = RefreshAsync();

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (!Backend.HasDatabase) return;
        await Run(async () =>
        {
            var data = Backend.AdminData;
            string? search = string.IsNullOrWhiteSpace(Search) ? null : Search.Trim();
            var (computers, assignments) = await Task.Run(() => (data.Computers(), data.Assignments(search)));
            Computers.Clear();
            foreach (var c in computers.Where(c => search == null || c.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                                                   || (c.CurrentIps?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)))
                Computers.Add(new ComputerItem(c));
            Assignments.Clear();
            foreach (var a in assignments) Assignments.Add(new AssignmentItem(a));
            Summary = $"Zidentyfikowane komputery: {computers.Count}. Wpisy historii przypisań: {Assignments.Count}.";
            Message = "";
        });
    }
}
