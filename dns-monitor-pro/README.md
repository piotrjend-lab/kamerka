# DNS Monitor Pro

Aplikacja desktopowa dla Windows do monitorowania firmowego serwera Microsoft DNS: zapytania na żywo, historia 180 dni,
identyfikacja komputerów, statystyki i analiza bezpieczeństwa. Działa w całości lokalnie — bez internetu, chmury,
Linuksa, maszyn wirtualnych, Dockera, Grafany i bez bazy danych na kontrolerze domeny.

| Komponent | Gdzie działa | Co robi |
|---|---|---|
| **Kolektor DNS** (usługa Windows) | serwer DNS / kontroler domeny | czyta zdarzenia zapytań DNS przez ETW (tylko odczyt), buforuje je na dysku i wysyła po TLS |
| **Odbiornik** (usługa Windows) | komputer administratora | odbiera dane także przy zamkniętej aplikacji, zapisuje do SQLite, identyfikuje komputery, wykrywa anomalie, pilnuje retencji i kopii |
| **DNS Monitor Pro** (WPF, .NET 10) | komputer administratora | Dashboard, DNS Live, Historia, Statystyki, Bezpieczeństwo, Komputery, Ustawienia; motyw ciemny i jasny |

![Dashboard — motyw ciemny](docs/img/dashboard-ciemny.jpg)

Zrzuty z automatycznego testu na Windows (okno w minimalnej szerokości): [historia](docs/img/historia-ciemny.jpg),
[ustawienia](docs/img/ustawienia-ciemny.jpg), [motyw jasny](docs/img/dashboard-jasny.jpg).

## Dokumentacja

* [docs/ARCHITEKTURA.md](docs/ARCHITEKTURA.md) — architektura, mechanizm ETW i jego ograniczenia, model danych, bezpieczeństwo, decyzje projektowe
* [docs/WDROZENIE.md](docs/WDROZENIE.md) — instalacja krok po kroku, parowanie, aktualizacja, kopie, odinstalowanie
* [docs/TESTY.md](docs/TESTY.md) — co zostało przetestowane, wyniki pomiarów wydajności i znane ograniczenia

## Budowanie

Wymagany .NET SDK 10. Logikę (kolektor, odbiornik, baza) można budować i testować także na Linuksie; aplikacja WPF
i instalatory wymagają Windows.

```powershell
dotnet build DnsMonitorPro.slnx -c Release
dotnet test tests/DnsMonitor.Tests -c Release
dotnet run --project tools/DnsMonitor.Bench -c Release -- pipeline --qps 1000 --seconds 60
dotnet run --project tools/DnsMonitor.Bench -c Release -- db --rows 20000000
```

Instalatory (Inno Setup 6) — patrz [docs/WDROZENIE.md](docs/WDROZENIE.md). Workflow
`.github/workflows/dns-monitor-pro.yml` buduje je automatycznie i sprawdza cały łańcuch na Windows Server z prawdziwą rolą DNS.

## Tryb demonstracyjny bez serwera DNS

Kolektor ma wbudowane źródło symulowane (`"Source": "Simulated"` w `collector.json`), które generuje ruch 60 stacji.
Pozwala obejrzeć aplikację na jednym komputerze bez dostępu do serwera DNS.
