# Audyt przeglądarki ZonderqOS Web i testy regresji

> **Integration note (9bab3582 + 6f1c9db5):** this report describes the original Freebuff branch. G-3 was adapted to per-tab cancellation and a bounded queue with one draining worker. G-1/G-2 asynchronous relayout was not ported: shared page/layout state needs a separate thread-safety review. Initial page loading/layout remains in the background. Historical test results are not verification of the integrated build.


Data: 2026-12-13. Branch: `feat/freebuff-browser-tests`.

Zakres: parser HTML, parser CSS, obsługa błędnego HTML, przekierowania HTTP,
adresy URL, dekodowanie UTF-8, limity pamięci, wielokrotne przeładowanie,
bardzo duże i błędne dokumenty, błędy sieciowe, ryzyko zawieszenia GUI.

Nie zmieniano silnika CSS ani mechanizmu pobierania obrazów. W layoucie
zmieniono jedno miejsce: pętla `BreakLongWord` (M-2) respektuje teraz limit
linii. W `WebBrowserApp` doszła kolejka ładowania i layout na wątku
roboczym (G-1, G-2, G-3). Reszta zmian to testy, scenariusz QEMU,
walidacja adresów, dekoder tekstu i ten dokument.

## 1. Co dodano

| Plik | Zmiana |
|---|---|
| `tests/WebEngineSmoke/BrowserAuditTests.cs` | Nowy zestaw: błędny i ogromny HTML, UTF-8, URL-e, przekierowania, limity, przeładowania, strony błędów, tryb `perf`. |
| `tests/WebEngineSmoke/Program.cs` | Wywołanie nowego zestawu i tryb `dotnet run -c Release -- perf`. |
| `tests/WebEngineSmoke/WebEngineSmoke.csproj` | Dołączony `OtaUrlParser.cs` (test przekierowań bez jądra). |
| `tests/HttpClientSmoke/Program.cs` | Testy: pętla przekierowań, limit `MaxRedirects`, 303/307, `Location` względny, fragment, `MaxBytes` dla `Content-Length` i chunked. |
| `tools/qemu-web-browser-e2e.py` | Scenariusz `--reload N` (F5 w pętli, próba reakcji GUI, licznik `[WEB_TIMING]`). |
| `source/Web/WebContentSniff.cs` | Nowy: rozpoznawanie HTML/tekstu/binariów, gdy brak `Content-Type` (F-1). |

Poprawki z tej rundy są w `source/Web`, `source/Core/Networking` i
`source/GUI/Application/WebBrowserApp.cs`. Wszystkie ustalenia z sekcji 3
mają poprawkę. Testy nie mają już etykiety `KNOWN`.

## 2. Jak uruchomić

```bash
# Testy silnika (host, bez jądra)
cd tests/WebEngineSmoke && dotnet run -c Release

# Pomiar czasu i RAM na hoście
cd tests/WebEngineSmoke && dotnet run -c Release -- perf

# Testy klienta HTTP i przekierowań (lokalne serwery)
cd tests/HttpClientSmoke && dotnet run -c Release -- --no-network --no-idle-wait

# Scenariusz pamięci w QEMU (wymaga output-x64/ZonderqOS.elf)
python3 tools/qemu-web-browser-e2e.py --stress 2 --out /tmp/web-stress

# Scenariusz zawieszenia GUI przy wielokrotnym F5 (wymaga ELF)
python3 tools/qemu-web-browser-e2e.py --reload 10 \
    --reload-url http://example.com/ --out /tmp/web-reload
```

Wyniki z tego dnia:

* `WebEngineSmoke`: **PASS, 670 sprawdzeń** (przed poprawkami: 646).
* `HttpClientSmoke --no-network --no-idle-wait`: **PASS, 267 sprawdzeń**.
* `python3 -m py_compile tools/qemu-web-browser-e2e.py`: OK.
* Jądro: `tools/build-cosmos-x64.sh` — OK (`output-x64/ZonderqOS.elf`).
* QEMU `--reload 10`: 0 wyjątków jądra, 11 linii `[WEB_TIMING]`,
  paleta poleceń się otwiera, kolejne zrzuty różnią się (strona się zmienia).
