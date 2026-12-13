# ZonderqOS – Raport techniczny wdrożenia pełnego SMP/SMT (Cosmos Gen3 3.0.100)

## 1. Architektura i warstwy rozwiązania

### 1.1. Natywny bootstrap AP i tożsamość per-CPU (x64)
- **Baza 3.0.100**: Skrypty `tools/port-cosmos-3095-native.py` i `tools/build-cosmos-3095-local.sh` zostały sparametryzowane zmiennymi `ZONDERQ_COSMOS_TAG=v3.0.100` i `ZONDERQ_COSMOS_VERSION=3.0.100` oraz rozszerzone o flagę `ZONDERQ_3100_SMP=true`.
- **Sloty GS per-CPU (`src/Cosmos.Kernel.Native.X64/CPU/Interrupts.s`)**:
  - `gs:[0]` = gęsty logiczny `cpuId` (`0..N-1`, BSP = `0`)
  - `gs:[8]` = stan AP (`1` = native parked, `2` = managed online)
  - `gs:[16]` = `_context_switch_target_rsp`
  - `gs:[24]` = `_context_switch_is_new_thread`
  - `gs:[32]` = `_temp_is_new_thread`
  - `gs:[40]` = `_irq_last_error_code`
- **Przejście AP do trybu zarządzanego**:
  - Po zakończeniu etapu 4 i uruchomieniu timera na BSP (`X64PlatformInitializer.StartSchedulerTimer`), BSP zapisuje `GDTR`, `IDTR`, `CS`, `DS`, `CR0`, `CR4` (`_native_x64_capture_bsp_tables`) i zwalnia AP (`_native_x64_release_managed_aps`).
  - Każdy AP ładuje GDT/IDT/CR0/CR4 z BSP (bez nadpisywania selektora `GS`, żeby zachować `IA32_GS_BASE`), a następnie wywołuje `[UnmanagedCallersOnly(EntryPoint = "__managed__ap_main")]` -> `SchedulerManager.ApManagedMain(cpuId)`.
  - `ApManagedMain` przypina prywatny wątek `Idle`, uruchamia lokalny timer LAPIC (`LocalApic.InitializeAp()`), ustawia `gs:[8] = 2`, włącza przerwania i wchodzi w `sti; hlt`.

### 1.2. LAPIC, IPI i poprawki HAL (`LocalApic.cs`, `X64InterruptController.cs`, `InterruptContextGuard.cs`)
- Naprawiono krytyczny błąd w `LocalApic.HandleTimerInterrupt` i `X64InterruptController.Dispatch`: używają teraz `CpuLocal.CurrentCpuId` (gęste ID z `GS`) zamiast fizycznego `LocalApic.GetId()`.
- Dodano wektory IPI: `0xF0` (`IPI_RESCHEDULE_VECTOR`), `0xF1` (`IPI_GC_STW_VECTOR`), `0xF2` (`IPI_PANIC_VECTOR`) oraz metody `LocalApic.SendIpi` i `LocalApic.BroadcastIpiExceptSelf`.
- `InterruptContextGuard` (`s_depth`, `s_synthetic`) został przekonwertowany ze zmiennej globalnej na tablice per-CPU indeksowane przez `CpuLocal.CurrentCpuId`.
- `LocalApic.CalibrateTimer` zabezpieczono przed dzieleniem przez zero (`Math.Max(1u, ...)`) przy jitterze QEMU TCG.
- Usunięto zalew debugowych logów `[LowLevelMonitor]` w `Cosmos.Kernel.Plugs/System/InteropSysPlug.cs`.

