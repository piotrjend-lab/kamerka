# DNS Monitor Pro — architektura i decyzje projektowe

## 1. Przegląd

```
 Kontroler domeny (Windows Server 2019, rola DNS)          Komputer administratora (Windows 10/11)
┌───────────────────────────────────────────────┐        ┌────────────────────────────────────────────────────┐
│ Microsoft DNS Server                          │        │ Usługa „DNS Monitor Pro - odbiornik”               │
│   └─ dostawca ETW Microsoft-Windows-DNSServer │        │   Kestrel HTTPS :47853 (TLS 1.2+, mTLS)            │
│            │ zdarzenia 256–259 (tylko odczyt) │        │   ├─ zapis paczek → SQLite (WAL, 1 transakcja)     │
│            ▼                                  │  mTLS  │   ├─ identyfikacja komputerów (AD/DNS/DHCP)        │
│ Usługa „DNS Monitor Pro - kolektor DNS”       │ ─────► │   ├─ analiza bezpieczeństwa (alerty)               │
│   sesja ETW → korelacja zapytanie/odpowiedź   │ HTTPS  │   ├─ retencja 180 dni, kopie, kontrola integralności│
│   → bufor dyskowy (spool) → nadajnik          │        │   └─ potok nazwany (tylko lokalnie) dla aplikacji  │
│   konto: LocalService, bez bazy danych        │        │                                                    │
└───────────────────────────────────────────────┘        │ Aplikacja WPF „DNS Monitor Pro” (MVVM)             │
                                                         │   odczyt bazy (tylko do odczytu) + potok admin.    │
                                                         └────────────────────────────────────────────────────┘
```

Trzy procesy, dwa komputery, zero dodatkowej infrastruktury: bez Linuksa, maszyn wirtualnych, Dockera, Grafany,
ClickHouse, bez bazy na kontrolerze domeny, bez agentów na stacjach, bez internetu i chmury.

| Projekt | Rola |
|---|---|
| `src/DnsMonitor.Shared` | model zdarzenia, kodek paczek, PKI, ustawienia, protokół administracyjny |
| `src/DnsMonitor.Data` | SQLite: schemat, zapis, zapytania, statystyki, retencja, kopie |
| `src/DnsMonitor.Collector` | usługa na serwerze DNS (ETW → bufor → mTLS) |
| `src/DnsMonitor.Receiver` | usługa na komputerze administratora (odbiór, identyfikacja, alerty, konserwacja) |
| `src/DnsMonitor.Desktop` | aplikacja WPF (.NET 10, MVVM, OxyPlot) |
| `tests/DnsMonitor.Tests` | testy jednostkowe i integracyjne (xUnit) |
| `tools/DnsMonitor.Bench` | pomiary wydajności |
| `installer/` | skrypty Inno Setup (dwa osobne instalatory) |

## 2. Przechwytywanie zapytań DNS w Windows Server 2019

Rozważone mechanizmy:

| Mechanizm | Ocena |
|---|---|
| **Debug logging** (`dns.log`) | Plik tekstowy, wymaga zmiany konfiguracji DNS, kosztowny przy dużym ruchu, rotacja z utratą danych. Odrzucony. |
| **Audit/Operational log** | Zawiera zmiany stref i konfiguracji, nie zapytania klientów. Nie nadaje się. |
| **Kanał „Microsoft-Windows-DNSServer/Analytical” przez Event Log API** | Kanał typu *analytic* zapisuje do pliku `.etl`; nie da się go subskrybować na żywo (`EvtSubscribe`), a odczyt wymaga zatrzymania logowania. Włączenie kanału zmienia też konfigurację serwera. Odrzucony. |
| **Własna sesja ETW czasu rzeczywistego na dostawcy `Microsoft-Windows-DNSServer`** `{EB79061A-A566-4698-9119-3ED2807060E7}` | **Wybrany.** To te same zdarzenia co w kanale analitycznym, ale dostarczane bezpośrednio do procesu kolektora. Nie wymaga włączania kanału ani żadnej zmiany konfiguracji DNS; po zatrzymaniu kolektora sesja znika. |
| Przechwytywanie pakietów (npcap) | Wymaga sterownika na kontrolerze domeny. Odrzucony. |

Kolektor włącza w sesji `DnsMonitorPro-Collector` wyłącznie zdarzenia:

| ID | Znaczenie | Wykorzystane pola |
|---|---|---|
| 256 | QUERY_RECEIVED | `Source` (IP klienta), `Port`, `XID`, `QNAME`, `QTYPE`, `TCP`, `InterfaceIP` |
| 257 | RESPONSE_SUCCESS | `Destination`, `Port`, `XID`, `QNAME`, `QTYPE`, `RCODE` |
| 258 | RESPONSE_FAILURE | jak wyżej |
| 259 | IGNORED_QUERY | `QNAME`, `QTYPE`, `XID` |