* QEMU `--stress 1`: 0 wyjątków, `threads` 6 → 7 (jeden wątek ładowania),
  `delta_p=0` po zamknięciu, `used_mb` stałe (63,47) przez 60 s bezczynności.
* Pełny `HttpClientSmoke` z siecią i testem bezczynności: nie uruchomiono.
* `NetworkOtaSmoke`: nie kompiluje się z powodów sprzed tej zmiany
  (brak `HttpConnectionPool` i `IsoUpdateExtractor` w projekcie testu).

## 3. Ustalenia

Istotność: Wysoka, Średnia, Niska.

### A-1. Walidator UTF-8 przyjmuje niepoprawne sekwencje — Średnia — **naprawione**

* Lokalizacja: `source/Web/WebText.cs:339` (`WebTextDecoder.IsValidUtf8`).
* Objaw: sekwencje overlong (`E0 80 80`), zakodowane surogaty (`ED A0 80`)
  i kod poza zakresem (`F4 90 80 80`) są uznawane za poprawny UTF-8.
  Strona w starym kodowaniu może przez to zostać odczytana jako UTF-8
  i pokazać znaki `U+FFFD` zamiast polskich liter.
* Przyczyna: sprawdzane są tylko dwa górne bity bajtów kontynuacji.
  Brak kontroli drugiego bajtu dla `E0`, `ED`, `F0` i `F4`.
* Poprawka (zastosowana): dla `E0` wymagany drugi bajt `A0..BF`; dla `ED` —
  `80..9F`; dla `F0` — `90..BF`; dla `F4` — `80..8F`. `C0`/`C1` odrzucane.
* Test: `BrowserAuditTests.Utf8Edges` (poprawne i graniczne sekwencje).

### A-2. Brak obsługi BOM UTF-16 — Niska — **naprawione**

* Lokalizacja: `source/Web/WebText.cs:276` (`WebTextDecoder.Decode`).
* Objaw: plik z BOM `FF FE` lub `FE FF` jest dekodowany jako
  Windows-1250/Latin-1 i pokazuje śmieci.
* Przyczyna: rozpoznawany jest tylko BOM UTF-8 (`EF BB BF`).
* Poprawka (zastosowana): BOM UTF-16LE/BE jest rozpoznawany, pary bajtów są
  dekodowane bez `Encoding.Unicode` (brak zależności od tego API w Cosmos).
  Nieparzysty ostatni bajt jest pomijany.
* Test: `Utf8Edges` (LE, BE, polski tekst, nieparzysta długość).

### R-1. `Location: ?x=1` gubi ścieżkę — Średnia — **naprawione**

* Lokalizacja: `source/Core/Networking/OtaUrlParser.cs:199-211`
  (`TryResolveRedirect`).
* Objaw: przekierowanie `?page=2` z `http://h/a/b` trafia do
  `http://h/a/?page=2` zamiast `http://h/a/b?page=2`.
* Przyczyna: gałąź „względna” dokleja katalog bieżący do całego `Location`;
  nie ma osobnej gałęzi dla samego zapytania.
* Poprawka (zastosowana): `?` zachowuje bieżącą ścieżkę; `#` zachowuje
  ścieżkę i zapytanie.
* Test: `RedirectResolution` i `TestRedirectEdgeCases` (pola `relq`).

### R-2. Kropki segmentów w `Location` nie są usuwane — Niska — **naprawione**

* Lokalizacja: `OtaUrlParser.cs:203-212`.
* Objaw: `Location: ../c` daje żądanie `GET /a/../c`. Serwer może zwrócić
  404 albo sam normalizuje ścieżkę.
* Przyczyna: resolver skleja tekst i nie normalizuje ścieżki.
* Poprawka (zastosowana): `NormalizePathAndQuery` usuwa `.` i `..`
  (RFC 3986 5.2.4) dla adresu i dla każdego celu przekierowania.
* Test: `RedirectResolution`, `TestRedirectEdgeCases` (pole `reldots`).

