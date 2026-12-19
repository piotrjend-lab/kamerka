using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DnsMonitor.Desktop.ViewModels;

namespace DnsMonitor.Desktop.Services;

/// <summary>
/// Tryb samokontroli interfejsu: <c>DnsMonitorPro.exe --smoke &lt;katalog&gt;</c>.
/// Otwiera okno, przechodzi przez wszystkie strony w obu motywach, zapisuje zrzut każdej strony do PNG oraz raport
/// (wyjątki, błędy wiązań danych, komunikaty błędów stron) i kończy pracę kodem 0 albo 1. Używany w CI na Windows,
/// żeby błędy XAML ujawniały się w testach, a nie u użytkownika.
/// </summary>
public static class SmokeTest
{
    private sealed class BindingErrorListener(List<string> errors) : TraceListener
    {
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            // Znany, nieszkodliwy komunikat z wnętrza szablonu DatePicker motywu Fluent (pole tekstowe tworzone
            // przed dołączeniem do drzewa) — nie pochodzi z widoków aplikacji.
            if (message.Contains("target element is 'DatePickerTextBox'", StringComparison.Ordinal)) return;
            lock (errors) errors.Add(message);
        }
    }

    public static readonly List<string> Errors = new();
    public static bool Active { get; private set; }

    public static void Enable()
    {
        Active = true;
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        PresentationTraceSources.DataBindingSource.Listeners.Add(new BindingErrorListener(Errors));
    }

    public static async Task RunAsync(MainWindow window, string directory)
    {
        int exit = 0;
        var report = new StringBuilder();
        try
        {
            Directory.CreateDirectory(directory);
            window.Width = 1600;
            window.Height = 950;
            var vm = (MainViewModel)window.DataContext;
            for (int i = 0; i < 100 && vm.CurrentPage == null; i++) await Task.Delay(200);
            report.AppendLine($"Usługa: {vm.ServiceText}; {vm.CollectorText}; ostrzeżeń: {vm.Warnings.Count}");
            foreach (var w in vm.Warnings) report.AppendLine("  ostrzeżenie: " + w);

            int n = 0;
            foreach (var theme in new[] { "Dark", "Light" })
            {
                ThemeService.Apply(theme);
                foreach (var page in vm.Pages)
                {
                    vm.CurrentPage = page;
                    await Task.Delay(theme == "Dark" ? 4000 : 1500);
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    n++;
                    string file = Path.Combine(directory, $"{n:00}-{theme}-{page.GetType().Name.Replace("ViewModel", "")}.png");
                    Save(window, file);
                    report.AppendLine($"{theme}/{page.Title}: komunikat=\"{page.Message}\"");
                    if (page.Message.StartsWith("Błąd", StringComparison.Ordinal))
                    {
                        Errors.Add($"Strona {page.Title}: {page.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Errors.Add("Wyjątek samokontroli: " + ex);
        }
        lock (Errors)
        {
            report.AppendLine($"Błędów: {Errors.Count}");
            foreach (var e in Errors) report.AppendLine("  " + e);
            if (Errors.Count > 0) exit = 1;
        }
        try { File.WriteAllText(Path.Combine(directory, "smoke.txt"), report.ToString(), new UTF8Encoding(true)); }
        catch (IOException) { exit = 1; }
        Application.Current.Shutdown(exit);
    }

    private static void Save(Window window, string file)
    {
        if (window.Content is not FrameworkElement root || root.ActualWidth < 1 || root.ActualHeight < 1) return;
        int w = (int)Math.Ceiling(root.ActualWidth), h = (int)Math.Ceiling(root.ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(window.Background ?? Brushes.Black, null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None }, null, new Rect(0, 0, w, h));
        }
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(file);
        encoder.Save(stream);
    }
}
