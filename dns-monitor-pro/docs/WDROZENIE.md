# DNS Monitor Pro — instrukcja wdrożenia

## Wymagania

| Element | Wymaganie |
|---|---|
| Serwer DNS | Windows Server 2016/2019/2022 z rolą Microsoft DNS Server; ~50 MB na program + do 1 GB na bufor |
| Komputer administratora | Windows 10 (1809+) lub Windows 11, x64; dysk lokalny na bazę (patrz „Rozmiar bazy” w `TESTY.md`) |
| Sieć | połączenie TCP z serwera DNS do komputera administratora na wybrany port (domyślnie 47853); nic nie jest otwierane do internetu |
| Uprawnienia | administrator lokalny na obu maszynach **tylko do instalacji**; w czasie pracy usługi nie używają kont administracyjnych |

Środowisko .NET nie musi być zainstalowane — instalatory zawierają samowystarczalne pliki.

## Skąd wziąć instalatory

Instalatory buduje workflow GitHub Actions `DNS Monitor Pro` (artefakt `DnsMonitorPro-instalatory`) albo ręcznie na Windows:

```powershell
cd dns-monitor-pro
dotnet publish src/DnsMonitor.Desktop   -c Release -r win-x64 --self-contained true -o publish/Desktop
dotnet publish src/DnsMonitor.Receiver  -c Release -r win-x64 --self-contained true -o publish/Receiver
dotnet publish src/DnsMonitor.Collector -c Release -r win-x64 --self-contained true -o publish/Collector
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" installer\DnsMonitorPro.iss
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" installer\DnsMonitorCollector.iss   # wynik w dist\
```

Instalatory nie są podpisane cyfrowo — Windows SmartScreen wyświetli ostrzeżenie. W firmie zalecane jest podpisanie
ich własnym certyfikatem do podpisywania kodu.

## Krok 1 — komputer administratora

1. Uruchom `DnsMonitorPro-Setup-x.y.z.exe` jako administrator.
2. Wskaż **katalog bazy danych** (dysk lokalny), **port** odbiornika i **adres IP serwera DNS** (do reguły zapory).
3. Podaj konto, które ma mieć dostęp do odczytu danych bez uprawnień administratora (grupa lokalna
   `DnsMonitorPro-Operatorzy`). Członkostwo zaczyna działać po ponownym zalogowaniu.

Instalator: kopiuje pliki, tworzy konfigurację i lokalny urząd certyfikacji, rejestruje usługę
`DnsMonitorReceiver` (konto wirtualne, start automatyczny opóźniony, autorestart po awarii), ustawia uprawnienia
katalogów i dodaje regułę zapory ograniczoną do adresu serwera DNS.

## Krok 2 — parowanie kolektora

1. Uruchom aplikację **jako administrator** → **Ustawienia → Kolektory**.
2. Wpisz nazwę kolektora (np. `DC01`) i adres tego komputera widziany z serwera DNS (nazwa lub IP) → **Sparuj nowy kolektor…**
3. Zapisz plik `*.dnsmpair` i zanotuj **hasło parowania** (wyświetlane tylko raz).
4. Przenieś plik na serwer DNS; hasło przekaż innym kanałem.

Wariant z wiersza poleceń: `"C:\Program Files\DNS Monitor Pro\Receiver\DnsMonitor.Receiver.exe" pair DC01 192.168.10.50 C:\temp\dc01.dnsmpair`

## Krok 3 — serwer DNS (kontroler domeny)

> Instalacja kolektora wymaga **wyraźnego zatwierdzenia** administratora serwera. Nic nie instaluje się automatycznie
> ani zdalnie; instalator cichy bez parametru `/APPROVE=1` kończy się odmową.

1. Uruchom `DnsMonitorCollector-Setup-x.y.z.exe` jako administrator serwera.
2. Zaznacz pole zatwierdzenia, wskaż plik parowania, podaj hasło, pozostaw konto **LocalService**.
3. Po instalacji usuń plik parowania.

