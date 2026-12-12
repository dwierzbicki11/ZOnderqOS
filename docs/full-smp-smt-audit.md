# Full SMP/SMT audit

## Scope

This audit covers the current ZonderqOS source, the exact Cosmos 3.0.95
checkout cached under `~/.cache/zonderqos-cosmos-3095`, and the archived
SMP/SMT experiments referenced by Git history.

## Version finding

The primary project currently declares Cosmos SDK/package `3.0.100`, while
`tools/build-cosmos-3095-local.sh` deliberately packages and uses upstream
Cosmos `3.0.95`. This mismatch makes the 3.0.95 audit the executable
baseline until a build path verifies 3.0.100 against the same source.

The cached Cosmos checkout resolves exactly to tag `v3.0.95`, commit
`88bf3d9`.

## Existing Cosmos mechanisms

Cosmos 3.0.95 already contains:

- A `PerCpuState` scheduler structure with current and idle thread slots.
- A global thread registry used to scan registered thread stacks for GC.
- A Stride scheduler with per-CPU scheduler data.
- MADT parsing for enabled processors and I/O APIC entries.
- Local and I/O APIC drivers.
- Scheduler diagnostics for CPU count, thread count and thread snapshots.
- A managed thread entry bridge shared by x64 and ARM64 context switching.
- A Cosmos garbage collector and heap implementation.

These mechanisms must be retained and extended. They are not complete SMP:
`SchedulerManager.GetCurrentCpuId()` is currently hard-coded to CPU 0.

## Proven stock limitations

The stock 3.0.95 implementation does not establish AP execution:

- MADT only supplies a processor count and CPU/APIC ID records.
- No Limine MP AP entry or dense CPU map is present in the stock source.
- `SchedulerManager.Initialize(cpuCount)` creates per-CPU records, but
  execution identity remains BSP-only.
- The scheduler timer and interrupt dispatch have not been proven on APs.
- GC stack scanning is global-thread based and no stop-the-world barrier
  is proven to stop all AP managed contexts.
- Thread and GC state must not be considered SMP-safe until this barrier
  and every native stack/context transition are implemented and tested.
- The Htop and `lscpu` integrations may report MADT/scheduler counts, but
  stock accounting is not evidence that an AP ran or that managed code ran.

Cosmos 3.0.95's HAL initialization and native context-switch code therefore
require a source patch; application-only changes are insufficient.

## Topology implementation

ZonderqOS already has CPUID topology discovery for x64, including extended
topology leaves and cache information. Its per-package shape is sufficient
for reporting, but it is not used as the authority for active AP bring-up.

The implementation authority must be:

1. Limine MP/MADT for the set of actual firmware-enabled CPUs.
2. CPUID topology leaves for SMT/core/package relationships.
3. Cosmos/HAL per-CPU state for runtime execution.

No fixed CPU limit is acceptable. Cosmos-native structures that currently
contain architectural bounds must be inventoried and changed or retained
only in a compatibility fall-back.

## Archived experiments

Git history contains a substantial archived SMP/SMT series. The most relevant
evidence is:

- `archive/smp-paused-2026-10-26`: managed SMP Stage 23 contract.
- Stage 1-4 native overlays: dense Limine MP IDs, BSP GS, reserved private AP
  stacks and native parked AP entry.
- Stage 5-8 native work, fixed IPI, repeated IPI and rendezvous.
- Stage 10-23 concepts: GC stop-the-world, managed AP execution, per-CPU
  scheduling, migration and production managed SMP.

The experiments are historical and must not be replayed blindly. They were
produced for older 3.0.85/3.0.94 sources, and the 3.0.95 source internals differ.
Their patches will be used only as documented prior art after rebasing,
conflict review and current-source verification.

## Existing shared state risks

Before enabling managed execution on APs, the implementation must prove
ownership for at least:

- Garbage collector mark/sweep state and managed heap segments.
- Thread registry and scheduling queues.
- Thread context, TLS and stack bounds.
- Local and I/O APIC state and IPI delivery.
- Timer callbacks and software timer queues.
- File system, storage and network state.
- Driver engine and interrupt contexts.
- GUI and desktop state.
- Allocation and inter-process synchronization primitives.

The existing `SpinLock`, `Mutex`, interrupt masks and per-CPU scheduler state
are reusable primitives, but a per-component race audit is still required.

## Stage 1 exit

The audit is complete only as a staged implementation plan, not as proof of
SMP. It establishes the first implementation gates:

1. Make 3.0.95 or 3.0.100 the unambiguous source baseline.
2. Patch Cosmos native MP discovery and dense CPU topology.
3. Bring APs into a native parked/rendezvous state before managed residency.
4. Add per-CPU interrupt and timer handling.
5. Add GC and managed-runtime stop-the-world protections.
6. Add managed AP scheduling and real worker accounting.
7. Expose monitor and Htop results only from real per-CPU counters.

No edit in this commit changes the stock runtime behavior.