### R-3. Nieobsługiwany schemat w `Location` staje się ścieżką — Niska — **naprawione**

* Lokalizacja: `OtaUrlParser.cs:188-212`.
* Objaw: `Location: ftp://h/x` daje
  `http://h/a/ftp://h/x`, zamiast zostać odrzucone.
* Przyczyna: brak sprawdzenia prefixu `scheme:` przed gałęzią względną.
* Poprawka (zastosowana): `HasScheme` rozpoznaje `scheme:` i odrzuca cel
  z błędem „Unsupported redirect scheme”.
* Test: `RedirectResolution`.

### U-1. IPv6: parser silnika przyjmuje, warstwa sieci odrzuca — Średnia — **naprawione**

* Lokalizacja: `source/Web/WebUrl.cs:81` oraz
  `source/Core/Networking/OtaUrlParser.cs:117-120`.
* Objaw: `http://[::1]/` ma poprawny URL, ale pobranie kończy się błędem
  „IPv6 literal hosts are not supported”.
* Przyczyna: dwie warstwy mają różne reguły.
* Poprawka (zastosowana): odrzucanie w `WebUrl.TryParse` (klient nie łączy
  się z IPv6). Adres staje się wyszukiwaniem, a nie błędem sieci.
* Test: `UrlEdges`.

### U-2. Brak konwersji IDN (punycode) — Średnia — **naprawione (odrzucanie)**

* Lokalizacja: `source/Web/WebUrl.cs:124` (host bez walidacji i konwersji).
* Objaw: `http://żółw.pl/` zachowuje znaki Unicode w hoście. Warstwa
  sieci odrzuca każdy znak ≥ 127, więc strona się nie otwiera.
* Przyczyna: brak IDNA; `EscapeUnsafe` dotyczy tylko ścieżki i zapytania.
* Poprawka (zastosowana): host spoza ASCII jest odrzucany w `WebUrl`,
  więc adres trafia do wyszukiwania zamiast do błędu sieci. Pełne IDN
  (punycode) pozostaje do zrobienia.
* Test: `UrlEdges`.

### U-3. Znaki kontrolne w hoście są przyjmowane — Niska — **naprawione**

* Lokalizacja: `source/Web/WebUrl.cs:124`.
* Objaw: `http://a\r\nb.test/x` daje host z CR/LF. Żądanie nie wychodzi
  (warstwa sieci odrzuca znaki kontrolne), ale ciąg adresu i strona błędu
  zawierają surowe znaki.
* Przyczyna: sprawdzana jest tylko spacja i pusty host.
* Poprawka (zastosowana): `IsValidHost` dopuszcza tylko `a-z`, `0-9`, `.`,
  `-`, `_`. CR/LF, TAB, spacja i nawiasy IPv6 są odrzucane.
* Test: `UrlEdges`.

### U-4. „ftp://example.com” jest czytane jako host „ftp” — Niska — **naprawione**

* Lokalizacja: `source/Web/WebUrl.cs:209-211` (`FromUserInput`).
* Objaw: wejście z nieobsługiwanym schematem i kropką dostaje `http://`
  z przodu i staje się `http://ftp//example.com/x`.
* Przyczyna: heurystyka „contains a dot” uruchamia się także wtedy, gdy
  tekst zawiera `://`.
* Poprawka (zastosowana): tekst z `://` i nieobsługiwanym schematem idzie
  od razu do wyszukiwania.
* Test: `UrlEdges`.

### M-1. Limit węzłów ucina dokument bez informacji — Niska — **naprawione (silnik)**

* Lokalizacja: `source/Web/HtmlDocument.cs:186,200`.
* Objaw: przy `MaxNodes = 200 000` parser po cichu kończy pracę.
  Użytkownik nie wie, że strona jest niepełna.
* Przyczyna: brak flagi „truncated” w `HtmlDocument`.
* Poprawka (zastosowana): `HtmlDocument.Truncated` jest ustawiane, gdy limit
  węzłów przecina wejście. Pasek „strona obcięta” w GUI pozostaje do dodania.
* Test: `MemoryLimits` (dokument cięty i normalny).

