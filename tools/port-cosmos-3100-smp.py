#!/usr/bin/env python3
"""Apply full SMP/SMT managed execution overlay on top of Cosmos v3.0.100 Stage 4."""
from __future__ import annotations

import argparse
from pathlib import Path
import sys

INTERRUPTS_S = Path("src/Cosmos.Kernel.Native.X64/CPU/Interrupts.s")
CPU_LOCAL = Path("src/Cosmos.Kernel.Core/CPU/CpuLocal.cs")
SMP_NATIVE = Path("src/Cosmos.Kernel.Core/Bridge/Export/SmpNative.cs")
LOCAL_APIC = Path("src/Cosmos.Kernel.Core.X64/Cpu/LocalApic.cs")
X64_IRQ_CTRL = Path("src/Cosmos.Kernel.Core.X64/Cpu/X64InterruptController.cs")
X64_HAL_INIT = Path("src/Cosmos.Kernel.HAL.X64/X64PlatformInitializer.cs")
PER_CPU_STATE = Path("src/Cosmos.Kernel.Core/Scheduler/PerCpuState.cs")
SCHEDULER_MGR = Path("src/Cosmos.Kernel.Core/Scheduler/SchedulerManager.cs")
LIB_SYS_NATIVE = Path("src/Cosmos.Kernel.Core/Bridge/Interop/libSystemNative.cs")
KERNEL_THREAD = Path("src/Cosmos.Kernel.Core/Scheduler/KernelThread.cs")
GC_MAIN = Path("src/Cosmos.Kernel.Core/Memory/GarbageCollector/GarbageCollector.cs")
GC_MARK = Path("src/Cosmos.Kernel.Core/Memory/GarbageCollector/GarbageCollector.Mark.cs")
GC_FINALIZER = Path("src/Cosmos.Kernel.Core/Memory/GarbageCollector/GarbageCollector.Finalizer.cs")
GC_HANDLE_MGR = Path("src/Cosmos.Kernel.Core/Memory/GarbageCollector/GCHandleManager.cs")
SPIN_LOCK = Path("src/Cosmos.Kernel.Core/Scheduler/SpinLock.cs")
LIMINE_MP = Path("src/Cosmos.Kernel.Boot.Limine/LimineMp.cs")
IRQ_CTX_GUARD = Path("src/Cosmos.Kernel.HAL/DriverKit/Engine/InterruptContextGuard.cs")
INTEROP_SYS_PLUG = Path("src/Cosmos.Kernel.Plugs/System/InteropSysPlug.cs")


def replace_exact(path: Path, old: str, new: str, label: str) -> None:
    text = path.read_text(encoding="utf-8")
    if new in text:
        return
    count = text.count(old)
    if count != 1:
        raise SystemExit(f"[SMP3100][ERROR] {path}: anchor '{label}' matched {count} times (expected 1)")
    path.write_text(text.replace(old, new, 1), encoding="utf-8")


def patch_interrupts_s(root: Path) -> None:
    p = root / INTERRUPTS_S
    # 1. Zero GS slot in _native_x64_init_percpu and keep cpuId at gs:[0]
    replace_exact(
        p,
        """    lea r8, [rip + _smp3095_cpu_slots]
    mov eax, edi
    shl rax, 6
    add r8, rax
    mov qword ptr [r8], rdi""",
        """    lea r8, [rip + _smp3095_cpu_slots]
    mov eax, edi
    shl rax, 6
    add r8, rax
    mov qword ptr [r8], rdi
    xor eax, eax
    mov qword ptr [r8 + 8], rax
    mov qword ptr [r8 + 16], rax
    mov qword ptr [r8 + 24], rax
    mov qword ptr [r8 + 32], rax
    mov qword ptr [r8 + 40], rax""",
        "init_percpu zero slot",
    )

    # 2. Replace _native_x64_smp3095_park_ap to support releasing into __managed__ap_main
    replace_exact(
        p,
        """.Lsmp3095_park_native:
    cli
    hlt
    jmp .Lsmp3095_park_native""",
        """.Lsmp3095_park_native:
    cmp dword ptr [rip + _smp_managed_release], 0
    jne .Lsmp3100_enter_managed
    pause
    jmp .Lsmp3095_park_native

.Lsmp3100_enter_managed:
    // Load BSP GDT and IDT while preserving IA32_GS_BASE (never write GS selector).
    lgdt [rip + _smp_bsp_gdtr]
    lidt [rip + _smp_bsp_idtr]
    mov rax, qword ptr [rip + _smp_bsp_cr0]
    mov cr0, rax
    mov rax, qword ptr [rip + _smp_bsp_cr4]
    mov cr4, rax
    mov ax, word ptr [rip + _smp_bsp_ds]
    mov ds, ax
    mov es, ax
    mov ss, ax
    // Far return to reload CS to BSP code selector
    movzx rax, word ptr [rip + _smp_bsp_cs]
    push rax
    lea rax, [rip + .Lsmp3100_cs_reloaded]
    push rax
    retfq
.Lsmp3100_cs_reloaded:
    mov edi, dword ptr gs:[0]
    call __managed__ap_main
.Lsmp3100_ap_unexpected_return:
    cli
    hlt
    jmp .Lsmp3100_ap_unexpected_return""",
        "park_ap managed release",
    )

    # 3. Replace global context-switch/error-code storage with per-CPU GS slots (gs:[16..40])
    replace_exact(
        p,
        """.global _native_set_context_switch_sp
_native_set_context_switch_sp:
    mov [rip + _context_switch_target_rsp], rdi
    ret

// nuint _native_get_context_switch_sp()
// Gets the current context switch target SP (for debugging)
.global _native_get_context_switch_sp
_native_get_context_switch_sp:
    mov rax, [rip + _context_switch_target_rsp]
    ret

// nuint _native_get_sp()
// Gets the current SP value
.global _native_get_sp
_native_get_sp:
    mov rax, rsp
    ret

// uint64_t _native_x64_get_last_error_code()
// Returns the error code stashed by the most recent error-code exception
// stub (vectors 8, 10-14, 17, 21, 29, 30). Only meaningful while handling
// that exception; a nested error-code exception overwrites it.
.global _native_x64_get_last_error_code
_native_x64_get_last_error_code:
    mov rax, [rip + _irq_last_error_code]
    ret

// void _native_set_context_switch_new_thread(int isNew)
// Sets whether the target thread is NEW (1) or RESUMED (0)
// rdi = isNew flag
.global _native_set_context_switch_new_thread
_native_set_context_switch_new_thread:
    mov [rip + _context_switch_is_new_thread], rdi
    ret""",
        """.global _native_set_context_switch_sp
_native_set_context_switch_sp:
    mov gs:[16], rdi
    ret

.global _native_get_context_switch_sp
_native_get_context_switch_sp:
    mov rax, gs:[16]
    ret

.global _native_get_sp
_native_get_sp:
    mov rax, rsp
    ret

.global _native_x64_get_last_error_code
_native_x64_get_last_error_code:
    mov rax, gs:[40]
    ret

.global _native_set_context_switch_new_thread
_native_set_context_switch_new_thread:
    mov gs:[24], rdi
    ret

.global _native_x64_capture_bsp_tables
_native_x64_capture_bsp_tables:
    sgdt [rip + _smp_bsp_gdtr]
    sidt [rip + _smp_bsp_idtr]
    mov ax, cs
    mov word ptr [rip + _smp_bsp_cs], ax
    mov ax, ds
    mov word ptr [rip + _smp_bsp_ds], ax
    mov rax, cr0
    mov qword ptr [rip + _smp_bsp_cr0], rax
    mov rax, cr4
    mov qword ptr [rip + _smp_bsp_cr4], rax
    ret

.global _native_x64_release_managed_aps
_native_x64_release_managed_aps:
    mfence
    mov dword ptr [rip + _smp_managed_release], 1
    mfence
    ret

.global _native_x64_mark_managed_online
_native_x64_mark_managed_online:
    mov qword ptr gs:[8], 2
    ret

.global _native_x64_enable_interrupts_and_halt
_native_x64_enable_interrupts_and_halt:
    sti
    hlt
    ret""",
        "per-cpu gs helpers",
    )

    # 4. Add BSP table storage in .bss
    replace_exact(
        p,
        """_irq_last_error_code: .zero 8""",
        """_irq_last_error_code: .zero 8
.balign 16
_smp_bsp_gdtr: .zero 16
_smp_bsp_idtr: .zero 16
_smp_bsp_cr0: .zero 8
_smp_bsp_cr4: .zero 8
_smp_bsp_cs: .zero 2
_smp_bsp_ds: .zero 2
_smp_managed_release: .zero 4""",
        "bss bsp tables",
    )

    # 5. Update IRQ_STUB error code + context switch to use gs:[40], gs:[16], gs:[24], gs:[32]
    replace_exact(
        p,
        """    pop qword ptr [rip + _irq_last_error_code]""",
        """    pop qword ptr gs:[40]""",
        "irq_stub error code gs",
    )
    replace_exact(
        p,
        """    // === CHECK FOR CONTEXT SWITCH ===
    mov rax, [rip + _context_switch_target_rsp]
    test rax, rax
    jz .Lrestore\\n

    // Switch to new context - clear flags and switch stack
    xor rcx, rcx
    mov [rip + _context_switch_target_rsp], rcx

    // Save the is_new_thread flag before clearing (we need it after restore)
    mov rdx, [rip + _context_switch_is_new_thread]
    mov [rip + _context_switch_is_new_thread], rcx""",
        """    // === CHECK FOR CONTEXT SWITCH ===
    mov rax, gs:[16]
    test rax, rax
    jz .Lrestore\\n

    // Switch to new context - clear flags and switch stack
    xor rcx, rcx
    mov gs:[16], rcx

    // Save the is_new_thread flag before clearing (we need it after restore)
    mov rdx, gs:[24]
    mov gs:[24], rcx""",
        "irq_stub context switch gs",
    )
    replace_exact(
        p,
        """    mov rax, [rsp + 256 + 120 + 24]  // Read TempRcx (is_new_thread flag)
    mov [rip + _temp_is_new_thread], rax  // Save it in a global variable""",
        """    mov rax, [rsp + 256 + 120 + 24]  // Read TempRcx (is_new_thread flag)
    mov gs:[32], rax  // Save it in per-CPU GS slot""",
        "irq_stub temp_is_new_thread gs write",
    )
    replace_exact(
        p,
        """    cmp qword ptr [rip + _temp_is_new_thread], 0""",
        """    cmp qword ptr gs:[32], 0""",
        "irq_stub temp_is_new_thread gs cmp",
    )


