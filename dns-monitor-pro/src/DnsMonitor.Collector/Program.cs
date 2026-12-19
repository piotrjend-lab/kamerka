using DnsMonitor.Collector;
using DnsMonitor.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

// DNS Monitor Pro — kolektor dla Windows Server.
// Polecenia:
//   (brak)                      praca jako usługa Windows / proces konsolowy
//   import-pairing <plik> [--passphrase-file <plik>]   import pliku parowania (hasło z pliku, zmiennej
//                               DNSMONITOR_PAIRING_PASSPHRASE albo wpisane z klawiatury)
//   probe [sekundy]             diagnostyka: wypisuje surowe zdarzenia ETW serwera DNS
//   status                      stan bufora i parowania

string command = args.Length > 0 ? args[0].ToLowerInvariant() : "run";
var root = AppPaths.CollectorRoot;

try
{
    switch (command)
    {
        case "import-pairing":
            return ImportPairing(args);
        case "probe":
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("Polecenie probe wymaga systemu Windows z rolą DNS Server.");
                return 1;
            }
            int seconds = args.Length > 1 && int.TryParse(args[1], out int s) ? s : 15;
            Console.WriteLine($"Nasłuch zdarzeń Microsoft-Windows-DNSServer przez {seconds} s...");
            return EtwDnsEventSource.Probe(seconds, Console.Out) > 0 ? 0 : 3;
        case "status":
            Console.WriteLine($"Katalog danych: {root}");
            Console.WriteLine($"Sparowany: {(CollectorIdentity.Exists(root) ? "tak" : "nie")}");
            var st = JsonFile.Load<CollectorSettings>(CollectorSettings.DefaultPath);
            Console.WriteLine($"Odbiornik: {string.Join(", ", st.ReceiverUrls)}");
            return 0;
        case "run":
            break;
        default:
            Console.Error.WriteLine($"Nieznane polecenie: {command}");
            return 64;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine("Błąd: " + ex.Message);
    return 1;
}

Directory.CreateDirectory(root);
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.File(Path.Combine(root, "logs", "collector-.log"), rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14, fileSizeLimitBytes: 20 * 1024 * 1024, rollOnFileSizeLimit: true, shared: false)
    .WriteTo.Console()
    .CreateLogger();
try
{
    var settings = JsonFile.Load<CollectorSettings>(CollectorSettings.DefaultPath);
    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddWindowsService(o => o.ServiceName = "DnsMonitorCollector");
    builder.Services.AddSerilog();
    builder.Services.AddSingleton(settings);
    builder.Services.AddHostedService<CollectorWorker>();
    builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(20));
    builder.Build().Run();
    return Environment.ExitCode;
}
catch (Exception ex)
{
    Log.Fatal(ex, "Kolektor zakończył pracę z błędem.");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

int ImportPairing(string[] a)
{
    if (a.Length < 2)
    {
        Console.Error.WriteLine("Użycie: DnsMonitor.Collector import-pairing <plik.dnsmpair> [--passphrase-file <plik>]");
        return 64;
    }
    string? pass = Environment.GetEnvironmentVariable("DNSMONITOR_PAIRING_PASSPHRASE");
    int i = Array.IndexOf(a, "--passphrase-file");
    if (i >= 0 && i + 1 < a.Length) pass = File.ReadAllText(a[i + 1]).Trim();
    if (string.IsNullOrEmpty(pass))
    {
        Console.Write("Hasło parowania: ");
        pass = Console.ReadLine()?.Trim();
    }
    if (string.IsNullOrEmpty(pass))
    {
        Console.Error.WriteLine("Nie podano hasła parowania.");
        return 64;
    }
    var bundle = CollectorIdentity.Import(root, File.ReadAllText(a[1]), pass.ToUpperInvariant());
    var settings = JsonFile.Load<CollectorSettings>(CollectorSettings.DefaultPath);
    settings.ReceiverUrls = bundle.ReceiverUrls;
    JsonFile.Save(CollectorSettings.DefaultPath, settings);
    Console.WriteLine($"Sparowano kolektor \"{bundle.Name}\" ({bundle.CollectorId}) z odbiornikiem: {string.Join(", ", bundle.ReceiverUrls)}");
    Console.WriteLine("Usuń plik parowania z dysku — nie jest już potrzebny.");
    return 0;
}
