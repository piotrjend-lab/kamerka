# DNS Monitor Pro — testy, pomiary i ograniczenia

Wszystkie liczby w tym dokumencie pochodzą z rzeczywistych uruchomień. Tam, gdzie czegoś nie sprawdzono, jest to
napisane wprost.

## 1. Co zostało uruchomione

| Zakres | Gdzie | Wynik |
|---|---|---|
| 74 testy automatyczne (xUnit) | Linux (kontener) oraz Windows Server 2022 (GitHub Actions) | 74/74 zaliczone na obu systemach |
| Kompilacja całości, w tym aplikacji WPF | Windows Server 2022 (GitHub Actions) | bez błędów i ostrzeżeń |
| Kompilacja obu instalatorów Inno Setup | Windows Server 2022 | zaliczona |
| Odczyt ETW z prawdziwej roli Microsoft DNS Server (`probe`) | Windows Server 2022 z rolą DNS | zaliczony — 288 zdarzeń w 15 s, 0 zgubionych |
| Instalacja cicha aplikacji + usługi odbiornika | Windows Server 2022 | usługa działa na koncie `NT SERVICE\DnsMonitorReceiver` |
| Parowanie + instalacja cicha kolektora | Windows Server 2022 | usługa działa na koncie `NT AUTHORITY\LocalService`; instalator bez `/APPROVE=1` odmawia |
| **Test end-to-end**: prawdziwe zapytania DNS → ETW → kolektor → TLS/mTLS → odbiornik → SQLite | Windows Server 2022 | 300 wysłanych zapytań = 300 rekordów w bazie (IP klienta, domena, typ, NOERROR/NXDOMAIN), bez duplikatów |
| Wyłączony odbiornik + restart usługi DNS | Windows Server 2022 | 30/30 zapytań zbuforowanych i dosłanych, 30/30 po restarcie usługi DNS |
| Odinstalowanie | Windows Server 2022 | usługi usunięte, baza danych zachowana |
| Odczyt bazy z konta operatora i z konta spoza grupy | Windows Server 2022 | operator (grupa `DnsMonitorPro-Operatorzy`): odczyt działa; zwykły użytkownik: odmowa |
| Samokontrola interfejsu WPF (7 stron × 2 motywy, zrzuty ekranu) | Windows Server 2022 | 14 zrzutów, 0 wyjątków, 0 błędów wiązań danych — patrz sekcja 4 |

Test end-to-end w CI używa strefy testowej `ci.test` na roli DNS zainstalowanej na maszynie CI, a zapytania wysyła
`Resolve-DnsName` z tej samej maszyny (adres klienta 127.0.0.1).

### Zakres testów automatycznych

| Obszar ze specyfikacji | Testy |
|---|---|
| Poprawność odczytu DNS | korelacja zapytanie/odpowiedź, brak odpowiedzi, odpowiedź bez zapytania, zapytania zignorowane, normalizacja nazw, kodek paczek |
| Buforowanie | numeracja, restart, obcięty zapis po awarii, utrata pliku stanu, przepełnienie → zgłoszenie utraty, zwalnianie segmentów |
| Retransmisja i duplikaty | ponowna paczka, utracone potwierdzenia, restart odbiornika w trakcie, znacznik `last_seq` po restarcie |
| Brak połączenia / restart usług | buforowanie przy wyłączonym odbiorniku i dostarczenie „dokładnie raz” |
| Retencja 180 dni | według czasu zdarzenia, a nie odebrania; usuwanie porcjami |
| Filtry, stronicowanie, eksport | IP, prefiks IP, domena, wieloznaczniki, komputer, typ, status, czas, wyszukiwanie; stronicowanie kluczem; CSV z neutralizacją formuł |
| Identyfikacja komputerów | AD + rekord A, sprzeczny PTR, zdublowane rekordy A, DHCP, zmiana właściciela IP, brak przypisania wstecz, wygasanie |
| Analiza bezpieczeństwa | ruch normalny, pojedyncza przesłanka = obserwacja, ≥ 2 przesłanki, wzrost względem średniej, wzorzec tunelowania, wyjątki, progi |
| Bezpieczeństwo komunikacji | brak certyfikatu, obcy certyfikat, odwołany kolektor, podszywanie się pod inny kolektor, fałszywy odbiornik, ochrona klucza hasłem, przypięcie CA |
| Odporność | pełny dysk (507 + buforowanie), uszkodzona baza (kwarantanna, zachowane parowania), kopia zapasowa |
| Kanał administracyjny | status, ustawienia, dziennik zmian, parowanie, potwierdzanie alertów przez potok nazwany |

## 2. Wydajność — pełna ścieżka przy 100, 500 i 1000 zapytań/s