def patch_cpu_local_and_smp_native(root: Path) -> None:
    p = root / CPU_LOCAL
    replace_exact(
        p,
        """internal static partial class CpuLocal
{
#if ARCH_X64""",
        """internal static partial class CpuLocal
{
    internal static Action<uint, byte>? SendIpiToCpuCallback;
    internal static Action? BroadcastStwIpiCallback;
    internal static Action? InitializeApHalCallback;

#if ARCH_X64""",
        "CpuLocal shared callbacks",
    )
    replace_exact(
        p,
        """    internal static uint CurrentCpuId =>
        Volatile.Read(ref s_initialized) == 0 ? 0 : NativeGetCurrentCpuId();

    internal static bool IsBspGsInitialized =>""",
        """    [LibraryImport("*", EntryPoint = "_native_x64_capture_bsp_tables")]
    [SuppressGCTransition]
    internal static partial void CaptureBspTables();

    [LibraryImport("*", EntryPoint = "_native_x64_release_managed_aps")]
    [SuppressGCTransition]
    internal static partial void ReleaseManagedAps();

    [LibraryImport("*", EntryPoint = "_native_x64_mark_managed_online")]
    [SuppressGCTransition]
    internal static partial void MarkManagedOnline();

    [LibraryImport("*", EntryPoint = "_native_x64_enable_interrupts_and_halt")]
    [SuppressGCTransition]
    internal static partial void EnableInterruptsAndHalt();

    internal static uint CurrentCpuId =>
        Volatile.Read(ref s_initialized) == 0 ? 0 : NativeGetCurrentCpuId();

    internal static bool IsBspGsInitialized =>""",
        "CpuLocal native imports",
    )
    replace_exact(
        p,
        """#else
    internal static bool InitializeBsp() => true;""",
        """#else
    internal static void CaptureBspTables() { }
    internal static void ReleaseManagedAps() { }
    internal static void MarkManagedOnline() { }
    internal static void EnableInterruptsAndHalt() => InternalCpu.Halt();
    internal static bool InitializeBsp() => true;""",
        "CpuLocal non-x64 stubs",
    )

    smp_path = root / SMP_NATIVE
    smp_path.parent.mkdir(parents=True, exist_ok=True)
    smp_path.write_text(
        """using System.Runtime.InteropServices;
using Cosmos.Kernel.Core.Scheduler;

namespace Cosmos.Kernel.Core.Bridge.Export;

internal static unsafe class SmpNative
{
    [UnmanagedCallersOnly(EntryPoint = "__managed__ap_main")]
    public static void ApMain(uint cpuId)
    {
        SchedulerManager.ApManagedMain(cpuId);
    }

    [UnmanagedCallersOnly(EntryPoint = "RhGetCurrentSchedulerThreadId")]
    public static uint GetCurrentSchedulerThreadId()
    {
        return SchedulerManager.CurrentCpuState?.CurrentThread?.Id ?? uint.MaxValue;
    }

    [UnmanagedCallersOnly(EntryPoint = "RhSchedulerCpuAccountingAvailable")]
    public static int SchedulerCpuAccountingAvailable()
    {
        return SchedulerManager.IsRunning ? 1 : 0;
    }

    [UnmanagedCallersOnly(EntryPoint = "RhGetSchedulerCpuBusyTicks")]
    public static long GetSchedulerCpuBusyTicks(uint cpuId)
    {
        return SchedulerManager.GetCpuBusyTicks(cpuId);
    }

    [UnmanagedCallersOnly(EntryPoint = "RhGetSchedulerCpuIdleTicks")]
    public static long GetSchedulerCpuIdleTicks(uint cpuId)
    {
        return SchedulerManager.GetCpuIdleTicks(cpuId);
    }

    [UnmanagedCallersOnly(EntryPoint = "RhGetSchedulerCpuContextSwitches")]
    public static ulong GetSchedulerCpuContextSwitches(uint cpuId)
    {
        return SchedulerManager.GetCpuContextSwitchCount(cpuId);
    }

    [UnmanagedCallersOnly(EntryPoint = "RhGetCurrentCpuId")]
    public static uint GetCurrentCpuId()
    {
        return Cosmos.Kernel.Core.CPU.CpuLocal.CurrentCpuId;
    }

    [UnmanagedCallersOnly(EntryPoint = "RhGetSchedulerCpuCount")]
    public static uint GetSchedulerCpuCount()
    {
        return SchedulerManager.CpuCount;
    }

    [UnmanagedCallersOnly(EntryPoint = "RhGetManagedApCount")]
    public static int GetManagedApCount()
    {
        return SchedulerManager.ManagedApCount;
    }

    [UnmanagedCallersOnly(EntryPoint = "RhSetCpuTopology")]
    public static void SetCpuTopology(uint cpuId, uint coreId, uint smtGroup)
    {
        SchedulerManager.SetCpuTopology(cpuId, coreId, smtGroup);
    }

    [UnmanagedCallersOnly(EntryPoint = "RhSetThreadAffinity")]
    public static void SetThreadAffinity(uint threadId, ulong mask)
    {
        SchedulerManager.SetThreadAffinity(threadId, mask);
    }

    [UnmanagedCallersOnly(EntryPoint = "RhGetPendingTaskCount")]
    public static int GetPendingTaskCount(uint cpuId)
    {
        return SchedulerManager.GetPendingTaskCount(cpuId);
    }

    [UnmanagedCallersOnly(EntryPoint = "RhGetLapicIdForLogicalCpu")]
    public static uint GetLapicIdForLogicalCpu(uint cpuId)
    {
#if ARCH_X64
        if (Cosmos.Kernel.Boot.Limine.LimineMp.TryGetLapicIdForLogicalCpu(cpuId, out uint lapicId))
        {
            return lapicId;
        }
#endif
        return cpuId;
    }
}
""",
        encoding="utf-8",
    )


def patch_limine_mp(root: Path) -> None:
    p = root / LIMINE_MP
    text = p.read_text(encoding="utf-8")
    if "TryGetLapicIdForLogicalCpu" in text:
        return
    replace_exact(
        p,
        """    public const ulong MaxXApicCpuCount = 256;""",
        """    public const ulong MaxXApicCpuCount = 256;
    private static readonly uint[] s_logicalToLapic = new uint[MaxXApicCpuCount];
    private static ulong s_denseCpuCount;

    public static bool TryGetLapicIdForLogicalCpu(uint logicalId, out uint lapicId)
    {
        lapicId = 0;
        if (logicalId >= (uint)s_denseCpuCount || logicalId >= MaxXApicCpuCount)
        {
            return false;
        }
        lapicId = s_logicalToLapic[logicalId];
        return true;
    }""",
        "LimineMp TryGetLapicIdForLogicalCpu",
    )
    replace_exact(
        p,
        """        for (ulong i = 0; i < count; i++)
        {
            LimineMpInfoX64* desc = response->Cpus[i];
            desc->ExtraArgument = desc->LapicId == bspLapicId ? 0 : nextId++;
        }

        if (nextId != count)
        {
            return false;
        }

        cpuCount = count;""",
        """        for (ulong i = 0; i < count; i++)
        {
            LimineMpInfoX64* desc = response->Cpus[i];
            ulong logicalId = desc->LapicId == bspLapicId ? 0 : nextId++;
            desc->ExtraArgument = logicalId;
            if (logicalId < MaxXApicCpuCount)
            {
                s_logicalToLapic[logicalId] = desc->LapicId;
            }
        }

        if (nextId != count)
        {
            return false;
        }

        s_denseCpuCount = count;
        cpuCount = count;""",
        "LimineMp record s_logicalToLapic",
    )


