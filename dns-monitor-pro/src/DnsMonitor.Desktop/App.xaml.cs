using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using DnsMonitor.Desktop.Services;
using Serilog;

namespace DnsMonitor.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        var culture = CultureInfo.GetCultureInfo("pl-PL");
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentCulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(culture.IetfLanguageTag)));

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(System.IO.Path.Combine(UserPrefs.Directory, "logs", "desktop-.log"), rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14, fileSizeLimitBytes: 10 * 1024 * 1024)
            .CreateLogger();

        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Fatal(args.ExceptionObject as Exception, "Nieobsłużony wyjątek domeny.");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Nieobsłużony wyjątek zadania.");
            args.SetObserved();
        };

        base.OnStartup(e);
        int smoke = Array.IndexOf(e.Args, "--smoke");
        string? smokeDir = smoke >= 0 && smoke + 1 < e.Args.Length ? e.Args[smoke + 1] : null;
        if (smokeDir != null) SmokeTest.Enable();
        ThemeService.Apply(UserPrefs.Load().Theme);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        if (smokeDir != null) _ = SmokeTest.RunAsync(window, smokeDir);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Nieobsłużony wyjątek interfejsu.");
        if (SmokeTest.Active)
        {
            lock (SmokeTest.Errors) SmokeTest.Errors.Add("Nieobsłużony wyjątek interfejsu: " + e.Exception);
            e.Handled = true;
            return;
        }
        MessageBox.Show("Wystąpił nieoczekiwany błąd:\n\n" + e.Exception.Message + "\n\nSzczegóły zapisano w dzienniku aplikacji.",
            "DNS Monitor Pro", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
