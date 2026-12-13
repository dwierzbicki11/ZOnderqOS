# Disk Doctor i audyt FAT32

## Uruchamianie

Zaloguj się jako root i sprawdź indeks poleceniem `lsblk`. `part1` oznacza indeks `1`. Raport jest wypisywany w konsoli. Przekierowanie powłoki może zapisać go na innym woluminie.

```text
diskdoctor info 1
diskdoctor scan 1
diskdoctor scan 1 --read-data
diskdoctor scan 1 > /var/log/diskdoctor.txt
```

Użyj niezamontowanego woluminu albo wstrzymaj zapisy przed skanem. Operacje równoległe mogą zmienić FAT lub katalog podczas odczytu. Disk Doctor używa partycji wybranej w chwili wywołania. Raport zawiera etap skanowania, postęp, położenie wykrytych usterek, liczniki i status zakończenia. Status `incomplete` oznacza, że nie udało się wykonać wszystkich zaplanowanych odczytów lub kontroli.

## Audyt istniejącej implementacji

| Obszar | Stan przed zmianą | Disk Doctor |
| --- | --- | --- |
| Geometria i kopie FAT | `FilesystemSignatureProbe` i Cosmos `FatBootSector` służą do wykrywania typu. `DiskFormattingEngine` weryfikuje struktury tworzone podczas formatowania. | Sprawdza granice BPB, sygnaturę, zapasowy BPB, pojemność i początkowe wpisy FAT. Porównuje znaczące 28 bitów wszystkich wpisów odpowiadających obszarowi danych i wpisom zastrzeżonym. Respektuje wyłączenie mirroringu i wybór aktywnej FAT. |
| Łańcuchy i katalogi | `FatTable.GetChain` ogranicza długość przejścia i zatrzymuje się na samozapętleniu przy obsłudze pliku. Brak audytu własności klastrów całej partycji. | Wykrywa cykle, współdzielenie, osierocenie, niedozwolone ogniwa, rozbieżność rozmiaru z łańcuchem, błędy wpisów 8.3, sekwencji LFN, atrybutów, etykiet oraz `.` i `..`. |
| Wolne miejsce | Sonda używa licznika FSInfo z opcjonalnym zliczaniem we wczesnym obszarze małych FAT. | Sprawdza sygnatury i zakres pól FSInfo, zlicza całą aktywną FAT i porównuje wynik. Nieaktualna wartość szacunkowa jest ostrzeżeniem. |
| Błędy I/O | `Fat32DiagnosticHelper` oferuje osobny test zapisu 4 KiB, odczytu kontrolnego i sprzątania na zweryfikowanej partycji systemowej. Operacje powłoki i VFS już zgłaszają błędy. | Raportuje błąd odczytu z sektorem względem partycji i rodzajem struktury. Bity FAT[1] pozwalają zgłosić stan woluminu po nieprawidłowym zamknięciu i historyczny błąd I/O. Błędy spoza `IOException` kończą skan jako `SCAN_ERROR`/`incomplete` zamiast uciekać do powłoki, a konstruktor odrzuca rozmiar sektora spoza zakresu 512–4096 B (potęga dwójki), liczbę bloków 0 oraz puste delegaty. Test FAT32 weryfikuje zapisany wzorzec bajt w bajt (nie tylko sumę) i odróżnia błędy I/O (`io_error`) od pozostałych wyjątków. |
| Dane i pamięć | `cp` i schowek menedżera plików używają buforów o stałej wielkości i domykają strumienie w `using`. | `--read-data` odczytuje sektory zajęte przez logiczną zawartość plików sektor po sektorze. FAT32 nie udostępnia sum plików. |
| Sprzątanie | `cp` próbuje usunąć nowo utworzony plik po wyjątku. `ShadowFileTransaction` usuwa plik roboczy po zamknięciu transakcji i ma ścieżkę odzysku. | Skaner nie otwiera uchwytów VFS. W `finally` zwalnia referencję do mapy klastrów, także po przerwanym odczycie. |

