using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Media;
using DnsMonitor.Data;
using DnsMonitor.Shared;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;

namespace DnsMonitor.Desktop.Services;

/// <summary>Preferencje interfejsu bieżącego użytkownika (motyw). Nie wymagają uprawnień administratora.</summary>
public sealed class UserPrefs
{
    public string Theme { get; set; } = "Dark";

    public static string Directory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DnsMonitorPro");
    private static string FilePath => Path.Combine(Directory, "ui.json");

    public static UserPrefs Load()
    {
        try { return JsonFile.Load<UserPrefs>(FilePath); }
        catch (Exception) { return new UserPrefs(); }
    }

    public void Save()
    {
        try { JsonFile.Save(FilePath, this); }
        catch (Exception ex) { Serilog.Log.Warning("Nie udało się zapisać preferencji: {Error}", ex.Message); }
    }
}

public static class ThemeService
{
    public static event Action? Changed;
    public static string Current { get; private set; } = "Dark";

    public static void Apply(string theme)
    {
        bool dark = !string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase);
        Current = dark ? "Dark" : "Light";
        var app = Application.Current;
        app.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
        var dictionaries = app.Resources.MergedDictionaries;
        var palette = new ResourceDictionary { Source = new Uri($"Themes/{Current}.xaml", UriKind.Relative) };
        for (int i = 0; i < dictionaries.Count; i++)
        {
            // Dokładne dopasowanie do własnej palety: słownik motywu Fluent dodawany przez WPF (…/Fluent.Dark.xaml)
            // ma podobną nazwę i nie może zostać podmieniony.
            var src = dictionaries[i].Source?.OriginalString ?? "";
            if (src.Equals("Themes/Dark.xaml", StringComparison.OrdinalIgnoreCase) || src.Equals("Themes/Light.xaml", StringComparison.OrdinalIgnoreCase))
            {
                dictionaries[i] = palette;
                Changed?.Invoke();
                return;
            }
        }
        dictionaries.Insert(0, palette);
        Changed?.Invoke();
    }

    public static OxyColor Color(string key)
    {
        var c = Application.Current.TryFindResource(key) is Color color ? color : Colors.Gray;
        return OxyColor.FromArgb(c.A, c.R, c.G, c.B);
    }
}

/// <summary>Dostęp do danych: baza tylko do odczytu + kanał administracyjny usługi.</summary>
public sealed class Backend
{
    public AdminClient Admin { get; } = new();
    public string? DatabasePath { get; private set; }
    public string? DatabaseError { get; private set; }

    public EventQuery Events => new(RequirePath());
    public StatsQuery Stats => new(RequirePath());
    public AdminQuery AdminData => new(RequirePath());
    public bool HasDatabase => DatabasePath != null && DatabaseError == null;

    private string RequirePath() => DatabasePath ?? throw new InvalidOperationException(DatabaseError ?? "Baza danych jest niedostępna.");

    /// <summary>Ustala lokalizację bazy: z usługi, a gdy ta nie odpowiada — z pliku ustawień.</summary>
    public void Resolve(ServiceStatus? status)
    {
        string? path = status?.DatabasePath;
        if (string.IsNullOrEmpty(path))
        {
            try
            {
                var settings = JsonFile.Load<ReceiverSettings>(ReceiverSettings.DefaultPath);
                path = settings.DatabasePath;
            }
            catch (Exception ex)
            {
                DatabaseError = "Nie można odczytać konfiguracji odbiornika: " + ex.Message;
                return;
            }
        }
        if (!File.Exists(path))
        {
            DatabasePath = null;
            DatabaseError = $"Nie znaleziono bazy danych ({path}). Sprawdź, czy usługa odbiornika jest zainstalowana i uruchomiona.";
            return;
        }
        try
        {
            using var conn = Database.OpenRead(path);
            Database.Scalar(conn, "SELECT 1");
            DatabasePath = path;
            DatabaseError = null;
        }
        catch (Exception ex)
        {
            DatabasePath = null;
            DatabaseError = $"Brak dostępu do bazy danych ({path}): {ex.Message}. Dostęp mają administratorzy oraz członkowie grupy „{AppPaths.OperatorsGroup}”.";
        }
    }

    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static void RestartElevated()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Użytkownik anulował monit UAC.
        }
    }
}

public static class Fmt
{
    public static string Time(long? ms) => ms == null ? "—" : DateTimeOffset.FromUnixTimeMilliseconds(ms.Value).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");

    public static string Bytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return $"{v:0.##} {units[u]}";
    }

    public static string Number(long n) => n.ToString("N0");
}