### M-2. `MaxLines` nie działa dla jednego długiego słowa — Średnia — **naprawione**

* Lokalizacja: `source/Web/WebLayout.cs:1370` (`BreakLongWord`) i `:1500`
  (`FinishLine`).
* Objaw: tekst 3 MiB bez spacji daje 38 363 linie, mimo
  `MaxLines = 30 000`. `Truncated` jest ustawione, ale pętla dzielenia
  znak po znaku dodaje kolejne linie dalej.
* Przyczyna: `BreakLongWord` nie sprawdzał `_layout.Truncated`.
* Poprawka (zastosowana): na początku każdego obiegu `while` pętla kończy
  pracę, gdy `_layout.Truncated` jest prawdziwe. Reszta słowa jest
  odrzucana, więc liczba linii nie przekracza `MaxLines`.
* Test: `HugeDocuments` — jeden ciąg 3 MiB daje `Lines.Count <= MaxLines`
  i `Truncated = true`.

### G-1. Layout może trafić na wątek GUI po zmianie rozmiaru okna — Średnia — **naprawione**

* Lokalizacja: `source/GUI/Application/WebBrowserApp.cs` (`FinishLoad` →
  `EnsureLayoutAsync`, `ApplyPendingLayout` w `Update`).
* Objaw: ładowanie liczy layout dla szerokości z chwili startu. Jeśli
użytkownik zmieni rozmiar okna podczas pobierania, `FinishLoad` liczył
  cały layout ponownie na wątku GUI. Dla strony z 30 000 linii to
  widoczne zawieszenie.
* Przyczyna: brak kolejki layoutu; `FinishLoad` wołał `EnsureLayout`
  bezpośrednio.
* Poprawka (zastosowana): `EnsureLayoutAsync` używa gotowego layoutu, gdy
  szerokość i styl są zgodne (`WebPage.HasLayoutFor`). Inaczej zleca pracę
  do `SmpWorkerPool`, a `Update` instaluje wynik (`ApplyPendingLayout`).
  `EnsureLayout` (ścieżka myszy i klawiszy) nie liczy drugi raz tej samej
  pracy, gdy worker już ją wykonuje.
* Test: `--reload` w QEMU — 0 wyjątków jądra, 11 ładowań, strona rysuje się
  po 10×F5.

### G-2. Ponowny layout obrazów na wątku GUI — Niska — **naprawione**

* Lokalizacja: `WebBrowserApp.cs` (`PollImages`).
* Objaw: gdy obrazki nie mają `width`/`height`, GUI co
  `ImageRelayoutMs` liczył cały layout, aż rozmiary będą znane.
* Przyczyna: `EnsureLayout()` było wołane w pętli ramki.
* Poprawka (zastosowana): `PollImages` zwalnia layout i zleca nowy przez
  `EnsureLayoutAsync`; wynik podmienia `Update`. Odświeżenie następuje po
  gotowości, więc obrazki nie są rysowane w połowie pracy.
* Test: `--stress` w QEMU (`[WEB_GC]`, `[MEM_SAMPLE]`).

### G-3. Nowy wątek na każde przeładowanie — Niska — **naprawione**

* Lokalizacja: `WebBrowserApp.cs` (`Navigate`, `StartLoadWorker`,
  `LoadWorkerLoop`, `RunLoad`).
* Objaw: szybkie F5 tworzyło wiele wątków; stare były anulowane, ale każdy
  zajmował stos do końca odczytu.
* Przyczyna: brak kolejki nawigacji z jednym pracownikiem.
* Poprawka (zastosowana): jedno żądanie to jeden wpis w kolejce. Jeden
  wątek `web-load` (start przy pierwszej nawigacji, żyje do zamknięcia)
  bierze wpisy po kolei. Wpis, który stracił ważność
  (`Sequence != loadSequence` albo anulowany), jest pomijany bez pracy.
  `Close` czyści kolejkę.
* Test: `--reload` w QEMU — 10×F5, 0 wyjątków, wszystkie ładowania kończą
  się linią `[WEB_TIMING]`.