def patch_local_apic_and_irq_ctrl(root: Path) -> None:
    p = root / LOCAL_APIC
    replace_exact(
        p,
        """    public const byte TIMER_VECTOR = 0xEF;        // Timer interrupt vector (239) - separate from IRQ remapping range""",
        """    public const byte TIMER_VECTOR = 0xEF;        // Timer interrupt vector (239) - separate from IRQ remapping range
    public const byte IPI_RESCHEDULE_VECTOR = 0xF0;
    public const byte IPI_GC_STW_VECTOR = 0xF1;
    public const byte IPI_PANIC_VECTOR = 0xF2;""",
        "LocalApic IPI vectors",
    )
    replace_exact(
        p,
        """    public static void SendSelfIpi(byte vector)
    {
        if (s_initialized)
        {
            Write(LAPIC_ICR_LOW, vector | ICR_DEST_SHORTHAND_SELF);
        }
    }""",
        """    private static void WaitForIcrIdle()
    {
        while ((Read(LAPIC_ICR_LOW) & (1u << 12)) != 0)
        {
            Thread.SpinWait(1);
        }
    }

    public static void SendSelfIpi(byte vector)
    {
        if (s_initialized)
        {
            WaitForIcrIdle();
            Write(LAPIC_ICR_LOW, vector | ICR_DEST_SHORTHAND_SELF);
        }
    }

    public static void SendIpi(uint targetApicId, byte vector)
    {
        if (!s_initialized)
        {
            return;
        }
        using (InternalCpu.DisableInterruptsScope())
        {
            WaitForIcrIdle();
            Write(LAPIC_ICR_HIGH, (targetApicId & 0xFFu) << APIC_ID_SHIFT);
            Write(LAPIC_ICR_LOW, vector);
        }
    }

    public static void BroadcastIpiExceptSelf(byte vector)
    {
        if (!s_initialized)
        {
            return;
        }
        using (InternalCpu.DisableInterruptsScope())
        {
            WaitForIcrIdle();
            // Destination shorthand 11b = All Excluding Self
            Write(LAPIC_ICR_LOW, (0b11u << 18) | vector);
        }
    }

    public static void InitializeAp()
    {
        if (!s_initialized)
        {
            return;
        }
        Write(LAPIC_ESR, 0);
        Write(LAPIC_ESR, 0);
        Write(LAPIC_SVR, SVR_ENABLE | SPURIOUS_VECTOR);
        Write(LAPIC_TPR, 0);
        if (s_timerCalibrated && s_timerIntervalMs != 0)
        {
            Write(LAPIC_TIMER_DIVIDE, TIMER_DIVIDE_BY_16);
            Write(LAPIC_TIMER_LVT, TIMER_PERIODIC | TIMER_VECTOR);
            Write(LAPIC_TIMER_INIT, s_ticksPerMs * s_timerIntervalMs);
        }
    }""",
        "LocalApic SendIpi/InitializeAp",
    )
    replace_exact(
        p,
        """        s_ticksPerMs = lapicTicksElapsed / CalibrationDurationMs;""",
        """        s_ticksPerMs = Math.Max(1u, lapicTicksElapsed / CalibrationDurationMs);""",
        "LocalApic CalibrateTimer non-zero",
    )
    replace_exact(
        p,
        """        s_timerTickCount++;

        // Get current CPU ID from APIC
        uint cpuId = (uint)GetId();""",
        """        uint tick = Interlocked.Increment(ref s_timerTickCount);

        // Use dense logical CPU ID from GS, never physical APIC ID
        uint cpuId = CpuLocal.CurrentCpuId;""",
        "LocalApic HandleTimerInterrupt cpuId",
    )
    replace_exact(
        p,
        """        if (s_timerTickCount <= TimerLogInitialTicks || s_timerTickCount % TimerLogPeriodTicks == 0)
        {
            Serial.Write("[LAPIC] Timer tick ", s_timerTickCount, " RSP=");""",
        """        if (tick <= TimerLogInitialTicks || tick % TimerLogPeriodTicks == 0)
        {
            Serial.Write("[LAPIC] Timer tick ", tick, " RSP=");""",
        "LocalApic timer tick var",
    )

    ic = root / X64_IRQ_CTRL
    replace_exact(
        ic,
        """        // A handler, though it does nothing, is what takes the vector down
        // Dispatch's hardware-IRQ path: the EOI, then the pending reschedule.
        InterruptManager.SetHandler(RescheduleVector, HandleReschedule);
    }""",
        """        // A handler, though it does nothing, is what takes the vector down
        // Dispatch's hardware-IRQ path: the EOI, then the pending reschedule.
        InterruptManager.SetHandler(RescheduleVector, HandleReschedule);
        InterruptManager.SetHandler(LocalApic.IPI_GC_STW_VECTOR, HandleGcStwIpi);
        InterruptManager.SetHandler(LocalApic.IPI_PANIC_VECTOR, HandlePanicIpi);
        CpuLocal.SendIpiToCpuCallback = SendIpiToLogicalCpu;
        CpuLocal.BroadcastStwIpiCallback = BroadcastStwIpi;
        CpuLocal.InitializeApHalCallback = LocalApic.InitializeAp;
    }

    private static void SendIpiToLogicalCpu(uint logicalCpuId, byte vector)
    {
        if (Cosmos.Kernel.Boot.Limine.LimineMp.TryGetLapicIdForLogicalCpu(logicalCpuId, out uint apicId))
        {
            LocalApic.SendIpi(apicId, vector);
        }
    }

    private static void BroadcastStwIpi()
    {
        LocalApic.BroadcastIpiExceptSelf(LocalApic.IPI_GC_STW_VECTOR);
    }

    private static unsafe void HandleGcStwIpi(ref IRQContext ctx)
    {
        uint cpuId = CpuLocal.CurrentCpuId;
        nuint currentRsp = (nuint)Unsafe.AsPointer(ref ctx) - XmmSaveAreaSizeBytes;
        LocalApic.SendEOI();
        Cosmos.Kernel.Core.Memory.GarbageCollector.GarbageCollector.OnStwIpi(cpuId, currentRsp);
    }

    private static void HandlePanicIpi(ref IRQContext ctx)
    {
        LocalApic.SendEOI();
        while (true)
        {
            InternalCpu.DisableInterrupts();
            InternalCpu.Halt();
        }
    }""",
        "X64InterruptController IPI handlers",
    )
    replace_exact(
        ic,
        """                        SchedulerManager.ReschedulePendingFromIrq(LocalApic.GetId(), currentRsp);""",
        """                        SchedulerManager.ReschedulePendingFromIrq(CpuLocal.CurrentCpuId, currentRsp);""",
        "X64InterruptController ReschedulePendingFromIrq cpuId",
    )

    hal = root / X64_HAL_INIT
    replace_exact(
        hal,
        """        // Start LAPIC timer for preemptive scheduling
        Serial.WriteString("[X64HAL] Starting LAPIC timer for scheduling...\\n");
        LocalApic.StartPeriodicTimer(quantumMs);
    }""",
        """        // Start LAPIC timer for preemptive scheduling
        Serial.WriteString("[X64HAL] Starting LAPIC timer for scheduling...\\n");
        LocalApic.StartPeriodicTimer(quantumMs);

        // Release parked APs into managed execution
#pragma warning disable COSMOS0001
        Cosmos.Kernel.Core.Scheduler.SchedulerManager.StartManagedAps();
#pragma warning restore COSMOS0001
    }""",
        "X64PlatformInitializer StartManagedAps",
    )


def patch_spinlock(root: Path) -> None:
    p = root / SPIN_LOCK
    replace_exact(
        p,
        """        while (Interlocked.CompareExchange(ref _locked, 1, 0) != 0)
        {
            // Spin until lock is acquired
        }""",
        """        while (Interlocked.CompareExchange(ref _locked, 1, 0) != 0)
        {
            System.Threading.Thread.SpinWait(1);
        }""",
        "SpinLock PAUSE",
    )


