using System.IO.Compression;
using DnsMonitor.Data;
using DnsMonitor.Receiver;
using DnsMonitor.Shared;
using Serilog;

// DNS Monitor Pro — usługa odbiornika (komputer z aplikacją desktopową).
// Polecenia:
//   (brak)                               praca jako usługa Windows / proces konsolowy
//   init                                 utworzenie katalogów, CA, certyfikatu serwera i domyślnych ustawień
//   pair <nazwa> <host-odbiornika> <plik-wyjściowy>   parowanie kolektora (plik + hasło jednorazowe)
//   list-collectors                      lista sparowanych kolektorów
//   export-config <plik.zip>             kopia konfiguracji (ustawienia + lista kolektorów + certyfikat CA)
//   db-info [n] [--db plik]              liczba zapisanych zapytań i n ostatnich rekordów (diagnostyka; kod 3, gdy baza jest pusta)

string root = AppPaths.ReceiverRoot;
string command = args.Length > 0 && !args[0].StartsWith('-') ? args[0].ToLowerInvariant() : "run";

Directory.CreateDirectory(root);
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    .WriteTo.File(Path.Combine(root, "logs", "receiver-.log"), rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30, fileSizeLimitBytes: 50 * 1024 * 1024, rollOnFileSizeLimit: true)
    .WriteTo.Console()
    .CreateLogger();

try
{
    switch (command)
    {
        case "init":
        {
            var path = Path.Combine(root, "receiver.json");
            var settings = JsonFile.Load<ReceiverSettings>(path);
            for (int i = 1; i + 1 < args.Length; i += 2)
            {
                switch (args[i])
                {
                    case "--port": settings.ListenPort = int.Parse(args[i + 1]); break;
                    case "--data": settings.DataDirectory = args[i + 1]; break;
                    case "--backup": settings.BackupDirectory = args[i + 1]; break;
                }
            }
            var errors = settings.Validate();
            if (errors.Count > 0)
            {
                Console.Error.WriteLine(string.Join(Environment.NewLine, errors));
                return 64;
            }
            JsonFile.Save(path, settings);
            using (ReceiverPki.LoadOrCreate(root)) { }
            Directory.CreateDirectory(settings.ResolveDataDirectory());
            Directory.CreateDirectory(settings.ResolveBackupDirectory());
            Console.WriteLine($"Zainicjowano odbiornik w {root} (port {settings.ListenPort}).");
            return 0;
        }
        case "pair":
        {
            if (args.Length < 4)
            {
                Console.Error.WriteLine("Użycie: DnsMonitor.Receiver pair <nazwa-kolektora> <host-lub-IP-odbiornika> <plik-wyjściowy.dnsmpair>");
                return 64;
            }
            using var state = new ReceiverState(root, JsonFile.Load<ReceiverSettings>(Path.Combine(root, "receiver.json")),
                new Serilog.Extensions.Logging.SerilogLoggerFactory().CreateLogger("cli"));
            var result = state.PairCollector(args[1], args[2], Environment.UserName + " (CLI)");
            File.WriteAllText(args[3], result.BundleJson);
            Console.WriteLine($"Plik parowania zapisano: {args[3]}");
            Console.WriteLine($"Hasło parowania (przekaż osobnym kanałem, zostanie wyświetlone tylko raz): {result.Passphrase}");
            return 0;
        }
        case "list-collectors":
        {
            var settings = JsonFile.Load<ReceiverSettings>(Path.Combine(root, "receiver.json"));
            if (string.IsNullOrWhiteSpace(settings.DataDirectory)) settings.DataDirectory = Path.Combine(root, "data");
            foreach (var c in new AdminQuery(settings.DatabasePath).Collectors())
                Console.WriteLine($"{c.Id}\t{c.Name}\t{c.Guid}\t{(c.Revoked ? "odwołany" : "aktywny")}\tostatnio: {(c.LastSeen == null ? "nigdy" : DateTimeOffset.FromUnixTimeMilliseconds(c.LastSeen.Value).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"))}");
            return 0;
        }
        case "db-info":
        {
            // --db <plik> pozwala sprawdzić odczyt bazy z konta, które nie ma dostępu do konfiguracji usługi (operator).
            int dbArg = Array.IndexOf(args, "--db");
            string dbPath = dbArg >= 0 && dbArg + 1 < args.Length
                ? args[dbArg + 1]
                : JsonFile.Load<ReceiverSettings>(Path.Combine(root, "receiver.json")).DatabasePath;
            if (!File.Exists(dbPath))
            {
                Console.Error.WriteLine($"Brak pliku bazy: {dbPath}");
                return 3;
            }
            int n = args.Length > 1 && int.TryParse(args[1], out int parsed) ? Math.Clamp(parsed, 1, 1000) : 10;
            var query = new EventQuery(dbPath);
            long count = query.Count(new EventFilter());
            Console.WriteLine($"Baza: {dbPath} ({Database.FileSizeBytes(dbPath) / 1048576.0:F1} MB), zapisanych zapytań: {count}");
            foreach (var e in query.Search(new EventFilter(), n).Rows)
                Console.WriteLine($"{e.TimeText}\t{e.ClientIp}\t{e.ComputerText}\t{e.Domain}\t{e.TypeText}\t{e.StatusText}\t{e.ServerIp}");
            return count > 0 ? 0 : 3;
        }
        case "export-config":
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("Użycie: DnsMonitor.Receiver export-config <plik.zip>");
                return 64;
            }
            if (File.Exists(args[1])) File.Delete(args[1]);
            using var zip = ZipFile.Open(args[1], ZipArchiveMode.Create);
            foreach (var file in new[] { "receiver.json", Path.Combine("pki", "collectors.json"), Path.Combine("pki", "ca.cer"),
                         Path.Combine("pki", "ca.pfx.sec"), Path.Combine("pki", "server.pfx.sec") })
            {
                var full = Path.Combine(root, file);
                if (File.Exists(full)) zip.CreateEntryFromFile(full, file.Replace('\\', '/'));
            }
            Console.WriteLine($"Kopię konfiguracji zapisano: {args[1]}");
            Console.WriteLine("Uwaga: klucze (*.sec) są zaszyfrowane przez DPAPI tego komputera i dadzą się odtworzyć tylko na nim.");
            return 0;
        }
        case "run":
            break;
        default:
            Console.Error.WriteLine($"Nieznane polecenie: {command}");
            return 64;
    }

    var app = ReceiverApp.Build(new ReceiverOptions { Root = root, WindowsService = true }, args);
    Log.Information("Odbiornik DNS Monitor Pro uruchomiony (katalog danych: {Root}).", root);
    app.Run();
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "Odbiornik zakończył pracę z błędem.");
    Console.Error.WriteLine("Błąd: " + ex.Message);
    return 1;
}
finally
{
    Log.CloseAndFlush();
}