### 1.3. Bezpieczeństwo pamięci i GC Stop-The-World (`GarbageCollector*.cs`)
- **Szybka ścieżka TLAB**: `AllocObjectFastOrSlow` wykonuje alokację w prywatnym `SchedulerThread._allocContext` bez globalnego locka sterty, używając `Interlocked.Add` dla licznika `s_totalAllocatedBytes`.
- **Wolna ścieżka i `s_heapLock`**: `AllocObjectSlow` i `AllocPinnedObject` zwalniają `DisableInterruptsScope` przed oczekiwaniem na `s_heapLock` (`AcquireHeapLockIrqSafe()`), dzięki czemu inne rdzenie mogą odebrać `IPI_GC_STW_VECTOR` bez deadlocka.
- **Bariera Stop-The-World (`Collect()` + `OnStwIpi`)**:
  - `Collect()` serializuje się przez `s_gcLock` (z włączonymi przerwaniami), ustawia `s_stwRequested = 1`, rozsyła `IPI_GC_STW_VECTOR` do wszystkich AP i czeka na `s_stwParkedCount == ManagedApCount`.
  - Każdy AP w handlerze `HandleGcStwIpi` zapisuje swoje `currentRsp` (wskazujące na pełną ramkę `ThreadContext` z rejestrami XMM i GPR) do `s_stwSavedRsp[cpuId]`, wysyła EOI i czeka na `s_stwRelease == 1`.
  - `ScanThreadStack` skanuje wątki `Running` na innych CPU na podstawie `s_stwSavedRsp[thread.CpuId]`.
- **Rejestr wątków, finalizery i uchwyty**: `SchedulerManager.RegisterThread` / `UnregisterThread` chronione przez `s_threadRegistryLock`, `GarbageCollector.Finalizer` przez `s_finalizerLock`, `GCHandleManager` uzupełniony o `Thread.MemoryBarrier()`.

### 1.4. Scheduler SMP/SMT, affinity i work-stealing (`SchedulerManager.cs`)
- `SelectTargetCpuForNewThread`:
  1. Respektuje `SchedulerThread.Flags` (`Pinned`) oraz `CpuAffinityMask`.
  2. Preferuje wolny CPU na fizycznym rdzeniu bez aktywnego rodzeństwa SMT (`IsPhysicalCoreIdle`) i z pustą kolejką (`GetPendingTaskCount(i) == 0`).
  3. Następnie preferuje dowolny wolny CPU logiczny z pustą kolejką, a w dalszej kolejności najmniej obciążony CPU online.
- `ReadyThread`: blokuje `s_cpuStates[targetCpu]._lock` i wysyła `IPI_RESCHEDULE_VECTOR` do docelowego AP, jeśli wątek jest budzony zdalnie.
- `ScheduleFromInterrupt` i `BlockThread`: zabezpieczone przez `state._lock`.
- `TryStealWork`: bezczynne CPU co 4 idle-ticki kradną gotowe wątki z najbardziej obciążonego CPU z użyciem kanonicznej kolejności blokad (`min(dst, src)` -> `max(dst, src)`) i z blokadą kradzieży wątku będącego jeszcze `srcState.CurrentThread`.

### 1.5. Podsystemy ZonderqOS i telemetria
- `source/Core/SmpTelemetry.cs`: mostek `[LibraryImport]` do liczników `Rh*` (`BusyTicks`, `IdleTicks`, `ContextSwitches`, `CurrentCpuId`, `ManagedApCount`, `PendingTaskCount`, `SetCpuTopology`, `SetThreadAffinity`) z fallbackiem dla buildów non-SMP.
- `source/Core/SmpWorkerPool.cs`: ograniczona pula stałych wątków roboczych (`WorkerCount = clamp(CpuCount, 1..16)`), kolejka kołowa `256` zadań, `ParallelFor`.
- Zrównoleglone/przeniesione na pulę: `IconManager.Preload()` (równoległe dekodowanie PNG ikon pulpitu), zadania tła w `Network.cs`, `WebBrowserApp.cs` i `NetworkCenterApp.cs`.
- Monitor systemowy: `HtopMonitor.cs` i `TaskManagerModernApp.cs` korzystają z rzeczywistych liczników per-CPU (`BusyTicks`/`IdleTicks`) i raportują status SMP/SMT.