Zapytanie (256) jest łączone z odpowiedzią (257/258) po kluczu *IP klienta + port + XID + nazwa + typ*. Jeżeli odpowiedź
nie nadejdzie w oknie `ResponseWaitMs` (domyślnie 3 s), zdarzenie jest zapisywane ze statusem „Brak odpowiedzi”.
Czas zdarzenia to znacznik czasu ETW z serwera DNS (nie czas odbioru).

**Ograniczenia wynikające z systemu Windows**

* ETW jest mechanizmem „best effort”: przy przepełnieniu buforów system gubi zdarzenia. Kolektor odczytuje licznik
  `EventsLost` i raportuje go jako utratę danych (widoczna w aplikacji), ale zgubionych zdarzeń nie da się odtworzyć.
* Widoczne są tylko zapytania, które dotarły do tego serwera DNS. Zapytania DoH/DoT wysyłane przez przeglądarki do
  zewnętrznych resolverów oraz odpowiedzi z lokalnej pamięci podręcznej klienta nie są widoczne.
* Jeżeli stacje pytają serwer przez pośrednika (forwarder, router z DNS proxy), adresem klienta będzie pośrednik.
* Zdarzenia 257/258 nie zawierają treści odpowiedzi w osobnych polach (tylko surowy pakiet) — aplikacja zapisuje
  status (RCODE), nie zwrócone adresy.
* Tylko jedna sesja o danej nazwie może działać naraz; kolektor przejmuje osieroconą sesję po awarii.
* Uprawnienia: sesję ETW może utworzyć usługa działająca jako LocalService/NetworkService/LocalSystem lub członek
  „Performance Log Users”. Domyślnie używane jest konto **LocalService**; instalator pozwala wybrać LocalSystem,
  gdyby zasady serwera blokowały LocalService.

## 3. Kolektor (komponent A)

* **Źródło** — `EtwDnsEventSource` (biblioteka TraceEvent). Polecenie `DnsMonitor.Collector probe [s]` wypisuje surowe
  zdarzenia do diagnostyki.
* **Bufor dyskowy (spool)** — pliki segmentów „tylko dopisywanie” z sumą kontrolną każdego rekordu, monotonicznym
  numerem `Seq` i identyfikatorem strumienia. Zdarzenie jest usuwane dopiero po potwierdzeniu przez odbiornik.
  Limit rozmiaru (domyślnie 1 GB): po przekroczeniu usuwane są najstarsze segmenty, a kolektor wysyła
  **zgłoszenie utraty danych** (liczba zdarzeń, zakres czasu, przyczyna).
* **Nadajnik** — paczki do 2000 zdarzeń (gzip) co 500 ms przez HTTPS z certyfikatem klienta; wykładnicze wycofywanie
  przy błędach (do 60 s). Ponowienie wysyła te same numery `Seq`, więc odbiornik odrzuca duplikaty.
* **Zasoby** — brak bazy danych, brak nasłuchujących portów, jedna sesja ETW (16 MB buforów), ograniczone kolejki.
* **Brak wpływu na DNS** — kolektor jest wyłącznie konsumentem ETW; jego awaria lub zatrzymanie nie wpływa na usługę DNS.

## 4. Odbiornik i baza danych (komponent B — backend)

Usługa Windows działa niezależnie od interfejsu — dane są zbierane także przy zamkniętej aplikacji.

### Model danych (SQLite, schemat v1)

| Tabela | Zawartość |
|---|---|
| `dns_events` | jedno zapytanie: `ts`, `client_id`, `domain_id`, `qtype`, `rcode`, `flags`, `server_id`, `computer_id`, `stream_id`, `seq` — same liczby całkowite |
| `domains`, `ips` | słowniki nazw i adresów (nazwa zapisana raz) |
| `computers`, `ip_assignments` | komputery i **historia** przypisań IP → komputer (`valid_from`, `last_verified`, `valid_to`, `confirmed`, `source`, `mac`) |
| `collectors`, `streams` | sparowane kolektory; `streams.last_seq` to znacznik ostatniego zapisanego zdarzenia |
| `data_loss` | zgłoszone utraty danych |
| `stats_minute`, `stats_hour_client`, `stats_day_domain` | agregaty do statystyk długookresowych |
| `alerts`, `audit_log` | alerty z uzasadnieniem; dziennik zmian konfiguracji |

Indeksy zdarzeń: `(ts)`, `(client_id, ts)`, `(domain_id, ts)`, `(computer_id, ts)` (częściowy).

* **WAL**, `synchronous=NORMAL`, `auto_vacuum=INCREMENTAL`, jeden proces zapisujący.
* **Zapis transakcyjny paczkami**: cała paczka, agregaty i znacznik `last_seq` w jednej transakcji —
  po awarii baza zawiera paczkę w całości albo wcale.
