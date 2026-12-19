using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using DnsMonitor.Desktop.Services;
using DnsMonitor.Shared;
using Serilog;

namespace DnsMonitor.Desktop.ViewModels;

/// <summary>Baza dla stron: stan zajętości, komunikat i bezpieczne wykonywanie operacji w tle.</summary>
public abstract partial class PageViewModel : ObservableObject
{
    protected Backend Backend { get; }
    public abstract string Title { get; }
    public abstract string Glyph { get; }

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _message = "";
    public bool IsActive { get; private set; }

    protected PageViewModel(Backend backend) => Backend = backend;

    public void Activate()
    {
        IsActive = true;
        OnActivated();
    }

    public void Deactivate()
    {
        IsActive = false;
        OnDeactivated();
    }

    protected virtual void OnActivated() { }
    protected virtual void OnDeactivated() { }
    public virtual void OnThemeChanged() { }

    /// <summary>Wykonuje operację, pokazując błąd w pasku komunikatu zamiast przerywać pracę aplikacji.</summary>
    protected async Task Run(Func<Task> action, bool busy = true)
    {
        if (busy) IsBusy = true;
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            Message = "Anulowano.";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Błąd operacji na stronie {Page}.", Title);
            Message = "Błąd: " + ex.Message;
        }
        finally
        {
            if (busy) IsBusy = false;
        }
    }
}

public sealed record Option<T>(string Label, T Value)
{
    public override string ToString() => Label;
}

/// <summary>Wybór zakresu czasu: gotowe okresy albo zakres niestandardowy.</summary>
public partial class RangeSelector : ObservableObject
{
    public ObservableCollection<Option<TimeSpan?>> Options { get; } = new()
    {
        new("1 godzina", TimeSpan.FromHours(1)),
        new("24 godziny", TimeSpan.FromHours(24)),
        new("7 dni", TimeSpan.FromDays(7)),
        new("30 dni", TimeSpan.FromDays(30)),
        new("90 dni", TimeSpan.FromDays(90)),
        new("180 dni", TimeSpan.FromDays(180)),
        new("Zakres niestandardowy", null),
    };

    [ObservableProperty] private Option<TimeSpan?> _selected;
    [ObservableProperty] private bool _isCustom;
    [ObservableProperty] private DateTime _fromDate = DateTime.Today;
    [ObservableProperty] private DateTime _toDate = DateTime.Today;
    [ObservableProperty] private string _fromTime = "00:00";
    [ObservableProperty] private string _toTime = "23:59";

    public event Action? Changed;

    public RangeSelector(int defaultIndex = 1) => _selected = Options[defaultIndex];

    partial void OnSelectedChanged(Option<TimeSpan?> value)
    {
        IsCustom = value?.Value == null;
        if (!IsCustom) Changed?.Invoke();
    }

    /// <summary>Zwraca zakres [od, do) w milisekundach Unix. Rzuca wyjątek z czytelnym komunikatem przy błędnych danych.</summary>
    public (long FromMs, long ToMs) Get()
    {
        if (Selected?.Value is { } span)
        {
            var now = DateTimeOffset.Now;
            return (now.Subtract(span).ToUnixTimeMilliseconds(), now.AddSeconds(1).ToUnixTimeMilliseconds());
        }
        var from = FromDate.Date + ParseTime(FromTime, "początku");
        var to = ToDate.Date + ParseTime(ToTime, "końca") + TimeSpan.FromMinutes(1);
        if (to <= from) throw new InvalidOperationException("Koniec zakresu musi być późniejszy niż początek.");
        return (new DateTimeOffset(from).ToUnixTimeMilliseconds(), new DateTimeOffset(to).ToUnixTimeMilliseconds());
    }

    private static TimeSpan ParseTime(string text, string which)
    {
        if (TimeSpan.TryParseExact(text.Trim(), new[] { @"h\:mm", @"hh\:mm", @"hh\:mm\:ss" }, CultureInfo.InvariantCulture, out var t)) return t;
        throw new InvalidOperationException($"Nieprawidłowa godzina {which} zakresu (oczekiwany format GG:MM).");
    }
}

public static class TypeOptions
{
    public static List<Option<int?>> All()
    {
        var list = new List<Option<int?>> { new("Wszystkie typy", null) };
        foreach (var name in new[] { "A", "AAAA", "PTR", "CNAME", "MX", "TXT", "SRV", "NS", "SOA", "HTTPS", "SVCB", "NULL", "ANY" })
            list.Add(new(name, DnsNames.ParseType(name)));
        return list;
    }
}
