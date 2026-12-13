# System Diagnostics i Event Viewer

Disk Doctor pozostał na niezależnym branchu `feat/filesystem-diagnostics`, z czystym worktree i ostatnim commitem `461fd8e1`. Bazą tej zmiany jest `main` w commicie `c77ab13a`.

## Audyt i użycie

| Istniejący mechanizm | Ustalenie i zmiana |
| --- | --- |
| `SystemLogger` i `WriteMessage` | Istniało pięć poziomów, ring 96 wpisów, bufor zapisu i rotacja pliku. Dodano kategorie, identyfikatory, czas od startu, spójne migawki, ograniczenie tekstu i tłumienie powtórek. Zachowano istniejące wejścia i format pliku na dysku. `SystemLogger.Record` przyjmuje jawny typ zdarzenia i zapisuje je w RAM. |
| `SecurityLogger` i widok logów w Ustawieniach | Istniejący dziennik audytowy i widoki plików są nadal dostępne. Rozbudowane okno jest też dostępne jako Event Viewer z menu aplikacji i palety Alt+Spacja. |
| `HardwareSnapshot`, telemetria i `DiagnosticReportBuilder` | Raport wykorzystuje istniejące odczyty sprzętu, alokatora, urządzeń i sterowników Cosmos oraz stan interfejsów z fasady sieciowej. Lista obejmuje również urządzenia bez wiązania i interfejsy bez obsługi przez sterownik. Sekcje inwentarza są ograniczone do 64 pozycji każda. |
| `CrashReportStore` i ekran paniki | Wcześniej ścieżka paniki tworzyła tekst z treścią wyjątku i próbowała zapisywać plik. Przechwytywanie używa jednego rekordu z wartościami skalarnymi i jednego nieblokującego podejścia do zajęcia rekordu. Ekran paniki i istniejące opcje odzyskiwania nadal działają jako osobny etap. |

```text
dmesg -n 25 --category storage --level warn
sysinfo
diagnostics /var/log/system-diagnostics.txt
diagnostics --debug on
diagnostics --debug off
crashinfo show
```

Debug jest domyślnie wyłączony. Uwierzytelniony root może go przełączyć do końca sesji systemowej. `sysreport` korzysta z tego samego generatora co `diagnostics`. `dmesg` pokazuje metadane wszystkim użytkownikom, a treść wpisu tylko rootowi. Odświeżanie Event Viewer reaguje na rewizję bufora, maksymalnie cztery razy na sekundę. Ponownie używa tablic wpisów, indeksów i wierszy szczegółów.

W Event Viewer **F2** zmienia kategorię, **F3** minimalny poziom, **F4** eksportuje wyfiltrowane metadane, **F5** odświeża, a **F6** przełącza między zdarzeniami RAM i dotychczasowymi plikami logów. Wpisz zapytanie, aby wyszukać zdarzenie, i użyj strzałek w górę lub w dół, by wybrać szczegóły. Eksport tworzy nowe `/var/log/event-viewer.txt` i wymaga roota. Istniejący plik można najpierw przenieść do własnego archiwum.

Raporty wybierają jawnie dozwolone pola. Zdarzenie zawiera numer, kategorię, poziom, typ, uptime i licznik powtórzeń. Surowe komunikaty, wyjątki, nazwy dysków, deskryptory urządzeń, adresy sieciowe oraz konfiguracja i tożsamość użytkownika pozostają poza plikami raportów. `crashinfo` preferuje bieżącą migawkę RAM. Starsze raporty obecne na dysku są dostępne rootowi.

## Ograniczenia i integracja

- Rejestrator ogranicza wiadomość do 512 znaków, źródło do 16 znaków, a sprawdzanie powtórek do 16 ostatnich wpisów w pięciosekundowym oknie zakotwiczonym w pierwszym zdarzeniu. Każdy zachowany wpis ma własny numer. Liczniki w oknie odnoszą się do zachowanych wpisów, a współdzielony log historyczny zachowuje dotychczasowe zasady zapisu i rotacji.
- Krytyczne przechwytywanie zapisuje fazę, typ wyjątku według zamkniętego zestawu, HResult i ostatnią próbkę liczników stron i uptime. Brak dostępu do rekordu, twardy reset albo utrata zasilania mogą oznaczać brak migawki. Zapis snapshotu na dysk nie jest częścią obsługi awarii. Istniejący interaktywny ekran i procedura odzyskiwania po błędzie rozruchu mają nadal własne zależności.
- Kategoria producenta jest podawana jawnie przy `SystemLogger.Record` albo wynika z tagu istniejącego wywołania. Integracja szczegółowych zdarzeń sterowników, stosu sieciowego i innych odrębnie rozwijanych podsystemów jest dostępna poprzez ten interfejs. Inwentarz raportu odróżnia status `unbound` zgłoszony przez SDK od jawnego `DriverSupported=false` fasady sieciowej.

## Odtwarzanie

Test hosta korzysta ze źródeł produkcyjnego rejestratora i migawki awarii.

```sh
dotnet run -c Release --project tests/SystemDiagnosticsSmoke
```

Ten worktree ma skrypt x64 przypięty do Cosmos 3.0.99 pod nazwą `build-cosmos-3099-x64.sh`. Wersja testowa włącza wyłącznie polecenie administratora do wysłania 100 000 zdarzeń i podstawienia kontrolowanej migawki wyjątku.