/// <summary>Wykresy OxyPlot w kolorach bieżącego motywu.</summary>
public static class Charts
{
    private static PlotModel Base()
    {
        var text = ThemeService.Color("ChartTextColor");
        return new PlotModel
        {
            TextColor = text,
            PlotAreaBorderColor = ThemeService.Color("ChartGridColor"),
            PlotAreaBorderThickness = new OxyThickness(0, 0, 0, 1),
            Background = OxyColors.Transparent,
            Padding = new OxyThickness(4, 8, 12, 4),
        };
    }

    public static PlotModel Timeline(IReadOnlyList<TimePoint> points, string timeFormat, string valueTitle, bool showErrors = true, double scale = 1)
    {
        var model = Base();
        var grid = ThemeService.Color("ChartGridColor");
        var text = ThemeService.Color("ChartTextColor");
        model.Axes.Add(new DateTimeAxis
        {
            Position = AxisPosition.Bottom, StringFormat = timeFormat, MajorGridlineStyle = LineStyle.None, TicklineColor = grid,
            AxislineColor = grid, TextColor = text, IsZoomEnabled = false, IsPanEnabled = false,
        });
        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Left, Minimum = 0, MajorGridlineStyle = LineStyle.Solid, MajorGridlineColor = grid, TicklineColor = grid,
            AxislineColor = grid, TextColor = text, Title = valueTitle, TitleColor = text, IsZoomEnabled = false, IsPanEnabled = false,
            MinimumPadding = 0, MaximumPadding = 0.1, AbsoluteMinimum = 0,
        });
        var color = ThemeService.Color("ChartSeriesColor");
        var total = new AreaSeries
        {
            Color = color, Fill = OxyColor.FromAColor(50, color), StrokeThickness = 1.5, Title = "Zapytania",
            TrackerFormatString = "{2:yyyy-MM-dd HH:mm:ss}\nZapytania: {4:N0}",
        };
        foreach (var p in points) total.Points.Add(new DataPoint(DateTimeAxis.ToDouble(p.LocalTime), p.Total * scale));
        model.Series.Add(total);
        if (showErrors && points.Any(p => p.Errors > 0))
        {
            var errors = new LineSeries
            {
                Color = ThemeService.Color("ChartSeries2Color"), StrokeThickness = 1.5, Title = "Błędy",
                TrackerFormatString = "{2:yyyy-MM-dd HH:mm:ss}\nBłędy: {4:N0}",
            };
            foreach (var p in points) errors.Points.Add(new DataPoint(DateTimeAxis.ToDouble(p.LocalTime), p.Errors * scale));
            model.Series.Add(errors);
            model.Legends.Add(new OxyPlot.Legends.Legend
            {
                LegendPosition = OxyPlot.Legends.LegendPosition.TopRight, LegendOrientation = OxyPlot.Legends.LegendOrientation.Horizontal,
                LegendTextColor = text, LegendBorderThickness = 0, LegendPlacement = OxyPlot.Legends.LegendPlacement.Inside,
            });
        }
        return model;
    }

    public static PlotModel TopBars(IReadOnlyList<TopItem> items)
    {
        var model = Base();
        var grid = ThemeService.Color("ChartGridColor");
        var text = ThemeService.Color("ChartTextColor");
        var ordered = items.Reverse().ToList(); // największy na górze
        var categories = new CategoryAxis
        {
            Position = AxisPosition.Left, TextColor = text, TicklineColor = grid, AxislineColor = grid, GapWidth = 0.35,
            IsZoomEnabled = false, IsPanEnabled = false,
        };
        foreach (var i in ordered) categories.Labels.Add(i.Name.Length > 38 ? i.Name[..37] + "…" : i.Name);
        model.Axes.Add(categories);
        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Bottom, Minimum = 0, AbsoluteMinimum = 0, MajorGridlineStyle = LineStyle.Solid, MajorGridlineColor = grid,
            TicklineColor = grid, AxislineColor = grid, TextColor = text, IsZoomEnabled = false, IsPanEnabled = false, MaximumPadding = 0.12,
        });
        var series = new BarSeries
        {
            FillColor = ThemeService.Color("ChartSeriesColor"), StrokeThickness = 0, LabelPlacement = LabelPlacement.Outside,
            LabelFormatString = "{0:N0}", TextColor = text, TrackerFormatString = "{1}: {2:N0}",
        };
        foreach (var i in ordered) series.Items.Add(new BarItem(i.Total));
        model.Series.Add(series);
        return model;
    }
}