def patch_gc(root: Path) -> None:
    # 1. GarbageCollector.cs: add STW state, heap lock, safe Collect & AllocObjectSlow
    p = root / GC_MAIN
    replace_exact(
        p,
        """    private static bool s_initialized = false;""",
        """    private static bool s_initialized = false;
    private static Cosmos.Kernel.Core.Scheduler.SpinLock s_gcLock;
    private static Cosmos.Kernel.Core.Scheduler.SpinLock s_heapLock;
    private static volatile int s_stwRequested;
    private static volatile int s_stwRelease;
    private static int s_stwParkedCount;
    // Stride by 8 nuints (64 bytes) per CPU to avoid false sharing across cache lines.
    private static readonly nuint[] s_stwSavedRsp = new nuint[256 * 8];

    internal static void OnStwIpi(uint cpuId, nuint currentRsp)
    {
        if (cpuId < 256)
        {
            s_stwSavedRsp[cpuId * 8] = currentRsp;
        }
        Thread.MemoryBarrier();
        Interlocked.Increment(ref s_stwParkedCount);
        while (Volatile.Read(ref s_stwRelease) == 0)
        {
            Thread.SpinWait(1);
        }
        if (cpuId < 256)
        {
            s_stwSavedRsp[cpuId * 8] = 0;
        }
        Interlocked.Decrement(ref s_stwParkedCount);
    }

    private static ulong AcquireHeapLockIrqSafe()
    {
        while (true)
        {
            if (Volatile.Read(ref s_stwRequested) != 0)
            {
                if (!InternalCpu.InterruptsEnabled)
                {
                    // Caller had interrupts masked so IPI cannot reach us; park inline if needed.
                    Thread.SpinWait(1);
                }
                else
                {
                    Thread.SpinWait(1);
                }
                continue;
            }
            ulong savedFlags = Cosmos.Kernel.Core.Bridge.CpuNative.SaveIrqAndDisable();
            if (Volatile.Read(ref s_stwRequested) == 0 && s_heapLock.TryAcquire())
            {
                return savedFlags;
            }
            Cosmos.Kernel.Core.Bridge.CpuNative.RestoreIrq(savedFlags);
            Thread.SpinWait(1);
        }
    }

    private static void ReleaseHeapLockIrqSafe(ulong savedFlags)
    {
        s_heapLock.Release();
        Cosmos.Kernel.Core.Bridge.CpuNative.RestoreIrq(savedFlags);
    }""",
        "GC STW fields",
    )

    replace_exact(
        p,
        """        // TODO: Add compilation option to disable metric collection
        int freedCount;
        using (InternalCpu.DisableInterruptsScope())
        {""",
        """        // Serialize GC across CPUs while keeping interrupts enabled so STW IPI can reach waiters.
        while (!s_gcLock.TryAcquire())
        {
            Thread.SpinWait(1);
        }

        int expectedAps = 0;
        if (CosmosFeatures.SchedulerEnabled && SchedulerManager.IsRunning)
        {
            expectedAps = SchedulerManager.ManagedApCount;
        }

        if (expectedAps > 0)
        {
            Volatile.Write(ref s_stwRelease, 0);
            Volatile.Write(ref s_stwRequested, 1);
            Thread.MemoryBarrier();
            Cosmos.Kernel.Core.CPU.CpuLocal.BroadcastStwIpiCallback?.Invoke();
            while (Volatile.Read(ref s_stwParkedCount) < expectedAps)
            {
                Thread.SpinWait(1);
            }
        }

        // TODO: Add compilation option to disable metric collection
        int freedCount;
        ulong gcFlags = Cosmos.Kernel.Core.Bridge.CpuNative.SaveIrqAndDisable();
        s_heapLock.Acquire();
        try
        {""",
        "GC Collect STW enter",
    )

    replace_exact(
        p,
        """            s_lastGCIntervalTicks = interval;
            s_lastGCEndTick = gcEnd;
        }

        // Outside the masked section; left to the next allocation when the caller masked
        // interrupts itself (the allocator does)
        SignalPendingFinalizers();""",
        """            s_lastGCIntervalTicks = interval;
            s_lastGCEndTick = gcEnd;
        }
        finally
        {
            s_heapLock.Release();
            Cosmos.Kernel.Core.Bridge.CpuNative.RestoreIrq(gcFlags);
            if (expectedAps > 0)
            {
                Volatile.Write(ref s_stwRelease, 1);
                Thread.MemoryBarrier();
                while (Volatile.Read(ref s_stwParkedCount) > 0)
                {
                    Thread.SpinWait(1);
                }
                Volatile.Write(ref s_stwRequested, 0);
                Volatile.Write(ref s_stwRelease, 0);
            }
            s_gcLock.Release();
        }

        // Outside the masked section; left to the next allocation when the caller masked
        // interrupts itself (the allocator does)
        SignalPendingFinalizers();""",
        "GC Collect STW exit",
    )

    # Split fast path and slow path in AllocObject so slow path / Collect() does NOT hold DisableInterruptsScope
    replace_exact(
        p,
        """        using (InternalCpu.DisableInterruptsScope())
        {
            GCObject* result = AllocObjectCore(size, flags);
            if (result != null)
            {
                result->MethodTable = pMT;
                if (pMT->HasComponentSize)
                {
                    result->Length = length;
                }

                RegisterNewObject(result, flags);
            }

            return result;
        }""",
        """        GCObject* result = AllocObjectFastOrSlow(size, flags, pMT, length);
        return result;""",
        "AllocObject split fast/slow",
    )

    replace_exact(
        p,
        """    private static GCObject* AllocObjectCore(nint size, GC_ALLOC_FLAGS flags)
    {
        // Pinned objects bypass TLABs
        if ((flags & GC_ALLOC_FLAGS.GC_ALLOC_PINNED_OBJECT_HEAP) != 0)
        {
            GCObject* pinned = AllocPinnedObject(size, flags);
            if (pinned != null)
            {
                ref AllocContext pac = ref GetCurrentAllocContext();
                pac.AllocBytesUoh += Align((uint)size);
            }

            return pinned;
        }

        uint allocSize = Align((uint)size);
        if (allocSize < MinBlockSize)
        {
            allocSize = MinBlockSize;
        }

        // TLAB fast path
        ref AllocContext ac = ref GetCurrentAllocContext();
        byte* newPtr = ac.AllocPtr + allocSize;
        if (newPtr <= ac.AllocLimit)
        {
            byte* result = ac.AllocPtr;
            ac.AllocPtr = newPtr;
            ac.AllocBytes += allocSize;
            s_totalAllocatedBytes += allocSize;
            return (GCObject*)result;
        }

        // Slow path: refill TLAB and retry
        return AllocObjectSlow(ref ac, allocSize);
    }""",
        """    private static GCObject* AllocObjectFastOrSlow(nint size, GC_ALLOC_FLAGS flags, MethodTable* pMT, int length)
    {
        if ((flags & GC_ALLOC_FLAGS.GC_ALLOC_PINNED_OBJECT_HEAP) != 0)
        {
            ulong heapFlags = AcquireHeapLockIrqSafe();
            GCObject* pinned = AllocPinnedObject(size, flags);
            if (pinned != null)
            {
                ref AllocContext pac = ref GetCurrentAllocContext();
                pac.AllocBytesUoh += Align((uint)size);
                pinned->MethodTable = pMT;
                if (pMT->HasComponentSize)
                {
                    pinned->Length = length;
                }
                RegisterNewObject(pinned, flags);
            }
            ReleaseHeapLockIrqSafe(heapFlags);
            return pinned;
        }

        uint allocSize = Align((uint)size);
        if (allocSize < MinBlockSize)
        {
            allocSize = MinBlockSize;
        }

        using (InternalCpu.DisableInterruptsScope())
        {
            ref AllocContext ac = ref GetCurrentAllocContext();
            byte* newPtr = ac.AllocPtr + allocSize;
            if (newPtr <= ac.AllocLimit)
            {
                byte* result = ac.AllocPtr;
                ac.AllocPtr = newPtr;
                ac.AllocBytes += allocSize;
                Interlocked.Add(ref s_totalAllocatedBytes, allocSize);
                GCObject* obj = (GCObject*)result;
                obj->MethodTable = pMT;
                if (pMT->HasComponentSize)
                {
                    obj->Length = length;
                }
                RegisterNewObject(obj, flags);
                return obj;
            }
        }

        return AllocObjectSlow(allocSize, flags, pMT, length);
    }""",
        "AllocObjectFastOrSlow",
    )

    replace_exact(
        p,
        """    [MethodImpl(MethodImplOptions.NoInlining)]
    private static GCObject* AllocObjectSlow(ref AllocContext ac, uint allocSize)
    {
        if (RefillAllocContext(ref ac, allocSize))
        {
            byte* result = ac.AllocPtr;
            ac.AllocPtr += allocSize;
            ac.AllocBytes += allocSize;
            s_totalAllocatedBytes += allocSize;
            return (GCObject*)result;
        }

        // Last resort: collect and retry
        Collect();

        // Re-acquire ref after Collect (ReturnAllAllocContexts resets them)
        ac = ref GetCurrentAllocContext();

        if (RefillAllocContext(ref ac, allocSize))
        {
            byte* result = ac.AllocPtr;
            ac.AllocPtr += allocSize;
            ac.AllocBytes += allocSize;
            s_totalAllocatedBytes += allocSize;
            return (GCObject*)result;
        }

        return null;
    }""",
        """    [MethodImpl(MethodImplOptions.NoInlining)]
    private static GCObject* AllocObjectSlow(uint allocSize, GC_ALLOC_FLAGS flags, MethodTable* pMT, int length)
    {
        ulong heapFlags = AcquireHeapLockIrqSafe();
        ref AllocContext ac = ref GetCurrentAllocContext();
        if (RefillAllocContext(ref ac, allocSize))
        {
            byte* result = ac.AllocPtr;
            ac.AllocPtr += allocSize;
            ac.AllocBytes += allocSize;
            Interlocked.Add(ref s_totalAllocatedBytes, allocSize);
            GCObject* obj = (GCObject*)result;
            obj->MethodTable = pMT;
            if (pMT->HasComponentSize)
            {
                obj->Length = length;
            }
            RegisterNewObject(obj, flags);
            ReleaseHeapLockIrqSafe(heapFlags);
            return obj;
        }
        ReleaseHeapLockIrqSafe(heapFlags);

        // Last resort: collect and retry (interrupts enabled during Collect entry so STW can't deadlock)
        Collect();

        heapFlags = AcquireHeapLockIrqSafe();
        ac = ref GetCurrentAllocContext();
        if (RefillAllocContext(ref ac, allocSize))
        {
            byte* result = ac.AllocPtr;
            ac.AllocPtr += allocSize;
            ac.AllocBytes += allocSize;
            Interlocked.Add(ref s_totalAllocatedBytes, allocSize);
            GCObject* obj = (GCObject*)result;
            obj->MethodTable = pMT;
            if (pMT->HasComponentSize)
            {
                obj->Length = length;
            }
            RegisterNewObject(obj, flags);
            ReleaseHeapLockIrqSafe(heapFlags);
            return obj;
        }
        ReleaseHeapLockIrqSafe(heapFlags);

        return null;
    }""",
        "AllocObjectSlow SMP",
    )

    replace_exact(
        p,
        """    public static void AddDeadThreadNonAllocBytes(ulong unused)
    {
        s_deadThreadsNonAllocBytes += unused;
    }""",
        """    public static void AddDeadThreadNonAllocBytes(ulong unused)
    {
        Interlocked.Add(ref s_deadThreadsNonAllocBytes, unused);
    }""",
        "AddDeadThreadNonAllocBytes Interlocked",
    )

    # 2. GarbageCollector.Mark.cs: scan Running threads on other CPUs using s_stwSavedRsp
    mark = root / GC_MARK
    replace_exact(
        mark,
        """        if (thread.State == SchedulerThreadState.Running)
        {
            return;
        }

        Scheduler.ThreadContext* ctx = thread.GetContext();""",
        """        nuint savedRsp = 0;
        if (thread.State == SchedulerThreadState.Running)
        {
            uint threadCpu = thread.CpuId;
            if (threadCpu < 256)
            {
                savedRsp = s_stwSavedRsp[threadCpu * 8];
            }
            if (savedRsp == 0)
            {
                return;
            }
        }
        else
        {
            savedRsp = thread.StackPointer;
        }

        Scheduler.ThreadContext* ctx = (Scheduler.ThreadContext*)savedRsp;""",
        "ScanThreadStack STW Running CPU",
    )

    # 3. GarbageCollector.Finalizer.cs: protect s_finalizable / queue with SpinLock
    fin = root / GC_FINALIZER
    replace_exact(
        fin,
        """    private static bool s_runningFinalizers;""",
        """    private static bool s_runningFinalizers;
    private static Cosmos.Kernel.Core.Scheduler.SpinLock s_finalizerLock;""",
        "Finalizer lock field",
    )
    replace_exact(
        fin,
        """        using (InternalCpu.DisableInterruptsScope())
        {
            if (!s_finalizable.Add(obj))""",
        """        using (s_finalizerLock.AcquireIrqSafe())
        {
            if (!s_finalizable.Add(obj))""",
        "AddFinalizable lock",
    )
    replace_exact(
        fin,
        """        using (InternalCpu.DisableInterruptsScope())
        {
            while (s_finalizerQueueHead < s_finalizerQueue.Count)""",
        """        using (s_finalizerLock.AcquireIrqSafe())
        {
            while (s_finalizerQueueHead < s_finalizerQueue.Count)""",
        "DequeueFinalizable lock",
    )
    replace_exact(
        fin,
        """        using (InternalCpu.DisableInterruptsScope())
        {
            if (s_runningFinalizers)""",
        """        using (s_finalizerLock.AcquireIrqSafe())
        {
            if (s_runningFinalizers)""",
        "RunFinalizers lock",
    )
    replace_exact(
        fin,
        """        using (InternalCpu.DisableInterruptsScope())
        {
            return s_finalizerQueueHead < s_finalizerQueue.Count || s_runningFinalizers;""",
        """        using (s_finalizerLock.AcquireIrqSafe())
        {
            return s_finalizerQueueHead < s_finalizerQueue.Count || s_runningFinalizers;""",
        "FinalizationPending lock",
    )

    # 4. GCHandleManager.cs: ensure MemoryBarrier before publishing handle
    gh = root / GC_HANDLE_MGR
    replace_exact(
        gh,
        """            handle->Object = obj;
            handle->Type = handleType;
            handle->ExtraInfo = extraInfo;""",
        """            handle->Object = obj;
            handle->Type = handleType;
            handle->ExtraInfo = extraInfo;
            Thread.MemoryBarrier();""",
        "GCHandleManager barrier",
    )