```sh
ZonderqDiagnosticsTest=true zq build -- bash tools/build-cosmos-3099-x64.sh
zqemu timeout -k 15s 35m python3 -u tests/test_system_diagnostics_qemu.py /tmp/system-diagnostics-qemu-run
```

Test korzysta z syntetycznego dysku, uruchamia ZOnderqOS w trybie konsoli, wykonuje test rejestratora, a następnie przechodzi do rzeczywistego GUI. Sprawdza obraz z QMP, wyniki poleceń, filtrowany eksport i brak danych testowych w raportach. Domyślna próba obejmuje 30 cykli otwarcia i zamknięcia oraz 900 sekund bezczynności z otwartym Event Viewer.

## Zmierzona walidacja hosta

| Próba | Wynik |
| --- | --- |
| Test rejestratora z 100 000 zdarzeń po rozgrzaniu | 350,03 ms, pojemność 96, 0 B przyrostu licznika alokacji bieżącego wątku |
| Publikacja migawki awarii | 0 B w zmierzonej, rozgrzanej ścieżce hosta |
| Istniejące testy kontraktowe logowania, paniki i GUI | 34 testy i 100 subtestów przeszły |
| Cosmos SDK 3.0.99 x64 | Release NativeAOT, ELF i ISO opublikowane w worktree. Bramka `zq build compile-x64` bez flagi testowej przeszła |

## Wyniki runtime QEMU

Przebieg 12 grudnia uruchomiono przez `zqemu` na obrazie Cosmos 3.0.99 x64. Gość Q35 działał pod TCG z 768 MiB RAM i syntetycznym dyskiem FAT32.

- **100 000 zdarzeń** w 1,49 s według zegara używanego przez jądro. Bufor zachował 96 wpisów, a test powtórek zliczył 100 wystąpień w jednym wpisie. Przed pętlą i po niej alokator raportował 181 714 wolnych stron po 4096 B.
- **30 cykli** otwarcia i zamknięcia Event Viewer. Automat potwierdził obecność banera aplikacji i powrót pulpitu w każdym cyklu.
- **900,014 s bezczynności** między zapisanymi klatkami hosta. Po próbie Event Viewer nadal był widoczny, zareagował na zamknięcie i umożliwił uruchomienie polecenia zbierającego trzecią próbkę RAM.
- **Polecenia i prywatność.** Sprawdzono `dmesg`, `sysinfo`, `diagnostics` i `crashinfo`. Filtrowany eksport zawierał jeden wpis Storage/Error z licznikiem 100 powtórzeń. Eksport i raport systemowy nie zawierały wprowadzonych do testu ciągów imitujących hasło, token i cookie. Migawkę wyjątku podstawiono przez testowy punkt wejścia korzystający z mechanizmu używanego przez ekran paniki.

| Próbka gościa | Uptime gościa | Zajęte bajty | Zajęte MiB | Wolne bajty |
| --- | ---: | ---: | ---: | ---: |
| Przed cyklami GUI | 51 s | 133 410 816 | 127,23 | 671 358 976 |
| Po 30 cyklach | 209 s | 135 049 216 | 128,79 | 669 720 576 |
| Po bezczynności | 1090 s | 135 901 184 | 129,61 | 668 868 608 |

Po cyklach zużycie wzrosło o 1,56 MiB, a między drugą i trzecią próbką o 0,81 MiB. To pomiar RAM całego gościa.

Dwa początkowe przebiegi ujawniły błędy automatu w rozpoznawaniu okna. Porównanie całej klatki dopuszczało paletę, a porównanie paska tytułu zależało od fokusu. Porównanie stałego banera rozwiązało oba problemy i przeszło wszystkie 30 cykli. Ostatni proces testowy zwrócił kod 1 po pobraniu końcowego raportu, ponieważ pierwotna asercja oczekiwała około 900 s także na zegarze gościa. Uptime gościa wzrósł o 881 s. Poprawiona asercja mierzy czas bezczynności zegarem monotonicznym hosta i osobno sprawdza postęp uptime gościa. Przeszła ponowną walidację na zapisanych klatkach i próbkach z rzeczywistego przebiegu, a także odrzuciła próbę krótszą niż 900 s i nieruchomy uptime.

SHA-256 testowego ISO `33a11a8cdcc8fc0ba6a6c7da82564affcfff6fa834b7319db61ee1e65fb7060b`.

## Zmienione pliki

- `Kernel.cs`
- `ZonderqOS.csproj`
- `docs/system-diagnostics.md`
- `source/Core/CrashReportStore.cs`
- `source/Core/DiagnosticReportBuilder.cs`
- `source/Core/KernelPanic.cs`
- `source/Core/MemoryGuardian.cs`
- `source/Core/RecoveryMode.cs`
- `source/Core/SystemLogger.cs`
- `source/GUI/Application/AppRegistry.cs`
- `source/GUI/Application/SystemLogApp.cs`
- `source/GUI/GuiManager.cs`
- `source/Shell/Command.cs`
- `source/Shell/Commands/CmdCrashInfo.cs`
- `source/Shell/Commands/CmdDmesg.cs`
- `source/Shell/Commands/CmdSysInfo.cs`
- `source/Shell/Commands/CmdSysReport.cs`
- `source/SystemCore/Diagnostics/DiagnosticsSelfTest.cs`
- `tests/SystemDiagnosticsSmoke/Program.cs`
- `tests/SystemDiagnosticsSmoke/SystemDiagnosticsSmoke.csproj`
- `tests/test_system_diagnostics_qemu.py`