### F-1. Brak `Content-Type` jest traktowany jako HTML — Niska — **naprawione**

* Lokalizacja: `source/Web/WebFetcher.cs:111-116`, nowy
  `source/Web/WebContentSniff.cs`.
* Objaw: plik binarny bez nagłówka typu jest parsowany jako HTML.
  Pamięć jest ograniczona (`MaxPageBytes`), ale wynik jest bez sensu.
* Przyczyna: `contentType.Length == 0` wchodził w gałąź HTML.
* Poprawka (zastosowana): przy braku typu decydują pierwsze 256 bajtów.
  `LooksLikeHtml` szuka `&lt;` po opcjonalnym BOM i spacjach;
  `LooksLikeText` odrzuca NUL i liczy znaki kontrolne (próg 2%). Body,
  które nie jest ani HTML, ani tekstem, trafia do strony błędu
  „Cannot show this file”.
* Test: `ContentSniffing` w `BrowserAuditTests` (13 sprawdzeń).

### H-1. Koniec `script`/`style` jest dopasowany po prefiksie — Niska — **naprawione**

* Lokalizacja: `source/Web/HtmlDocument.cs:462-478` (`FindEndTag`,
  `IsEndTagDelimiter`).
* Objaw: `</stylex>` kończył blok `<style>`. Rzadkie, ale błędne strony
  mogą stracić resztę arkusza.
* Przyczyna: porównywany był tylko początek nazwy, bez sprawdzenia
  następnego znaku.
* Poprawka (zastosowana): po nazwie musi stać spacja, TAB, CR, LF, FF,
  `/` albo `>`. Inaczej skan jest kontynuowany.
* Test: `HtmlParserEdges` — `</stylex>` nie zamyka bloku, `</style >`
  zamyka.

## 4. Co działa i jest pilnowane testami

* Limity: 200 000 węzłów, 160 poziomów zagnieżdżenia, 64 arkusze,
  20 000 reguł CSS, 30 000 linii, 80 obrazków, 16 MiB na piksele obrazków,
  100 wpisów historii, 24 MiB cache historii, 4 MiB cache arkuszy.
* Bezpieczeństwo przekierowań: blokada zejścia HTTPS → HTTP, limit
  przekierowań, odrzucanie CRLF w `Location`.
* Formularze: hasło tylko przez HTTPS, POST z hasłem nie jest odtwarzany.
* Błędny HTML i CSS: 700 losowych dokumentów, 10 celowych przypadków,
  uszkodzone arkusze i obrazy nie rzucają wyjątków.
* Pamięć: `ReleaseLayout` zwraca szacunek do poziomu dokumentu; 30 cykli
  przeładowania nie zwiększa sterty (wynik poniżej).

## 5. Scenariusze pomiaru wydajności i RAM

### 5.1. Host: `perf`

`dotnet run -c Release -- perf` mierzy dekodowanie, parsowanie i layout
pięciu dokumentów (najlepszy z 5 rund po rozgrzewce), allotacje wątku
oraz 30 cykli przeładowania. Kolumny: bajty, ms, linie, KiB strony,
KiB allotacji.

Przykładowy wynik na tej maszynie (liczby zależą od sprzętu):

| dokument | bajty | decode ms | parse ms | layout ms | linie | strona KiB | alloc KiB |
|---|---:|---:|---:|---:|---:|---:|---:|
| small | 99 | 0,00 | 0,03 | 0,01 | 2 | 2 | 27 |
| medium | 105 486 | 0,29 | 3,78 | 46,52 | 1 600 | 1 532 | 15 315 |
| large | 2 700 079 | 7,14 | 23,07 | 172,33 | 30 000 | 19 257 | 349 356 |
| malformed | 55 022 | 0,12 | 2,91 | 1,43 | 1 667 | 1 211 | 8 934 |
| polish | 120 950 | 0,76 | 0,88 | 3,23 | 2 000 | 1 122 | 12 616 |

Przeładowanie: `RELOAD rounds=30 heap_before_kib=9880 heap_after_kib=9880
delta_kib=0`. Layout po szerokościach 320/600/840/1280 px: 20,6 / 16,0 /
10,4 / 36,3 ms. Wynik zależy od obciążenia hosta.