def patch_scheduler(root: Path) -> None:
    # 1. PerCpuState.cs: add BusyTicks, IdleTicks, ContextSwitchCount
    pcs = root / PER_CPU_STATE
    replace_exact(
        pcs,
        """    internal SpinLock _lock;""",
        """    private struct CacheLinePad64
    {
        private ulong _p0, _p1, _p2, _p3, _p4, _p5, _p6, _p7;
    }

    private CacheLinePad64 _padBefore;
    internal SpinLock _lock;
    internal long BusyTicks;
    internal long IdleTicks;
    internal ulong ContextSwitchCount;
    internal uint PhysicalCoreId;
    internal uint SmtGroupId;
    private CacheLinePad64 _padAfter;""",
        "PerCpuState telemetry fields",
    )

    # 1b. SchedulerThread: add internal CpuAffinityMask (default all CPUs)
    st_path = root / Path("src/Cosmos.Kernel.Core/Scheduler/SchedulerThread.cs")
    replace_exact(
        st_path,
        """    internal AllocContext _allocContext;""",
        """    internal AllocContext _allocContext;
    internal ulong CpuAffinityMask = ulong.MaxValue;""",
        "SchedulerThread CpuAffinityMask",
    )

    # 2. SchedulerManager.cs: add s_threadRegistryLock, ManagedApCount, StartManagedAps, ApManagedMain, SelectTargetCpuForNewThread, per-CPU accounting
    sm = root / SCHEDULER_MGR
    replace_exact(
        sm,
        """    private static SpinLock s_globalLock;""",
        """    private static SpinLock s_globalLock;
    private static SpinLock s_threadRegistryLock;
    private static int s_managedApCount;
    private static uint s_nextRrCpu;
    private static uint s_balanceTickCounter;

    internal static int ManagedApCount => Volatile.Read(ref s_managedApCount);""",
        "SchedulerManager SMP fields",
    )

    replace_exact(
        sm,
        """        using (InternalCpu.DisableInterruptsScope())
        {
            // Idempotent: SetScheduler hands every registry entry to the""",
        """        using (s_threadRegistryLock.AcquireIrqSafe())
        {
            // Idempotent: SetScheduler hands every registry entry to the""",
        "RegisterThread lock",
    )

    replace_exact(
        sm,
        """        if (s_allThreads is null)
        {
            return;
        }

        for (int i = 0; i < s_allThreads.Length; i++)
        {
            if (s_allThreads[i] == thread)
            {
                if (!thread.IsIdle)
                {
                    s_exitedNonIdleRuntimeNs += thread.TotalRuntime;
                }
                s_allThreads[i] = null;
                s_allThreadCount--;
                return;
            }
        }
    }""",
        """        using (s_threadRegistryLock.AcquireIrqSafe())
        {
            if (s_allThreads is null)
            {
                return;
            }

            for (int i = 0; i < s_allThreads.Length; i++)
            {
                if (s_allThreads[i] == thread)
                {
                    if (!thread.IsIdle)
                    {
                        s_exitedNonIdleRuntimeNs += thread.TotalRuntime;
                    }
                    s_allThreads[i] = null;
                    s_allThreadCount--;
                    return;
                }
            }
        }
    }""",
        "UnregisterThread lock",
    )

    replace_exact(
        sm,
        """        using (InternalCpu.DisableInterruptsScope())
        {
            PerCpuState state = s_cpuStates[cpuId];

            // A wake for a thread that is already runnable does nothing:""",
        """        uint targetCpu = thread.CpuId < s_cpuCount ? thread.CpuId : cpuId;
        using (s_cpuStates[targetCpu]._lock.AcquireIrqSafe())
        {
            PerCpuState state = s_cpuStates[targetCpu];

            // A wake for a thread that is already runnable does nothing:""",
        "ReadyThread per-cpu lock",
    )

    replace_exact(
        sm,
        """        using (InternalCpu.DisableInterruptsScope())
        {
            PerCpuState state = s_cpuStates[cpuId];

            thread.State = SchedulerThreadState.Blocked;""",
        """        using (s_cpuStates[cpuId]._lock.AcquireIrqSafe())
        {
            PerCpuState state = s_cpuStates[cpuId];

            thread.State = SchedulerThreadState.Blocked;""",
        "BlockThread per-cpu lock",
    )

    replace_exact(
        sm,
        """        // No lock needed - interrupts are already disabled in interrupt context
        SchedulerThread? prev = state.CurrentThread;
        SchedulerThread? next = s_currentScheduler.PickNext(state) ?? state.IdleThread;

        if (next is null)
        {
            // No thread to switch to - just continue with current
            // This happens when all threads have exited
            return;
        }""",
        """        state._lock.Acquire();
        try
        {
        SchedulerThread? prev = state.CurrentThread;
        SchedulerThread? next = s_currentScheduler.PickNext(state) ?? state.IdleThread;

        if (next is null)
        {
            // No thread to switch to - just continue with current
            // This happens when all threads have exited
            return;
        }""",
        "ScheduleFromInterrupt lock acquire",
    )

    replace_exact(
        sm,
        """        else if (next.State == SchedulerThreadState.Ready)
        {
            // The policy handed back the current thread's own entry, queued
            // by a wake that came before it left the CPU: it stays on.
            next.State = SchedulerThreadState.Running;
        }
    }""",
        """        else if (next.State == SchedulerThreadState.Ready)
        {
            // The policy handed back the current thread's own entry, queued
            // by a wake that came before it left the CPU: it stays on.
            next.State = SchedulerThreadState.Running;
        }
        }
        finally
        {
            state._lock.Release();
        }
    }""",
        "ScheduleFromInterrupt lock release",
    )

    replace_exact(
        sm,
        """            // No per-wake log here: this runs with interrupts masked, often
            // from an ISR, and each polled UART byte would stall every IRQ.
            state._needReschedule = true;
        }
    }""",
        """            // No per-wake log here: this runs with interrupts masked, often
            // from an ISR, and each polled UART byte would stall every IRQ.
            state._needReschedule = true;
        }

        uint currentCpu = GetCurrentCpuId();
        uint wakeCpu = thread.CpuId < s_cpuCount ? thread.CpuId : cpuId;
        if (wakeCpu != currentCpu && Volatile.Read(ref s_managedApCount) > 0)
        {
            CpuLocal.SendIpiToCpuCallback?.Invoke(wakeCpu, 0xF0);
        }
    }""",
        "ReadyThread cross-CPU wakeup IPI",
    )

    replace_exact(
        sm,
        """    /// <summary>
    /// Called from timer interrupt handler to process scheduling.""",
        """    internal static uint SelectTargetCpuForNewThread(SchedulerThread? thread)
    {
        if (!s_enabled || s_cpuStates == null || s_cpuCount <= 1)
        {
            return 0;
        }

        ulong mask = thread != null ? thread.CpuAffinityMask : ulong.MaxValue;
        if (thread != null && (thread.Flags & SchedulerThreadFlags.Pinned) != 0)
        {
            return thread.CpuId < s_cpuCount ? thread.CpuId : 0;
        }

        uint onlineCount = 1 + (uint)Volatile.Read(ref s_managedApCount);
        if (onlineCount > s_cpuCount)
        {
            onlineCount = s_cpuCount;
        }

        // Pass 1: Prefer an idle CPU whose physical core has no busy SMT sibling
        for (uint i = 0; i < onlineCount; i++)
        {
            if (i < 64 && (mask & (1UL << (int)i)) == 0)
            {
                continue;
            }
            PerCpuState? st = s_cpuStates[i];
            if (st != null && ReferenceEquals(st.CurrentThread, st.IdleThread) && GetPendingTaskCount(i) == 0 && IsPhysicalCoreIdle(st.PhysicalCoreId, onlineCount))
            {
                return i;
            }
        }

        // Pass 2: Prefer any idle logical CPU with empty runqueue
        for (uint i = 0; i < onlineCount; i++)
        {
            if (i < 64 && (mask & (1UL << (int)i)) == 0)
            {
                continue;
            }
            PerCpuState? st = s_cpuStates[i];
            if (st != null && ReferenceEquals(st.CurrentThread, st.IdleThread) && GetPendingTaskCount(i) == 0)
            {
                return i;
            }
        }

        // Pass 3: Round-robin / least-loaded among allowed online CPUs
        uint start = Interlocked.Increment(ref s_nextRrCpu) % onlineCount;
        uint bestCpu = start;
        int bestLoad = int.MaxValue;
        for (uint offset = 0; offset < onlineCount; offset++)
        {
            uint i = (start + offset) % onlineCount;
            if (i < 64 && (mask & (1UL << (int)i)) == 0)
            {
                continue;
            }
            int load = s_currentScheduler != null ? s_currentScheduler.GetRunQueueCount(s_cpuStates[i]) : 0;
            if (!ReferenceEquals(s_cpuStates[i].CurrentThread, s_cpuStates[i].IdleThread))
            {
                load++;
            }
            if (load < bestLoad)
            {
                bestLoad = load;
                bestCpu = i;
            }
        }
        return bestCpu;
    }

    private static bool IsPhysicalCoreIdle(uint coreId, uint onlineCount)
    {
        if (s_cpuStates == null)
        {
            return true;
        }
        for (uint i = 0; i < onlineCount; i++)
        {
            PerCpuState? st = s_cpuStates[i];
            if (st != null && st.PhysicalCoreId == coreId && !ReferenceEquals(st.CurrentThread, st.IdleThread))
            {
                return false;
            }
        }
        return true;
    }

    internal static void SetCpuTopology(uint cpuId, uint coreId, uint smtGroup)
    {
        if (s_cpuStates == null || cpuId >= (uint)s_cpuStates.Length)
        {
            return;
        }
        s_cpuStates[cpuId].PhysicalCoreId = coreId;
        s_cpuStates[cpuId].SmtGroupId = smtGroup;
    }

    internal static void SetThreadAffinity(uint threadId, ulong mask)
    {
        if (s_allThreads == null || mask == 0)
        {
            return;
        }
        using (s_threadRegistryLock.AcquireIrqSafe())
        {
            for (int i = 0; i < s_allThreads.Length; i++)
            {
                if (s_allThreads[i] != null && s_allThreads[i]!.Id == threadId)
                {
                    s_allThreads[i]!.CpuAffinityMask = mask;
                    return;
                }
            }
        }
    }

    internal static int GetPendingTaskCount(uint cpuId)
    {
        if (s_cpuStates == null || s_currentScheduler == null || cpuId >= (uint)s_cpuStates.Length)
        {
            return 0;
        }
        return s_currentScheduler.GetRunQueueCount(s_cpuStates[cpuId]);
    }

    private static void TryStealWork(uint dstCpu)
    {
        if (s_cpuStates == null || s_currentScheduler == null || s_cpuCount <= 1)
        {
            return;
        }
        uint onlineCount = 1 + (uint)Volatile.Read(ref s_managedApCount);
        if (onlineCount > s_cpuCount)
        {
            onlineCount = s_cpuCount;
        }
        if (dstCpu >= onlineCount)
        {
            return;
        }

        // SMT-aware stealing: if this CPU's physical core already has a busy SMT sibling,
        // yield stealing to idle physical cores first so we don't contend on SMT unnecessarily.
        bool dstCoreIdle = IsPhysicalCoreIdle(s_cpuStates[dstCpu].PhysicalCoreId, onlineCount);
        if (!dstCoreIdle)
        {
            for (uint i = 0; i < onlineCount; i++)
            {
                if (i != dstCpu && ReferenceEquals(s_cpuStates[i].CurrentThread, s_cpuStates[i].IdleThread) &&
                    IsPhysicalCoreIdle(s_cpuStates[i].PhysicalCoreId, onlineCount))
                {
                    return;
                }
            }
        }

        uint busiestCpu = dstCpu;
        int maxQ = 0;
        for (uint i = 0; i < onlineCount; i++)
        {
            if (i == dstCpu)
            {
                continue;
            }
            int q = s_currentScheduler.GetRunQueueCount(s_cpuStates[i]);
            if (q > maxQ)
            {
                maxQ = q;
                busiestCpu = i;
            }
        }

        if (busiestCpu == dstCpu || maxQ < 1)
        {
            return;
        }

        uint first = dstCpu < busiestCpu ? dstCpu : busiestCpu;
        uint second = dstCpu < busiestCpu ? busiestCpu : dstCpu;
        s_cpuStates[first]._lock.Acquire();
        s_cpuStates[second]._lock.Acquire();
        try
        {
            PerCpuState srcState = s_cpuStates[busiestCpu];
            PerCpuState dstState = s_cpuStates[dstCpu];
            int count = s_currentScheduler.GetRunQueueCount(srcState);
            if (count < 1 || s_currentScheduler.GetRunQueueCount(dstState) > 0)
            {
                return;
            }
            SchedulerThread? victim = s_currentScheduler.GetRunQueueThread(srcState, count - 1);
            if (victim == null || ReferenceEquals(victim, srcState.CurrentThread) || (victim.Flags & SchedulerThreadFlags.Pinned) != 0)
            {
                return;
            }
            if (dstCpu < 64 && (victim.CpuAffinityMask & (1UL << (int)dstCpu)) == 0)
            {
                return;
            }
            if (victim.State == SchedulerThreadState.Ready || victim.State == SchedulerThreadState.Created)
            {
                s_currentScheduler.OnThreadMigrate(victim, srcState, dstState);
                victim.CpuId = dstCpu;
                dstState._needReschedule = true;
            }
        }
        finally
        {
            s_cpuStates[second]._lock.Release();
            s_cpuStates[first]._lock.Release();
        }
    }

    internal static long GetCpuBusyTicks(uint cpuId)
    {
        if (s_cpuStates == null || cpuId >= (uint)s_cpuStates.Length)
        {
            return 0;
        }
        return Volatile.Read(ref s_cpuStates[cpuId].BusyTicks);
    }

    internal static long GetCpuIdleTicks(uint cpuId)
    {
        if (s_cpuStates == null || cpuId >= (uint)s_cpuStates.Length)
        {
            return 0;
        }
        return Volatile.Read(ref s_cpuStates[cpuId].IdleTicks);
    }

    internal static ulong GetCpuContextSwitchCount(uint cpuId)
    {
        if (s_cpuStates == null || cpuId >= (uint)s_cpuStates.Length)
        {
            return 0;
        }
        return Volatile.Read(ref s_cpuStates[cpuId].ContextSwitchCount);
    }

    internal static void StartManagedAps()
    {
        if (s_cpuStates == null || s_cpuCount <= 1)
        {
            return;
        }
#if ARCH_X64
        CpuLocal.CaptureBspTables();
        CpuLocal.ReleaseManagedAps();
        uint expectedAps = s_cpuCount - 1;
        while ((uint)Volatile.Read(ref s_managedApCount) < expectedAps)
        {
            Thread.SpinWait(8);
        }
        Serial.Write("[SMP3100] All ");
        Serial.WriteNumber(s_cpuCount);
        Serial.Write(" CPUs online in managed SMP mode\\n");
#endif
    }

    internal static void ApManagedMain(uint cpuId)
    {
        PerCpuState? state = GetCpuState(cpuId);
        if (state == null)
        {
            while (true)
            {
                InternalCpu.DisableInterrupts();
                InternalCpu.Halt();
            }
        }

        if (state.IdleThread == null)
        {
            var idleThread = new SchedulerThread
            {
                Id = AllocateThreadId(),
                CpuId = cpuId,
                State = SchedulerThreadState.Running,
                Flags = SchedulerThreadFlags.IdleThread | SchedulerThreadFlags.Pinned
            };
            RegisterThread(idleThread);
            state.IdleThread = idleThread;
        }
        else
        {
            state.IdleThread.CpuId = cpuId;
            state.IdleThread.State = SchedulerThreadState.Running;
        }
        state.CurrentThread = state.IdleThread;

#if ARCH_X64
        CpuLocal.InitializeApHalCallback?.Invoke();
        CpuLocal.MarkManagedOnline();
#endif
        Interlocked.Increment(ref s_managedApCount);

        while (true)
        {
            CpuLocal.EnableInterruptsAndHalt();
        }
    }

    /// <summary>
    /// Called from timer interrupt handler to process scheduling.""",
        "SchedulerManager SMP methods",
    )

    replace_exact(
        sm,
        """        // Check and wake up sleeping threads whose timeout has expired
        CheckSleepingThreads(elapsedNs);

        // Update timing and check if preemption needed
        bool needsReschedule = s_currentScheduler.OnTick(state, state.CurrentThread, elapsedNs);""",
        """        if (ReferenceEquals(state.CurrentThread, state.IdleThread))
        {
            state.IdleTicks++;
            if ((state.IdleTicks & 3) == 0 && Volatile.Read(ref s_managedApCount) > 0)
            {
                TryStealWork(cpuId);
            }
        }
        else
        {
            state.BusyTicks++;
        }

        // Only BSP (CPU 0) checks global sleeping threads
        if (cpuId == 0)
        {
            CheckSleepingThreads(elapsedNs);
        }

        // Update timing and check if preemption needed
        bool needsReschedule;
        state._lock.Acquire();
        try
        {
            needsReschedule = s_currentScheduler.OnTick(state, state.CurrentThread, elapsedNs);
        }
        finally
        {
            state._lock.Release();
        }
        if (state._needReschedule)
        {
            needsReschedule = true;
        }""",
        "OnTimerInterrupt per-cpu busy ticks",
    )

    replace_exact(
        sm,
        """        if (next != prev)
        {
            Interlocked.Increment(ref s_switchCount);""",
        """        if (next != prev)
        {
            Interlocked.Increment(ref s_switchCount);
            state.ContextSwitchCount++;
            next.CpuId = cpuId;""",
        "ScheduleFromInterrupt ContextSwitchCount",
    )

    # 3. libSystemNative.cs & KernelThread.cs: pick target CPU dynamically
    lsn = root / LIB_SYS_NATIVE
    replace_exact(
        lsn,
        """            SchedulerThread thread = new SchedulerThread
            {
                Id = SchedulerManager.AllocateThreadId(),
                CpuId = 0,
                State = SchedulerThreadState.Created,""",
        """            SchedulerThread thread = new SchedulerThread
            {
                Id = SchedulerManager.AllocateThreadId(),
                CpuId = SchedulerManager.SelectTargetCpuForNewThread(null),
                State = SchedulerThreadState.Created,""",
        "libSystemNative SelectTargetCpuForNewThread",
    )
    replace_exact(
        lsn,
        """            SchedulerManager.CreateThread(0, thread);
            SchedulerManager.ReadyThread(0, thread);""",
        """            SchedulerManager.CreateThread(thread.CpuId, thread);
            SchedulerManager.ReadyThread(thread.CpuId, thread);""",
        "libSystemNative Create/Ready on thread.CpuId",
    )

    kt = root / KERNEL_THREAD
    replace_exact(
        kt,
        """        SchedulerThread started = new()
        {
            Id = SchedulerManager.AllocateThreadId(),
            CpuId = 0,""",
        """        SchedulerThread started = new()
        {
            Id = SchedulerManager.AllocateThreadId(),
            CpuId = SchedulerManager.SelectTargetCpuForNewThread(null),""",
        "KernelThread SelectTargetCpuForNewThread",
    )