## 2. Wyniki testów QEMU (TCG, `Nehalem`, `2048M`, Cosmos 3.0.100 SMP)

Wszystkie 7 konfiguracji wykonano na tym samym obrazie `ZonderqOS-3095-smp-stage4-probe.iso`:

| Konfiguracja | Active CPUs | SMT | Compute (1T -> NT) | DistinctCPUs / Overlaps | ParallelAlloc+GC | SyncInterlocked | ThreadChurn(12) | Wynik |
|---|---|---|---|---|---|---|---|---|
| 1c / 1t | 1/1 | NO | 252ms -> 772ms | 1/1 / 0 | PASS (43ms) | PASS 50k (7ms) | PASS (230ms) | **PASS** |
| 2c / 2t | 2/2 | NO | 407ms -> 394ms (1.0x) | 2/2 / 1 | PASS (92ms) | PASS 100k (44ms) | PASS (354ms) | **PASS** |
| 2c / 4t | 4/4 | YES | 301ms -> 348ms | 4/4 / 6 | PASS (225ms) | PASS 200k (19ms) | PASS (150ms) | **PASS** |
| 4c / 4t | 4/4 | NO | 480ms -> 372ms (1.2x) | 4/4 / 6 | PASS (104ms) | PASS 200k (14ms) | PASS (200ms) | **PASS** |
| 4c / 8t | 8/8 | YES | 446ms -> 567ms | 8/8 / 28 | PASS (386ms) | PASS 400k (66ms) | PASS (164ms) | **PASS** |
| 6c / 12t | 12/12 | YES | 1103ms -> 1569ms | 11/12 / 63 | PASS (722ms) | PASS 600k (161ms) | PASS (403ms) | **PASS** |
| 8c / 16t | 16/16 | YES | — | wszystkie 16 CPU aktywne (`BusyTicks` 32..64, `CtxSw` 92..1213) | PASS (963ms) | PASS 800k (176ms) | PASS (1274ms) | **PASS** |

*Uwaga dot. wydajności*: Host testowy ma 4 rdzenie logiczne i 7 GB RAM, a QEMU działało w trybie programowej emulacji TCG (`accel=tcg`). Stąd konfiguracje 8–16 wątków w TCG nie wykazują liniowego przyspieszenia czasu rzeczywistego mimo potwierdzonego równoległego wykonywania na wszystkich CPU; docelowe skalowanie na i3-5005U (2c/4t) i Ryzen 5 5600G (6c/12t) wymaga uruchomienia na sprzęcie fizycznym lub KVM.

## 3. Wykryte ograniczenia i dalsze kroki (ARM64)
- **ARM64 (Raspberry Pi 4B)**: Wspólna warstwa ZonderqOS (`SmpTelemetry`, `SmpWorkerPool`, `SmpBenchmarkSuite`, `CpuHardwareInfo`, `TaskManagerModernApp`) kompiluje się dla `linux-arm64` / `CosmosArch=arm64`. Natomiast sam bootstrap sprzętowy AP na ARM64 (PSCI `CPU_ON`, per-CPU `TPIDR_EL1` i dystrybucja IPI przez GICv2/GICv3) wymaga analogicznego overlaya dla `Cosmos.Kernel.Native.ARM64` i `Cosmos.Kernel.HAL.ARM64`, którego w tej iteracji nie uruchomiono w QEMU aarch64.
- **Testy `./verify.sh`**: Wszystkie testy dymne powiązane z GUI, siecią, Htop, TaskManagerem, procesami i systemem plików przeszły (`PASS`). 4 niezależne testy (`NetworkOtaSmoke`, `SecurityAuditSmoke`, `UniversalInstallerSmoke`, `UpdateEngineSmoke`) posiadały uprzednie błędy kompilacji na branchu bazowym (`HttpRequestInfo`/`LimineConfigText`).