Pomiar: `tools/DnsMonitor.Bench pipeline`. Ruch generuje źródło symulowane (60 klientów, 5 % nazw unikalnych, 0,5 %
zapytań bez odpowiedzi), a dalej działa **produkcyjny kod z domyślnymi ustawieniami**: korelacja, bufor dyskowy,
HTTPS z mTLS po pętli zwrotnej, odbiornik Kestrel, zapis do SQLite z agregatami. Kolektor i odbiornik w jednym procesie.

Sprzęt: kontener Linux, 4 vCPU Intel Xeon, 15 GB RAM, dysk wirtualny. **Nie jest to pomiar na Windows ani na docelowym sprzęcie.**

| Zapytań/s | Czas | Wygenerowano | Zapisano w bazie | Utracone | Duplikaty | Mediana zaległości* | Maks. zaległość* | CPU (1 rdzeń = 100 %) | Pamięć (szczyt) |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 | 60 s | 5 999 | 5 999 | 0 | 0 | 22 | 38 | 6,3 % | 159 MB |
| 500 | 60 s | 29 998 | 29 998 | 0 | 0 | 152 | 254 | 6,8 % | 222 MB |
| 1000 | 60 s | 59 994 | 59 994 | 0 | 0 | 278 | 524 | 7,6 % | 306 MB |
| 5000 (zapas) | 30 s | 149 964 | 149 964 | 0 | 0 | 1 243 | 2 595 | 16,0 % | 372 MB |

\* liczba zdarzeń wygenerowanych, a jeszcze niezapisanych w bazie, próbkowana co sekundę. Przy 1000 zapytań/s mediana 278
oznacza opóźnienie rzędu 0,3 s od zapytania do zapisu (wynika głównie z interwału wysyłki 500 ms).

Zużycie CPU i pamięci dotyczy łącznie generatora, kolektora i odbiornika w jednym procesie, więc nie jest miarą
obciążenia samego kontrolera domeny. **Zużycia zasobów kolektora na prawdziwym serwerze DNS pod obciążeniem nie zmierzono.**
Sesja ETW przy 100–1000 zdarzeń/s na prawdziwym serwerze również nie była testowana (test na roli DNS obejmował ok. 20 zapytań/s, 0 zgubionych).

## 3. Wydajność bazy SQLite — 20 mln rekordów

Pomiar: `tools/DnsMonitor.Bench db --rows 20000000` (ten sam kontener). Dane: 180 dni, 60 adresów IP, 20 000 domen o
rozkładzie skośnym + 3 % nazw jednorazowych. Czasy „ciepłe” (drugie wykonanie), o ile nie zaznaczono inaczej.

* Zapis: 20 000 000 zdarzeń w 432,5 s = **46 246 zdarzeń/s** (paczki po 2000, z agregatami).
* Rozmiar pliku: **1,82 GB**, czyli ok. **98 B na zdarzenie** łącznie z indeksami i agregatami.

| Operacja | Czas |
|---|---:|
| Historia: pierwsza strona, 24 h (pierwsze wykonanie / kolejne) | 27 ms / 1 ms |
| Historia: pierwsza strona, 180 dni | 1 ms |
| Historia: jeden adres IP, 180 dni (pierwsze wykonanie) | 638 ms |
| Historia: jeden adres IP, 30 dni | 108 ms |
| Historia: dokładna domena, 180 dni | 975 ms |
| Historia: fragment domeny pasujący do wielu nazw, 180 dni | 1 318 ms |
| Historia: fragment domeny pasujący do jednej nazwy, 180 dni | 47 ms |
| Historia: IP + typ TXT + NXDOMAIN, 90 dni | 132 ms |
| Historia: wyszukiwanie tekstowe, 180 dni | 379 ms |
| Historia: 50 kolejnych stron po 200 wierszy | 47 ms łącznie |
| Statystyki: podsumowanie 24 h / 180 dni | 27 ms / 534 ms |
| Statystyki: oś czasu 180 dni (dziennie) | 53 ms |
| Statystyki: TOP 20 komputerów, 30 dni | 17 ms |
| Statystyki: TOP 20 domen, 24 h / 180 dni | 49 ms / 1 398 ms |
| Statystyki: aktywność jednego komputera, 30 dni | 6 ms |
| Eksport CSV 55 835 wierszy (7 MB) | 252 ms |
| Retencja: usunięcie 10 dni (1 111 111 zdarzeń) | 13,0 s |
| Kopia zapasowa całej bazy (1,74 GB) | 1,7 s |
| Kontrola integralności `quick_check` | 4,7 s |

Podczas tego pomiaru wykryto i poprawiono błąd wydajności: sprzątanie słownika domen w retencji trwało kilkanaście
minut (pełny skan tabeli agregatów dla każdej domeny); po poprawce cała retencja trwa 13 s.