def patch_irq_context_guard(root: Path) -> None:
    p = root / IRQ_CTX_GUARD
    replace_exact(
        p,
        """    private static int s_depth;
    private static bool s_synthetic;

    /// <summary>True while a driver interrupt handler runs on this CPU.</summary>
    public static bool IsInHandler => Volatile.Read(ref s_depth) > 0;

    /// <summary>Marks the start of a handler dispatch. Interrupts are masked by the caller.</summary>
    /// <param name="synthetic">True when a test raises the source from thread context.</param>
    internal static void Enter(bool synthetic)
    {
        s_synthetic = synthetic;
        s_depth++;
    }

    /// <summary>Marks the end of a handler dispatch.</summary>
    internal static void Exit()
    {
        s_depth--;
    }

    /// <summary>Stops a thread-context member called from a driver interrupt handler.</summary>
    /// <param name="member">The member the caller is in, for the message.</param>
    /// <exception cref="InvalidOperationException">A driver interrupt handler is running, in a synthetic dispatch.</exception>
    public static void ThrowIfInHandler(string member)
    {
        if (!IsInHandler)
        {
            return;
        }

        if (s_synthetic)""",
        """    private static readonly int[] s_depth = new int[256];
    private static readonly bool[] s_synthetic = new bool[256];

    private static uint CurrentSlot()
    {
        uint cpu = Cosmos.Kernel.Core.CPU.CpuLocal.CurrentCpuId;
        return cpu < 256 ? cpu : 0;
    }

    /// <summary>True while a driver interrupt handler runs on this CPU.</summary>
    public static bool IsInHandler => Volatile.Read(ref s_depth[CurrentSlot()]) > 0;

    /// <summary>Marks the start of a handler dispatch. Interrupts are masked by the caller.</summary>
    /// <param name="synthetic">True when a test raises the source from thread context.</param>
    internal static void Enter(bool synthetic)
    {
        uint slot = CurrentSlot();
        s_synthetic[slot] = synthetic;
        s_depth[slot]++;
    }

    /// <summary>Marks the end of a handler dispatch.</summary>
    internal static void Exit()
    {
        s_depth[CurrentSlot()]--;
    }

    /// <summary>Stops a thread-context member called from a driver interrupt handler.</summary>
    /// <param name="member">The member the caller is in, for the message.</param>
    /// <exception cref="InvalidOperationException">A driver interrupt handler is running, in a synthetic dispatch.</exception>
    public static void ThrowIfInHandler(string member)
    {
        if (!IsInHandler)
        {
            return;
        }

        if (s_synthetic[CurrentSlot()])""",
        "InterruptContextGuard per-CPU",
    )