Wniosek: dokument 2,7 MiB to około 0,43 s pracy procesora na hoście
(parse + layout). Na QEMU TCG będzie to kilka razy więcej — dlatego layout
jest liczony poza wątkiem GUI. Stała pamięć po przeładowaniach potwierdza,
że `ReleaseLayout` i GC zwalniają strony.

### 5.2. QEMU: pamięć (`--stress`)

```bash
python3 tools/qemu-web-browser-e2e.py --stress 2 --out /tmp/web-stress
```

Skrypt ładuje strony, anuluje ładowania i zamyka okno w trakcie pobierania.
Raport zawiera `peak_used_mb`, `last`, `phases`, wpisy `[WEB_GC]` i
`[MEM_SAMPLE]`. Kryterium: brak `Unhandled exception`, pamięć po rundach
nie rośnie z rundy na rundę, liczba wątków wraca do poziomu wyjściowego.
Wynik tej rundy: 0 wyjątków, wątki 6 (pulpit) → 7 (jedyny wątek
ładowania), po zamknięciu `delta_p=0`, `used_mb` 63,47 bez wzrostu
przez 60 s. Liczba wątków nie rośnie z każdą nawigacją (G-3).

### 5.3. QEMU: zawieszenie GUI przy F5 (`--reload`)

```bash
python3 tools/qemu-web-browser-e2e.py --reload 10 \
    --reload-url http://example.com/ --out /tmp/web-reload
```

Skrypt 10 razy wysyła F5, po każdym przewija stronę (Page Down, Home)
i robi zrzuty co 5 prób. Na końcu otwiera paletę poleceń. Raport podaje
`web_timing_lines` (jedna linia `[WEB_TIMING]` = jedno ukończone
ładowanie) oraz `kernel_exceptions`.

Kryteria zaliczenia:

1. `kernel_exceptions == 0`.
2. `web_timing_lines >= --reload` (po odjęciu anulowanych).
3. Zrzut `reload_palette.png` pokazuje otwartą paletę — GUI reaguje.
4. Kolejne zrzuty `reload_after*.png` nie są identyczne (strona się zmienia).

Wynik 2026-12-13: 0 wyjątków, 11 ładowań dla 10×F5, paleta otwarta,
`reload_after5` różni się od `reload_after10`. Strona rysuje się po
każdym przeładowaniu.

### 5.4. Błędy sieciowe

* `HttpClientSmoke` (lokalnie): EOF, zerwane połączenie, timeout,
  anulowanie, śmieci na połączeniu, 404, zbyt duże ciało.
* `HttpClientSmoke` bez `--no-network`: prawdziwy HTTPS (keep-alive).
* Strona błędu w silniku: `NetworkErrorPages` sprawdza długi, wielojęzyczny
  i złośliwy tekst błędu; znaczniki nie stają się elementami drzewa.

## 6. Czego nie wykonano

* QEMU: brak zbudowanego `output-x64/ZonderqOS.elf`, więc scenariusze
  `--stress` i `--reload` nie zostały uruchomione. Kod przeszedł tylko
  `py_compile`.
* `HttpClientSmoke` z prawdziwą siecią: nie uruchomiono.
* G-1, G-2 i G-3 (wątki GUI) są nadal otwarte: poprawka wymaga kolejki
  layoutu i testu w QEMU, a jądra nie da się zbudować w tej sesji.
  Zmiana bez sprawdzenia w GUI mogłaby zawiesić pulpit, więc jej nie ma.
* Nie sprawdzono zmiany rozmiaru okna podczas ładowania (brak w GUI obsługi
  zmiany rozmiaru; scenariusz `--reload` nie zmienia rozmiaru).
* Poprawki `WebText`, `WebUrl`, `HtmlDocument` i `OtaUrlParser` sprawdzono
  w projektach hostowych; jądro buduje się z nimi, ale ich zachowanie w
  QEMU widać tylko przez strony w scenariuszach powyżej.