### Szacowanie rozmiaru bazy

`rozmiar ≈ średnia liczba zapytań na sekundę × 86 400 × 180 × 98 B`

| Średni ruch (doba) | Rekordów w 180 dni | Szacowany rozmiar |
|---:|---:|---:|
| 2 zapytania/s | 31 mln | ok. 3 GB |
| 10 zapytań/s | 156 mln | ok. 15 GB |
| 30 zapytań/s | 467 mln | ok. 46 GB |

To ekstrapolacja z pomiaru 20 mln rekordów. **Baz większych niż 20 mln rekordów nie testowano** — czasy zapytań po
indeksach rosną wolno, ale zapytania przeglądające cały zakres (TOP domen z 180 dni, wyszukiwanie fragmentu nazwy)
będą proporcjonalnie wolniejsze. Rzeczywisty ruch 60 stacji warto zmierzyć po kilku dniach pracy (Dashboard pokazuje
rozmiar bazy i liczbę rekordów) i w razie potrzeby skrócić retencję lub ustawić limit rozmiaru.

## 4. Interfejs — samokontrola na Windows

Aplikacja ma tryb `DnsMonitorPro.exe --smoke <katalog>`: otwiera okno, przechodzi przez wszystkie strony w obu motywach
na danych zebranych w teście end-to-end, zapisuje zrzut każdej strony i kończy pracę kodem błędu, jeśli wystąpił
wyjątek, błąd wiązania danych lub komunikat błędu na stronie. Zrzuty są artefaktem workflow (`DnsMonitorPro-zrzuty-ekranu`);
przykłady z tego przebiegu: `docs/img/`.

Ten test wykrył trzy błędy, których nie widać było przy kompilacji, i wszystkie zostały poprawione:

1. model wykresu OxyPlot był podpinany do dwóch kontrolek po ponownym wejściu na stronę (wyjątek),
2. przełączanie motywu podmieniało słownik stylów Fluent zamiast własnej palety (kontrolki w starym stylu, nieczytelne menu),
3. odczyt licznika zgubionych zdarzeń ETW po zatrzymaniu sesji kończył polecenie `probe` błędem.

Maszyna CI ma ekran 1024×768, więc zrzuty pokazują okno w minimalnej szerokości (1080 px). **Wyglądu na ekranach
Full HD i 4K oraz skalowania DPI nie oglądałem** — układ jest oparty na jednostkach niezależnych od DPI i manifeście
PerMonitorV2, ale wymaga to obejrzenia na docelowym monitorze. Ręcznego „przeklikania” aplikacji (filtry, eksport
z okna dialogowego, parowanie z interfejsu, zmiana ustawień) nie wykonywano — te funkcje są pokryte testami na poziomie
modeli danych i kanału administracyjnego, nie interfejsu.

## 5. Czego nie zweryfikowano

* **Windows Server 2019** — test na prawdziwej roli DNS wykonano na Windows Server 2022 (obraz Windows Server 2019
  nie jest już dostępny w GitHub Actions). Dostawca ETW i identyfikatory zdarzeń są wg dokumentacji Microsoft takie
  same od Windows Server 2016, ale na 2019 należy to potwierdzić poleceniem `DnsMonitor.Collector.exe probe 15`.
* **Kontroler domeny i Active Directory** — maszyna CI nie należy do domeny. Identyfikacja komputerów przez LDAP jest
  pokryta testami jednostkowymi na atrapie katalogu; zapytania do prawdziwego AD nie były wykonywane. Nie sprawdzono
  też działania konta LocalService na kontrolerze domeny z utwardzonymi zasadami (GPO).
* **Zapytania z innych komputerów i VLAN-ów** — w CI klientem był tylko 127.0.0.1.
* **Interfejs uruchamiany przez operatora** — odczyt bazy z konta operatora sprawdzono narzędziem wiersza poleceń
  (ta sama warstwa dostępu do danych); samą aplikację okienkową uruchamiano w CI tylko jako administrator.
* **Reguła zapory, kreator instalatora w trybie interaktywnym, aktualizacja wersji „na wierzch”** — w CI wykonano
  tylko instalację cichą i odinstalowanie.
* **Plik dzierżaw DHCP z kontrolera Omada** — parser CSV jest przetestowany na danych przykładowych; rzeczywistego
  eksportu z Omada nie miałem do dyspozycji, kolumny mogą wymagać dopasowania.
* **Długotrwała praca** (tygodnie), zachowanie przy rzeczywistym zapełnieniu dysku oraz wyświetlanie na ekranie 4K —
  nie testowano.
* Instalatory nie są podpisane cyfrowo.