Mapa wykorzystuje trzy bity na klaster i ma limit 8 MiB. Pozostałe robocze dane to trzy bufory sektorowe, do 64 poziomów katalogów i stała liczba liczników. Skan przekraczający limit mapy kończy się `SCAN_LIMIT` przed jej alokacją. Szczegóły ograniczają się do pierwszych 40 błędów, a raport podaje całkowitą liczbę błędów. Skan wykrywa niespójności w strukturach FAT32. Porównywanie powielonych nazw w katalogu, walidacja całej treści Unicode LFN i sum kontrolnych plików pozostają poza zakresem. [Specyfikacja FAT firmy Microsoft](https://academy.cba.mit.edu/classes/networking_communications/SD/FAT.pdf)

## Odporność na utratę zasilania

- `Disk.CreateFile` zapisuje bezpośrednio przez `File.WriteAllText`. `cp` i schowek GUI zapisują bezpośrednio pod nazwą docelową. Przerwanie zapisu może zostawić niepełne dane. Sprzątanie po wyjątku działa, gdy proces wykonuje obsługę błędu.
- `Disk.MoveFile` usuwa istniejący cel przed zmianą nazwy. W Cosmos 3.0.99 `FatInodeOperations.Rename` tworzy docelowy wpis katalogowy przed usunięciem źródła, a przy przeniesieniu katalogu aktualizuje jeszcze `..`. Zanik zasilania pomiędzy zapisami może pozostawić dwa wpisy ze wspólnym łańcuchem lub nieaktualny wpis nadrzędny.
- Procedury zapisu ustawień i kont mają osobne mechanizmy lokalne. `ShadowFileTransaction` zapisuje `.new`, przesuwa pierwotny plik do `.bak` i po restarcie próbuje odzyskać brakujący plik główny. Trwałość sekwencji zależy od kolejności zapisów metadanych i zachowania kontrolera.
- Audyt IL pakietów Cosmos 3.0.99 potwierdził, że `FatFileOperations.Fsync` aktualizuje wpis katalogowy i dochodzi przez `FatSuperblock.Flush` do `IBlockDevice.Flush`. Domknięcie uchwytu VFS wywołuje `Release`, które wywołuje `Fsync`. To punkty synchronizacji. Między zmianami FAT, katalogu, danych i ACL nadal istnieją okna utraty spójności.

### Ustalenie dla Cosmos SDK 3.0.99

Zarówno `FatFileOperations.Read`, jak i `Write` alokują bufor o rozmiarze klastra dla pojedynczej operacji. `FatInode.ResolveChain` przechowuje listę klastrów pliku, więc strumieniowe kopiowanie ogranicza bufor aplikacji, lecz pamięć VFS nadal zależy od długości łańcucha. Zmiana tego zachowania należy do SDK. Punkty do weryfikacji upstream to ponowne użycie bufora, iteracja po łańcuchu bez pełnej listy oraz testy awarii pomiędzy zapisami podczas zmiany nazwy. Disk Doctor sprawdza sektory przez `Partition.ReadBlock` i omija alokacje ścieżki VFS. [Pakiet Cosmos.Kernel.System 3.0.99](https://www.nuget.org/packages/Cosmos.Kernel.System/3.0.99)

## Testy

```sh
flock -w 3600 /tmp/zonderq-build.lock tools/build-cosmos-x64.sh
flock -w 7200 /tmp/zonderq-qemu.lock python3 tests/test_disk_doctor_qemu.py /tmp/diskdoctor-qemu-run
```

Polecenie budowania zakłada dostępność współdzielonego skryptu `tools/build-cosmos-x64.sh`. W tym worktree użyto obrazu utworzonego wcześniej przez `dotnet publish -c Debug -r linux-x64 --no-restore -o output-x64 -p:NuGetAudit=false -p:UseSharedCompilation=false`.

Skrypt tworzy niezależne, syntetyczne obrazy oraz przechowuje raporty i log szeregowy we wskazanym katalogu. Opcja `--no-inject-read-error` pomija dodatkowy obraz z wstrzykniętym błędem I/O. Nośnik systemowy służy wyłącznie do startu gościa i zapisu raportów testowych. Test oczekuje zerowej liczby zapisów QEMU oraz identycznego SHA-256 każdego badanego obrazu po wyłączeniu maszyny. [Dokumentacja QEMU blkdebug](https://www.qemu.org/docs/master/devel/testing/blkdebug.html)

### Kontrole lokalne

- 12 testów kontraktowych istniejącej diagnostyki `sysbench`.
- 42 asercje istniejących testów transakcji kont i pliku `shadow`.
- Skaner uruchomiony na hoście zaakceptował aktywną FAT nr 1 przy wyłączonym mirroringu i celowo uszkodzonej nieaktywnej FAT nr 0. Zgłosił `READ_IO` po wstrzyknięciu błędu odczytu sektora FSInfo. Syntetyczna geometria wymagająca 9 289 718 bajtów mapy zakończyła się `SCAN_LIMIT` przed alokacją.
- Ocena utraty zasilania opiera się na kolejności operacji w kodzie i zasymulowanych niespójnościach metadanych. Testy `ShadowFileTransactionSmoke` obejmują odzysk po stanach przejściowych transakcji kont.

### Wyniki QEMU

QEMU 11.1.2, maszyna Q35, TCG, 512 MiB RAM. Gość uruchomił się na obrazie wygenerowanym z Cosmos SDK 3.0.99. Test wykonano pod blokadą `/tmp/zonderq-qemu.lock`.

| Obraz | Wynik w gościu | I/O QEMU |
| --- | --- | --- |
| Poprawny 1 GiB | `info` pokazało geometrię, UUID i FSInfo. Pełny przebieg odczytał 32 768 sektorów pliku 16 MiB, użył mapy 195 647 bajtów i zakończył się z 0 błędów i 0 ostrzeżeń. Powtórny skan metadanych osiągnął 100% z wynikiem 0/0. | 49 493 odczyty, 0 zapisów |
| Uszkodzony 128 MiB | 10 błędów i 3 ostrzeżenia. Raport zawierał niezgodność backup BPB, pętlę, wspólny łańcuch, 1 osierocony klaster, 1 sektor różniący kopie FAT, błędne wpisy katalogowe i niespójny FSInfo. Wykryto też flagi brudnego zamknięcia i wcześniejszego błędu I/O. | 4 152 odczyty, 0 zapisów |

W drugim przebiegu powtórzono oba powyższe wyniki i dodano niezależny obraz 128 MiB ze wstrzykniętym przez `blkdebug` błędem EIO. QEMU zarejestrował nieudaną operację odczytu. Disk Doctor podał `READ_IO | active FAT at partition LBA 52: SATA Fatal error: Command aborted` i zakończył ten skan jako `incomplete`. Na obrazie z błędem wykonano 188 udanych odczytów i 0 zapisów.

Porównanie SHA-256 przed i po uruchomieniu potwierdziło identyczną zawartość wszystkich badanych obrazów w obu przebiegach.