def patch_interop_sys_plug(root: Path) -> None:
    p = root / INTEROP_SYS_PLUG
    replace_exact(
        p,
        """    [PlugMember]
    internal static void LowLevelMonitor_Acquire(IntPtr monitor)
    {
        Log.Write("[LowLevelMonitor] Acquire BEGIN\\n");
        var gchandle = GCHandle<Monitor>.FromIntPtr(monitor);
        gchandle.Target.Acquire();
        Log.Write("[LowLevelMonitor] Acquire END\\n");
    }

    [PlugMember]
    internal static void LowLevelMonitor_Release(IntPtr monitor)
    {
        Log.Write("[LowLevelMonitor] Release\\n");
        var gchandle = GCHandle<Monitor>.FromIntPtr(monitor);
        gchandle.Target.Release();
    }

    [PlugMember]
    internal static void LowLevelMonitor_Wait(IntPtr monitor)
    {
        Log.Write("[LowLevelMonitor] Wait BEGIN\\n");
        var gchandle = GCHandle<Monitor>.FromIntPtr(monitor);
        gchandle.Target.Wait();
        Log.Write("[LowLevelMonitor] Wait END\\n");
    }

    [PlugMember]
    internal static bool LowLevelMonitor_TimedWait(IntPtr monitor, int timeoutMilliseconds)
    {
        Log.Write("[LowLevelMonitor] LowLevelMonitor_TimedWait: BEGIN, timeout=");
        Log.WriteNumber(timeoutMilliseconds);
        Log.Write("ms\\n");
        var mon = GCHandle<Monitor>.FromIntPtr(monitor).Target;

        if (timeoutMilliseconds < 0)
        {
            mon.Wait();
            return true;
        }

        mon.Wait(timeoutMilliseconds);

        return true;
    }

    [PlugMember]
    internal static void LowLevelMonitor_Signal_Release(IntPtr monitor)
    {
        Log.Write("[LowLevelMonitor] Signal_Release\\n");
        var gchandle = GCHandle<Monitor>.FromIntPtr(monitor);
        gchandle.Target.Signal();
    }""",
        """    [PlugMember]
    internal static void LowLevelMonitor_Acquire(IntPtr monitor)
    {
        var gchandle = GCHandle<Monitor>.FromIntPtr(monitor);
        gchandle.Target.Acquire();
    }

    [PlugMember]
    internal static void LowLevelMonitor_Release(IntPtr monitor)
    {
        var gchandle = GCHandle<Monitor>.FromIntPtr(monitor);
        gchandle.Target.Release();
    }

    [PlugMember]
    internal static void LowLevelMonitor_Wait(IntPtr monitor)
    {
        var gchandle = GCHandle<Monitor>.FromIntPtr(monitor);
        gchandle.Target.Wait();
    }

    [PlugMember]
    internal static bool LowLevelMonitor_TimedWait(IntPtr monitor, int timeoutMilliseconds)
    {
        var mon = GCHandle<Monitor>.FromIntPtr(monitor).Target;

        if (timeoutMilliseconds < 0)
        {
            mon.Wait();
            return true;
        }

        mon.Wait(timeoutMilliseconds);

        return true;
    }

    [PlugMember]
    internal static void LowLevelMonitor_Signal_Release(IntPtr monitor)
    {
        var gchandle = GCHandle<Monitor>.FromIntPtr(monitor);
        gchandle.Target.Signal();
    }""",
        "InteropSysPlug silence LowLevelMonitor",
    )