* **Unikalny identyfikator zdarzenia**: `(stream_id, seq)`. Zdarzenia o `seq ≤ last_seq` są odrzucane jako duplikaty,
  co daje semantykę „dokładnie raz” przy retransmisji.
* **Retencja** liczona według `ts` (czasu wystąpienia), usuwanie porcjami, żeby nie blokować zapisu; agregaty i
  nieużywane wpisy słowników są czyszczone razem z danymi.
* **Stronicowanie kluczem** `(ts, id)` zamiast `OFFSET`; filtry tekstowe są zamieniane na identyfikatory słownikowe.
* **Pamięć**: aplikacja nigdy nie wczytuje całych tabel — strony po 100–1000 wierszy, eksport CSV strumieniowy.
* **Integralność**: `quick_check` przy starcie i cyklicznie; uszkodzony plik jest odkładany do kwarantanny
  (`*.corrupt-RRRRMMDD…`), tworzona jest nowa baza, a lista kolektorów odtwarzana z kopii lustrzanej — zbieranie trwa dalej.
* **Kopie**: SQLite Online Backup API (spójna kopia bez zatrzymywania zapisu), rotacja `BackupKeepCount`.
* **Pełny dysk**: poniżej `MinFreeDiskMb` odbiornik odpowiada 507, kolektor buforuje u siebie; po zwolnieniu miejsca
  zapis wznawia się sam. Limit `DatabaseMaxSizeGb` wymusza wcześniejszą retencję (z ostrzeżeniem).

### Migracja do PostgreSQL (na przyszłość)

Schemat używa wyłącznie typów całkowitych i tekstowych oraz konstrukcji dostępnych w PostgreSQL. Przy migracji:
`INTEGER PRIMARY KEY` → `BIGINT GENERATED ALWAYS AS IDENTITY`; `dns_events` partycjonowana zakresowo po `ts`
(retencja = `DROP PARTITION`); `INSERT … ON CONFLICT` działa bez zmian; indeks częściowy bez zmian; warstwa dostępu
jest odizolowana w `DnsMonitor.Data` (Dapper), więc wymiany wymagają `Database.cs` i fragmenty SQL specyficzne dla
SQLite (`PRAGMA`, tabele tymczasowe filtrów). Migracja nie jest zaimplementowana.

## 5. Identyfikacja komputerów

Źródła: Active Directory (LDAP — nazwa, `dNSHostName`, system), DNS (rekord A komputera oraz PTR z weryfikacją A),
opcjonalnie plik CSV z dzierżawami DHCP (eksport z kontrolera Omada lub Windows DHCP: `ip,hostname,mac,lease_start,lease_end`).

Reguły (`IdentityDecider`):

1. Aktywna dzierżawa DHCP wskazująca komputer znany z AD → **potwierdzone**, od początku dzierżawy.
2. Rekord A komputera z AD wskazuje ten adres i żaden inny komputer go nie wskazuje → **potwierdzone**.
3. PTR + zgodny rekord A dla komputera z AD → **potwierdzone**.
4. Sprzeczne źródła, kilku kandydatów, sama nazwa spoza AD → **niepotwierdzone** (kandydat widoczny tylko w historii przypisań).

Zasada czasu: zapytanie jest przypisywane komputerowi **wyłącznie**, gdy jego `ts` mieści się w okresie potwierdzonego
przypisania. Potwierdzenie działa wstecz najwyżej o `BackfillSeconds` (domyślnie 120 s — czas samego sprawdzania) albo
do początku dzierżawy DHCP. Starsze zapytania z tego adresu **nigdy** nie są przypisywane aktualnemu właścicielowi i
pozostają jako „Nieznany komputer / identyfikacja niepotwierdzona”. Zmiana właściciela zamyka poprzednie przypisanie
(`valid_to`); historia jest zachowana.

Ograniczenie: bez DHCP potwierdzenie opiera się na rekordach DNS, które przy dynamicznych aktualizacjach mogą być
nieaktualne (stary rekord A po zmianie adresu). Dlatego sprzeczne rekordy dają status „niepotwierdzone”, a dla sieci
z krótkimi dzierżawami zalecane jest podłączenie eksportu dzierżaw.

## 6. Analiza bezpieczeństwa

Wskaźniki liczone dla każdego klienta w oknie przesuwnym (domyślnie 10 min): duża liczba zapytań, długie nazwy,
wiele błędnych odpowiedzi, nagły wzrost względem własnej średniej, wiele nowych domen, oraz trzy przesłanki tunelowania
(wiele unikalnych subdomen jednej domeny, długie etykiety o wysokiej entropii, wiele zapytań TXT/NULL).