Co instalator robi na serwerze: kopiuje pliki do `Program Files\DNS Monitor Pro Collector`, tworzy katalog
`ProgramData\DnsMonitorPro\Collector` (bufor, klucz zaszyfrowany DPAPI, dziennik) z ograniczonym ACL i rejestruje usługę
`DnsMonitorCollector`. **Nie zmienia** konfiguracji DNS, nie włącza dzienników, nie instaluje bazy ani .NET, nie otwiera
portów przychodzących.

Diagnostyka na serwerze:

```powershell
& "C:\Program Files\DNS Monitor Pro Collector\DnsMonitor.Collector.exe" status
& "C:\Program Files\DNS Monitor Pro Collector\DnsMonitor.Collector.exe" probe 15   # surowe zdarzenia ETW; osobna sesja, działa obok usługi
Get-Content "C:\ProgramData\DnsMonitorPro\Collector\logs\collector-*.log" -Tail 50
```

Jeżeli dziennik zgłasza odmowę dostępu przy tworzeniu sesji ETW, uruchom instalator ponownie i wybierz konto LocalSystem
(lub `/ACCOUNT=LocalSystem` w trybie cichym).

## Krok 4 — sprawdzenie

W aplikacji: wskaźniki w lewym dolnym rogu („Usługa działa”, „Kolektor połączony”), ekran **DNS Live** pokazuje
zapytania w ciągu 1–2 sekund. Z wiersza poleceń: `DnsMonitor.Receiver.exe db-info 10`.

## Identyfikacja komputerów

* AD i DNS działają bez konfiguracji, jeżeli komputer administratora należy do domeny (usługa odpytuje LDAP jako konto
  komputera — tylko odczyt obiektów `computer`).
* DHCP (zalecane przy krótkich dzierżawach): w Ustawieniach wskaż plik CSV z dzierżawami
  (`ip,hostname,mac,lease_start,lease_end`), odświeżany np. zaplanowanym zadaniem z eksportu Omada lub
  `Get-DhcpServerv4Lease`. Odbiornik nie loguje się do kontrolera Omada ani serwera DHCP.

## Aktualizacja, kopie, odinstalowanie

* **Aktualizacja**: uruchom nowszy instalator. Baza, ustawienia, certyfikaty i sparowane kolektory zostają; przed
  aktualizacją tworzona jest kopia konfiguracji w `ProgramData\DnsMonitorPro\config-backups`.
* **Kopie bazy**: automatycznie co 24 h (7 ostatnich) w katalogu kopii; ręcznie z Ustawień. Odtworzenie: zatrzymaj
  usługę `DnsMonitorReceiver`, podmień `dnsmonitor.db` kopią (usuń pliki `-wal`/`-shm`), uruchom usługę.
* **Kopia konfiguracji**: `DnsMonitor.Receiver.exe export-config plik.zip`. Klucze są zaszyfrowane DPAPI tego komputera —
  po przeniesieniu na inny komputer kolektory trzeba sparować ponownie.
* **Odinstalowanie aplikacji**: usuwa program, usługę i regułę zapory; dane zostają, chyba że administrator potwierdzi
  ich usunięcie. **Odinstalowanie kolektora**: usuwa usługę, program, bufor i klucz.
* **Odwołanie kolektora**: Ustawienia → Kolektory → „Odwołaj zaznaczony” — certyfikat przestaje być akceptowany natychmiast.

## Instalacja cicha

```powershell
DnsMonitorPro-Setup-1.0.0.exe /VERYSILENT /SUPPRESSMSGBOXES /LOG=setup.log
DnsMonitorCollector-Setup-1.0.0.exe /VERYSILENT /SUPPRESSMSGBOXES /APPROVE=1 /PAIRING=C:\temp\dc01.dnsmpair /PASSFILE=C:\temp\haslo.txt
```

Plik z hasłem usuń zaraz po instalacji.