def patch_socket_metadata(root: Path) -> None:
    """Protect shared socket tables, never the blocking socket operation itself."""
    p = root / "src/Cosmos.Kernel.Plugs/System/Net/Sockets/SocketPlug.cs"
    tables = {
        "_protocolTypes": "ProtocolType", "s_tcpStateMachines": "TcpConnection",
        "_udpClients": "KernelUdpClient", "_endpoints": "IPEndPoint",
        "_localEndPoints": "IPEndPoint", "_remoteEndPoints": "IPEndPoint",
        "s_receiveTimeouts": "int", "s_sendTimeouts": "int",
    }
    for name, value in tables.items():
        replace_exact(p, f"Dictionary<int, {value}> {name} = [];",
                      f"SocketMetadataMap<{value}> {name} = new();", name)
    replace_exact(p, "HashSet<int> s_listeningSockets = [];",
                  "SocketMetadataSet s_listeningSockets = new();", "listening socket metadata")
    replace_exact(p, "    // Use object memory address as unique ID", """    // Each operation takes a short metadata lock and returns a snapshot/reference.
    // Never hold it while polling, waiting, sending, receiving or closing a socket.
    // Wrappers also protect callers in other plugs that access the public tables.
    public sealed class SocketMetadataMap<T>
    {
        private readonly object gate = new();
        private readonly Dictionary<int, T> values = new();
        public T this[int key]
        {
            get { lock (gate) return values[key]; }
            set { lock (gate) values[key] = value; }
        }
        public bool TryGetValue(int key, out T value)
        {
            lock (gate) return values.TryGetValue(key, out value);
        }
        public bool ContainsKey(int key) { lock (gate) return values.ContainsKey(key); }
        public bool TryAdd(int key, T value) { lock (gate) return values.TryAdd(key, value); }
        public bool Remove(int key) { lock (gate) return values.Remove(key); }
    }

    internal sealed class SocketMetadataSet
    {
        private readonly object gate = new();
        private readonly HashSet<int> values = new();
        public bool Contains(int key) { lock (gate) return values.Contains(key); }
        public bool Add(int key) { lock (gate) return values.Add(key); }
        public bool Remove(int key) { lock (gate) return values.Remove(key); }
    }

    // Use object memory address as unique ID""", "synchronized socket metadata wrappers")
    # The state machine is already visible to the receive worker. Initialize its
    # endpoints/TCB/status atomically with respect to that worker, but send the
    # SYN and wait for ESTABLISHED only after releasing the stack lock.
    replace_exact(p,
                  "        sm.RemoteEndPoint.Address = new Address4(remoteBytes[0], remoteBytes[1], remoteBytes[2], remoteBytes[3]);",
                  """        using (NetworkStackLock.Enter())
        {
        sm.RemoteEndPoint.Address = new Address4(remoteBytes[0], remoteBytes[1], remoteBytes[2], remoteBytes[3]);""",
                  "TCP connect initialization lock")
    replace_exact(p, "        sm.Status = Status.SYN_SENT;\n        sm.SendEmptyPacket(TcpFlags.SYN);",
                  "        sm.Status = Status.SYN_SENT;\n        }\n        sm.SendEmptyPacket(TcpFlags.SYN);",
                  "TCP connect release before send and wait")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cosmos_root", type=Path)
    parser.add_argument("--apply", action="store_true")
    args = parser.parse_args()
    if not args.apply:
        raise SystemExit("Pass --apply to patch the Cosmos 3.0.100 checkout.")
    root = args.cosmos_root.resolve()
    patch_interrupts_s(root)
    patch_cpu_local_and_smp_native(root)
    patch_limine_mp(root)
    patch_local_apic_and_irq_ctrl(root)
    patch_spinlock(root)
    patch_gc(root)
    patch_scheduler(root)
    patch_irq_context_guard(root)
    patch_interop_sys_plug(root)
    patch_socket_metadata(root)
    print("[SMP3100] Applied full managed SMP + GC STW overlay on Cosmos v3.0.100")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