* **Jedna przesłanka nigdy nie tworzy alertu o podejrzeniu** — daje wpis poziomu „Obserwacja”.
  „Podejrzane” wymaga ≥ 2 niezależnych przesłanek, „Wysokie” ≥ 3 (progi konfigurowalne).
* Każdy alert przechowuje **uzasadnienie**: listę przesłanek z wartością zmierzoną, progiem i przykładami domen.
* Progi, wyłączone adresy i zaufane sufiksy domen ustawia administrator; zmiany trafiają do dziennika zmian.
* Alert to przesłanka do analizy, nie werdykt o złośliwości.

## 7. Model bezpieczeństwa

| Obszar | Rozwiązanie |
|---|---|
| Transmisja | HTTPS, TLS 1.2+, wzajemne uwierzytelnianie certyfikatami (mTLS) |
| Tożsamość | prywatny urząd certyfikacji (ECDSA P-256) tworzony lokalnie przez odbiornik; certyfikat serwera i osobny certyfikat każdego kolektora |
| Parowanie | plik `.dnsmpair` (klucz kolektora w PKCS#12 szyfrowanym AES-256) + jednorazowe hasło przekazywane innym kanałem |
| Weryfikacja serwera | kolektor ufa wyłącznie urzędowi z pliku parowania (przypięcie CA); magazyn systemowy nie jest używany ani modyfikowany |
| Weryfikacja klienta | odbiornik sprawdza łańcuch do własnego CA oraz odcisk certyfikatu na liście aktywnych kolektorów; odwołanie działa natychmiast |
| Sekrety w spoczynku | klucze prywatne szyfrowane DPAPI (zakres komputera) + ACL katalogu; żadnych haseł w plikach konfiguracyjnych |
| Konta usług | kolektor: `LocalService`; odbiornik: konto wirtualne `NT SERVICE\DnsMonitorReceiver`; żadne nie wymaga Domain Admin |
| Dostęp do bazy | ACL: SYSTEM, Administratorzy, konto usługi (zapis), grupa `DnsMonitorPro-Operatorzy` (odczyt) |
| Ustawienia | zmiana tylko przez lokalny potok nazwany, wyłącznie dla podniesionego administratora; każda zmiana w `audit_log` |
| API | jedyny port sieciowy to odbiornik mTLS; brak API bez certyfikatu, potok odrzuca połączenia sieciowe |
| Zapora | reguła tylko dla adresu serwera DNS, profile Domena/Prywatny; żadnych portów do internetu |

Świadome kompromisy: nazwa hosta w certyfikacie serwera nie jest sprawdzana (zaufanie wynika z przypiętego prywatnego
CA, a adres odbiornika bywa zmieniany); DPAPI w zakresie komputera oznacza, że ochroną kluczy jest ACL katalogu —
administrator lokalny zawsze może je odczytać.

## 8. Interfejs

WPF, MVVM (CommunityToolkit.Mvvm), motyw ciemny/jasny (Fluent `ThemeMode` z .NET 9+), język polski, DPI PerMonitorV2.
Ekrany: Dashboard, DNS Live, Historia, Statystyki, Bezpieczeństwo, Komputery, Ustawienia.

* **DNS Live** — aplikacja co 500 ms dociąga z bazy tylko nowe wiersze (`id > ostatni`), dopisuje je do kolekcji o
  ograniczonej długości; tabela ma włączoną wirtualizację wierszy z recyklingiem. Tabela nigdy nie jest przeładowywana w całości.
* **Historia** — stronicowanie po stronie bazy, anulowanie zapytań, eksport CSV (UTF-8 z BOM, separator `;`,
  neutralizacja formuł arkusza).
* Aplikacja czyta bazę w trybie tylko do odczytu; wszystkie zmiany idą przez usługę.

## 9. Odporność

| Sytuacja | Zachowanie |
|---|---|
| Restart komputera administratora / wyłączony komputer | kolektor buforuje na dysku serwera do limitu; po powrocie dosyła zaległe dane w kolejności; przekroczenie limitu → zgłoszenie utraty |
| Restart serwera DNS / usługi DNS | usługa kolektora startuje automatycznie; sesja ETW odbiera zdarzenia po ponownej rejestracji dostawcy |
| Utrata sieci | ponawianie z wycofywaniem; brak duplikatów dzięki `Seq` |
| Zamknięcie interfejsu | bez wpływu — zbiera usługa |
| Brak miejsca na dysku | odbiornik wstrzymuje zapis (507), ostrzeżenie w aplikacji, kolektor buforuje |
| Uszkodzenie bazy | kwarantanna pliku, nowa baza, ostrzeżenie; kopie zapasowe do ręcznego odtworzenia |
| Bardzo duża liczba zdarzeń | ograniczone kolejki, paczkowanie, agregaty; nadmiar po stronie ETW raportowany jako utrata |
