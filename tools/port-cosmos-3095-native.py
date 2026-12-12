#!/usr/bin/env python3
"""Build a fail-closed native x64 SMP overlay for exact Cosmos v3.0.95."""
from __future__ import annotations

import argparse
from pathlib import Path
import subprocess

import os
TAG = os.environ.get("ZONDERQ_COSMOS_TAG", "v3.0.95")
BOOT = Path("src/Cosmos.Kernel.Boot.Limine/Limine.cs")
HAL = Path("src/Cosmos.Kernel.HAL.X64/X64PlatformInitializer.cs")
MP = Path("src/Cosmos.Kernel.Boot.Limine/LimineMp.cs")
CPU_LOCAL = Path("src/Cosmos.Kernel.Core/CPU/CpuLocal.cs")
NATIVE_AP = Path("src/Cosmos.Kernel.Core/CPU/NativeApStartup.cs")
SCHEDULER = Path("src/Cosmos.Kernel.Core/Scheduler/SchedulerManager.cs")
HAL_INIT = Path("src/Cosmos.Kernel.HAL/Internal/Runtime/CompilerHelpers/LibraryInitializer.cs")
ASM = Path("src/Cosmos.Kernel.Native.X64/CPU/Interrupts.s")
MAX_XAPIC_CPUS = 256

MP_SOURCE = r'''using System.Runtime.InteropServices;

namespace Cosmos.Kernel.Boot.Limine;

[StructLayout(LayoutKind.Sequential)]
public readonly unsafe struct LimineMpRequest()
{
    public readonly LimineID ID = new(0x95a67b819a1b857e, 0xa0b61b723b6a73e0);
    public readonly ulong Revision = 0;
    public readonly void* Response;
    public readonly ulong Flags = 0;
}

[StructLayout(LayoutKind.Sequential)]
public readonly unsafe struct LimineMpResponseX64
{
    public readonly ulong Revision;
    public readonly uint Flags;
    public readonly uint BspLapicId;
    public readonly ulong CpuCount;
    public readonly LimineMpInfoX64** Cpus;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct LimineMpInfoX64
{
    public uint ProcessorId;
    public uint LapicId;
    public ulong Reserved;
    public delegate* unmanaged<LimineMpInfoX64*, void> GotoAddress;
    public ulong ExtraArgument;
}

public static unsafe class LimineMp
{
    public const ulong MaxXApicCpuCount = 256;

    public static bool TryValidateX64(out ulong cpuCount, out uint bspLapicId)
    {
        cpuCount = 0;
        bspLapicId = 0;
        LimineMpResponseX64* response = (LimineMpResponseX64*)Limine.MP.Response;
        if (response == null || response->Cpus == null ||
            response->CpuCount == 0 || response->CpuCount > MaxXApicCpuCount ||
            (response->Flags & 1u) != 0)
        {
            return false;
        }

        ulong bspCount = 0;
        for (ulong i = 0; i < response->CpuCount; i++)
        {
            LimineMpInfoX64* cpu = response->Cpus[i];
            if (cpu == null || cpu->LapicId >= MaxXApicCpuCount)
            {
                return false;
            }

            if (cpu->LapicId == response->BspLapicId)
            {
                bspCount++;
            }

            for (ulong j = 0; j < i; j++)
            {
                LimineMpInfoX64* previous = response->Cpus[j];
                if (previous == null || previous->LapicId == cpu->LapicId)
                {
                    return false;
                }
            }
        }

        if (bspCount != 1)
        {
            return false;
        }

        cpuCount = response->CpuCount;
        bspLapicId = response->BspLapicId;
        return true;
    }
}
'''

STAGE1_PROOF = r'''        // SMP Stage 1: inspect Limine's x64 MP response; do not start APs.
        if (LimineMp.TryValidateX64(out ulong count, out uint bsp))
        {
            Serial.WriteString("[SMP3095-STAGE1] Limine MP cpus=");
            Serial.WriteNumber(count);
            Serial.WriteString(" bsp_apic=");
            Serial.WriteNumber(bsp);
            Serial.WriteString(" AP_NOT_STARTED\n");
        }
        else
        {
            Serial.WriteString("[SMP3095-STAGE1] UNAVAILABLE AP_NOT_STARTED\n");
        }
'''

STAGE2_METHOD = r'''
    public static bool TryAssignDenseX64CpuIds(out ulong cpuCount)
    {
        cpuCount = 0;
        if (!TryValidateX64(out ulong count, out uint bspLapicId))
        {
            return false;
        }

        LimineMpResponseX64* response = (LimineMpResponseX64*)Limine.MP.Response;
        for (ulong i = 0; i < count; i++)
        {
            if (response->Cpus[i]->GotoAddress != null)
            {
                return false;
            }
        }

        ulong nextId = 1;
        for (ulong i = 0; i < count; i++)
        {
            LimineMpInfoX64* desc = response->Cpus[i];
            desc->ExtraArgument = desc->LapicId == bspLapicId ? 0 : nextId++;
        }

        if (nextId != count)
        {
            return false;
        }

        cpuCount = count;
        return true;
    }
'''

STAGE2_PROOF = r'''        // Stage 2: dense logical IDs, independent of physical APIC IDs.
        if (LimineMp.TryAssignDenseX64CpuIds(out ulong denseCount))
        {
            Serial.WriteString("[SMP3095-STAGE2] cpus=");
            Serial.WriteNumber(denseCount);
            Serial.WriteString(" dense=0..");
            Serial.WriteNumber(denseCount - 1);
            Serial.WriteString(" AP_NOT_STARTED\n");
        }
        else
        {
            Serial.WriteString("[SMP3095-STAGE2] UNAVAILABLE AP_NOT_STARTED\n");
        }
'''

CPU_LOCAL_SOURCE = r'''using System.Runtime.InteropServices;
using System.Threading;

namespace Cosmos.Kernel.Core.CPU;

internal static partial class CpuLocal
{
#if ARCH_X64
    private static int s_initialized;

    [LibraryImport("*", EntryPoint = "_native_x64_init_percpu")]
    [SuppressGCTransition]
    private static partial void NativeInitialize(uint cpuId);

    [LibraryImport("*", EntryPoint = "_native_x64_get_current_cpu_id")]
    [SuppressGCTransition]
    private static partial uint NativeGetCurrentCpuId();

    [LibraryImport("*", EntryPoint = "_native_x64_smp3095_ap_stack_top")]
    [SuppressGCTransition]
    private static partial ulong NativeApStackTop(uint cpuId);

    internal static bool InitializeBsp()
    {
        NativeInitialize(0);
        if (NativeGetCurrentCpuId() != 0)
        {
            return false;
        }

        Volatile.Write(ref s_initialized, 1);
        return true;
    }

    internal static uint CurrentCpuId =>
        Volatile.Read(ref s_initialized) == 0 ? 0 : NativeGetCurrentCpuId();

    internal static bool IsBspGsInitialized =>
        Volatile.Read(ref s_initialized) != 0 && NativeGetCurrentCpuId() == 0;

    internal static bool ValidateApStacks(uint cpuCount)
    {
        if (cpuCount == 0 || cpuCount > 256)
        {
            return false;
        }

        ulong previousTop = 0;
        for (uint cpuId = 1; cpuId < cpuCount; cpuId++)
        {
            ulong top = NativeApStackTop(cpuId);
            if (top == 0 || (top & 4095UL) != 0 ||
                (previousTop != 0 && top - previousTop != 16384UL))
            {
                return false;
            }

            previousTop = top;
        }

        return true;
    }
#else
    internal static bool InitializeBsp() => true;
    internal static uint CurrentCpuId => 0;
    internal static bool IsBspGsInitialized => true;
    internal static bool ValidateApStacks(uint cpuCount) => cpuCount > 0;
#endif
}
'''

ASM_STAGE3 = r'''// Stage 3: native BSP GS identity and reserved, unused AP stacks.
.global _native_x64_init_percpu
_native_x64_init_percpu:
    cmp edi, 255
    ja .Lsmp3095_bad_id
    lea r8, [rip + _smp3095_cpu_slots]
    mov eax, edi
    shl rax, 6
    add r8, rax
    mov qword ptr [r8], rdi
    mov rax, r8
    mov rdx, rax
    shr rdx, 32
    mov ecx, 0xC0000101
    wrmsr
    ret
.Lsmp3095_bad_id:
    ud2

.global _native_x64_get_current_cpu_id
_native_x64_get_current_cpu_id:
    mov eax, dword ptr gs:[0]
    ret

.global _native_x64_smp3095_ap_stack_top
_native_x64_smp3095_ap_stack_top:
    test edi, edi
    jz .Lsmp3095_bad_stack
    cmp edi, 255
    ja .Lsmp3095_bad_stack
    lea rax, [rip + _smp3095_ap_stacks]
    mov ecx, edi
    shl rcx, 14
    add rax, rcx
    add rax, 16384
    ret
.Lsmp3095_bad_stack:
    xor eax, eax
    ret

'''

ASM_STAGE3_BSS = r'''// One 64-byte GS slot and one 16 KiB stack per xAPIC logical ID.
.balign 64
_smp3095_cpu_slots: .zero 16384
.balign 4096
_smp3095_ap_stacks: .zero 4194304
'''

STAGE3_INIT_OLD = r'''        if (InterruptManager.IsEnabled)
        {
            Serial.WriteString("[KERNEL]   - Initializing interrupts...\n");'''
STAGE3_INIT_NEW = r'''        if (InterruptManager.IsEnabled)
        {
            if (!CpuLocal.InitializeBsp())
            {
                Panic.Halt("SMP3095 Stage3: BSP per-CPU identity failed.");
            }

            Serial.WriteString("[KERNEL]   - Initializing interrupts...\n");'''

STAGE3_PROOF = r'''        if (!LimineMp.TryValidateX64(out ulong gsCount, out _) ||
            !CpuLocal.IsBspGsInitialized ||
            !CpuLocal.ValidateApStacks((uint)gsCount))
        {
            Serial.WriteString("[SMP3095-STAGE3] FAIL AP_NOT_STARTED\n");
            Cosmos.Kernel.Core.Panic.Halt("SMP3095 Stage3 per-CPU or AP stack validation failed.");
        }

        Serial.WriteString("[SMP3095-STAGE3] BSP_GS=0 cpus=");
        Serial.WriteNumber(gsCount);
        Serial.WriteString(" AP_STACKS_RESERVED AP_NOT_STARTED\n");
'''

STAGE4_METHOD = r'''
    public static bool TryPublishNativeParkedAps(ulong entry, out ulong cpuCount)
    {
        cpuCount = 0;
        if (entry == 0 || !TryValidateX64(out ulong count, out uint bspLapicId))
        {
            return false;
        }

        LimineMpResponseX64* response = (LimineMpResponseX64*)Limine.MP.Response;
        ulong expectedApId = 1;
        for (ulong i = 0; i < count; i++)
        {
            LimineMpInfoX64* desc = response->Cpus[i];
            ulong expectedId = desc->LapicId == bspLapicId ? 0 : expectedApId++;
            if (desc->ExtraArgument != expectedId || desc->GotoAddress != null)
            {
                return false;
            }
        }

        if (expectedApId != count)
        {
            return false;
        }

        System.Threading.Thread.MemoryBarrier();
        for (ulong i = 0; i < count; i++)
        {
            LimineMpInfoX64* desc = response->Cpus[i];
            if (desc->LapicId != bspLapicId)
            {
                desc->GotoAddress = (delegate* unmanaged<LimineMpInfoX64*, void>)entry;
            }
        }

        cpuCount = count;
        return true;
    }
'''

NATIVE_AP_SOURCE = r'''using System.Runtime.InteropServices;
using Cosmos.Kernel.Boot.Limine;

namespace Cosmos.Kernel.Core.CPU;

internal static partial class CpuLocal
{
#if ARCH_X64
    [LibraryImport("*", EntryPoint = "_native_x64_smp3095_ap_entry_address")]
    [SuppressGCTransition]
    private static partial ulong NativeApEntryAddress();

    [LibraryImport("*", EntryPoint = "_native_x64_smp3095_ap_is_online")]
    [SuppressGCTransition]
    private static partial uint NativeApIsOnline(uint logicalId);

    internal static ulong ParkedApEntryAddress => NativeApEntryAddress();

    internal static bool IsNativeApOnline(uint logicalId) =>
        logicalId != 0 && logicalId < LimineMp.MaxXApicCpuCount &&
        NativeApIsOnline(logicalId) == 1;
#else
    internal static ulong ParkedApEntryAddress => 0;
    internal static bool IsNativeApOnline(uint logicalId) => false;
#endif
}
'''

ASM_STAGE4 = r'''// Stage 4: native Limine AP entry and parked-online probe.
.global _native_x64_smp3095_ap_entry_address
_native_x64_smp3095_ap_entry_address:
    lea rax, [rip + _native_x64_smp3095_park_ap]
    ret

.global _native_x64_smp3095_ap_is_online
_native_x64_smp3095_ap_is_online:
    test edi, edi
    jz .Lsmp3095_ap_offline
    cmp edi, 255
    ja .Lsmp3095_ap_offline
    lea rax, [rip + _smp3095_cpu_slots]
    mov ecx, edi
    shl rcx, 6
    add rax, rcx
    mov eax, dword ptr [rax + 8]
    ret
.Lsmp3095_ap_offline:
    xor eax, eax
    ret

// Limine transfers here with the descriptor in RDI. This entry never calls
// managed code, enables interrupts, or touches a runtime/scheduler service.
.global _native_x64_smp3095_park_ap
_native_x64_smp3095_park_ap:
    cli
    mov r10, qword ptr [rdi + 24]
    test r10, r10
    jz .Lsmp3095_invalid_ap
    cmp r10, 255
    ja .Lsmp3095_invalid_ap

    lea rsp, [rip + _smp3095_ap_stacks]
    mov rax, r10
    shl rax, 14
    add rsp, rax
    add rsp, 16384
    and rsp, -16

    lea r8, [rip + _smp3095_cpu_slots]
    mov rax, r10
    shl rax, 6
    add r8, rax
    mov qword ptr [r8], r10
    mov rax, r8
    mov rdx, rax
    shr rdx, 32
    mov ecx, 0xC0000101
    wrmsr
    mov eax, dword ptr gs:[0]
    cmp eax, r10d
    jne .Lsmp3095_invalid_ap
    mov dword ptr [r8 + 8], 1

.Lsmp3095_park_native:
    cli
    hlt
    jmp .Lsmp3095_park_native
.Lsmp3095_invalid_ap:
    cli
.Lsmp3095_invalid_halt:
    hlt
    jmp .Lsmp3095_invalid_halt

'''

STAGE4_PROOF = r'''        if (!LimineMp.TryValidateX64(out ulong candidateCount, out _) ||
            (candidateCount > 1 &&
             (!X64CpuOps.IsTscCalibrated || X64CpuOps.TscFrequency <= 0)))
        {
            Serial.WriteString("[SMP3095-STAGE4] FAIL AP_PREFLIGHT MANAGED_OFF\n");
            Cosmos.Kernel.Core.Panic.Halt("SMP3095 Stage4 AP or timeout preflight failed.");
        }

        if (!LimineMp.TryPublishNativeParkedAps(CpuLocal.ParkedApEntryAddress,
                                                 out ulong nativeCpuCount))
        {
            Serial.WriteString("[SMP3095-STAGE4] FAIL AP_PUBLISH MANAGED_OFF\n");
            Cosmos.Kernel.Core.Panic.Halt("SMP3095 Stage4 AP publication failed.");
        }

        ulong observedAps = 0;
        if (nativeCpuCount > 1)
        {
            const ulong timeoutSeconds = 10;
            ulong timeoutTicks = checked((ulong)X64CpuOps.TscFrequency * timeoutSeconds);
            ulong startTsc = X64CpuOps.ReadTSC();
            for (uint logicalId = 1; logicalId < nativeCpuCount; logicalId++)
            {
                while (!CpuLocal.IsNativeApOnline(logicalId))
                {
                    if (X64CpuOps.ReadTSC() - startTsc >= timeoutTicks)
                    {
                        Serial.WriteString("[SMP3095-STAGE4] FAIL AP_TIMEOUT MANAGED_OFF\n");
                        Cosmos.Kernel.Core.Panic.Halt("SMP3095 Stage4 AP rendezvous timed out.");
                    }

                    System.Threading.Thread.SpinWait(8);
                }

                observedAps++;
            }
        }

        Serial.WriteString("[SMP3095-STAGE4] cpus=");
        Serial.WriteNumber(nativeCpuCount);
        Serial.WriteString(" native_ap_online=");
        Serial.WriteNumber(observedAps);
        Serial.WriteString(" AP_PARKED MANAGED_OFF\n");
'''


def fail(message: str) -> None:
    raise SystemExit(f"[SMP3095-NATIVE][FAIL] {message}")


def git(root: Path, *args: str) -> str:
    result = subprocess.run(
        ["git", "-C", str(root), *args],
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    if result.returncode:
        fail(f"git {' '.join(args)}: {result.stderr.strip()}")
    return result.stdout.rstrip("\n")


def source_at_head(root: Path, path: Path) -> str:
    result = subprocess.run(
        ["git", "-C", str(root), "show", f"HEAD:{path.as_posix()}"],
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    if result.returncode:
        fail(f"missing exact v3.0.95 source {path}: {result.stderr.strip()}")
    return result.stdout


def replace_exact(text: str, original: str, replacement: str, name: str) -> str:
    count = text.count(original)
    if count != 1:
        fail(f"{name}: expected one exact v3.0.95 anchor; found {count}")
    return text.replace(original, replacement, 1)


def compose(root: Path) -> list[dict[Path, str]]:
    boot = source_at_head(root, BOOT)
    hal = source_at_head(root, HAL)
    mp = replace_exact(
        boot,
        "    public static readonly LimineStackSizeRequest StackSize = new(LimineStackSizeRequest.DefaultRequestedSize);",
        "    public static readonly LimineMpRequest MP = new();\n"
        "    public static readonly LimineStackSizeRequest StackSize = new(LimineStackSizeRequest.DefaultRequestedSize);",
        str(BOOT),
    )
    hal = replace_exact(
        hal,
        "using Cosmos.Kernel.Core;\n",
        "using Cosmos.Kernel.Boot.Limine;\nusing Cosmos.Kernel.Core;\n",
        str(HAL),
    )
    hal = replace_exact(
        hal, "        AcpiMadt.DisplayMadtInfo();\n",
        "        AcpiMadt.DisplayMadtInfo();\n" + STAGE1_PROOF,
        str(HAL),
    )
    stages = [{BOOT: mp, HAL: hal, MP: MP_SOURCE}]

    stage2_mp = replace_exact(
        stages[0][MP],
        "        return true;\n    }\n}\n",
        "        return true;\n    }\n" + STAGE2_METHOD + "}\n",
        str(MP),
    )
    stage2_hal = replace_exact(
        stages[0][HAL],
        "        // SMP Stage 1: inspect Limine's x64 MP response; do not start APs.\n",
        STAGE2_PROOF + "\n"
        "        // SMP Stage 1: inspect Limine's x64 MP response; do not start APs.\n",
        str(HAL),
    )
    stages.append({**stages[0], MP: stage2_mp, HAL: stage2_hal})

    stage3 = dict(stages[1])
    scheduler = source_at_head(root, SCHEDULER)
    scheduler = replace_exact(
        scheduler,
        "    internal static uint GetCurrentCpuId() => 0;",
        "    internal static uint GetCurrentCpuId() => CpuLocal.CurrentCpuId;",
        str(SCHEDULER),
    )
    hal_init = source_at_head(root, HAL_INIT)
    hal_init = replace_exact(hal_init, STAGE3_INIT_OLD, STAGE3_INIT_NEW, str(HAL_INIT))
    asm = source_at_head(root, ASM)
    asm = replace_exact(
        asm, "// void _native_set_context_switch_sp",
        ASM_STAGE3 + "// void _native_set_context_switch_sp", str(ASM),
    )
    asm = replace_exact(asm, ".bss\n", ".bss\n" + ASM_STAGE3_BSS, str(ASM))
    stage3_hal = replace_exact(
        stage3[HAL],
        STAGE2_PROOF,
        STAGE2_PROOF + "\n" + STAGE3_PROOF,
        str(HAL),
    )
    stage3.update({
        HAL: stage3_hal,
        CPU_LOCAL: CPU_LOCAL_SOURCE,
        SCHEDULER: scheduler,
        HAL_INIT: hal_init,
        ASM: asm,
    })
    stages.append(stage3)

    stage4 = dict(stage3)
    stage4_mp = replace_exact(
        stage3[MP],
        "        return true;\n    }\n}\n",
        "        return true;\n    }\n" + STAGE4_METHOD + "}\n",
        str(MP),
    )
    stage4_asm = replace_exact(
        stage3[ASM],
        "// void _native_set_context_switch_sp",
        ASM_STAGE4 + "// void _native_set_context_switch_sp",
        str(ASM),
    )
    stage4_hal = replace_exact(
        stage3[HAL],
        "        _pit.RegisterIRQHandler();\n",
        "        _pit.RegisterIRQHandler();\n\n" + STAGE4_PROOF,
        str(HAL),
    )
    stage4.update({MP: stage4_mp, ASM: stage4_asm, HAL: stage4_hal, NATIVE_AP: NATIVE_AP_SOURCE})
    stages.append(stage4)
    return stages


def expected_status(root: Path, sources: dict[Path, str]) -> set[str]:
    result: set[str] = set()
    for path in sources:
        tracked = subprocess.run(
            ["git", "-C", str(root), "ls-files", "--error-unmatch", path.as_posix()],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        ).returncode == 0
        result.add(f" M {path.as_posix()}" if tracked else f"?? {path.as_posix()}")
    return result


def matches(root: Path, sources: dict[Path, str], expected: set[str]) -> bool:
    status = set(git(root, "status", "--porcelain", "--untracked-files=all").splitlines())
    return status == expected and all(
        (root / path).is_file() and (root / path).read_text() == content
        for path, content in sources.items()
    )


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("cosmos_checkout", type=Path)
    parser.add_argument("--stage", type=int, choices=range(1, 5), required=True)
    parser.add_argument("--apply", action="store_true")
    args = parser.parse_args()
    root = args.cosmos_checkout.resolve()
    if not (root / ".git").exists():
        fail("expected an isolated Cosmos git checkout")
    tag_sha = git(root, "rev-parse", f"refs/tags/{TAG}^{{commit}}")
    if git(root, "rev-parse", "HEAD") != tag_sha:
        fail(f"HEAD is not exact {TAG}; refusing to patch another Cosmos revision")

    stages = compose(root)
    pristine_status = set(git(root, "status", "--porcelain", "--untracked-files=all").splitlines())
    current_stage = 0 if not pristine_status else -1
    if current_stage == 0:
        for path in (MP, CPU_LOCAL, NATIVE_AP):
            if (root / path).exists():
                fail(f"unexpected source file exists in pristine checkout: {path}")
    for index, sources in enumerate(stages, start=1):
        if matches(root, sources, expected_status(root, sources)):
            current_stage = index

    target = args.stage
    if current_stage < 0:
        fail("unrecognized or partially applied source changes; refusing overwrite")
    if current_stage > target:
        fail(f"checkout already has Stage {current_stage}; refusing to downgrade to Stage {target}")
    if current_stage not in (0, target - 1, target):
        fail(f"Stage {target} requires an exact pristine or Stage {target - 1} source tree")

    desired = stages[target - 1]
    if current_stage == target:
        print(f"[SMP3095-STAGE{target}] REUSED exact Cosmos {TAG} overlay")
        return
    if not args.apply:
        print(f"[SMP3095-STAGE{target}] CHECK PASS exact {TAG} anchors; no files modified")
        return

    for path, content in desired.items():
        (root / path).parent.mkdir(parents=True, exist_ok=True)
        (root / path).write_text(content)
    if not matches(root, desired, expected_status(root, desired)):
        fail("post-write verification failed")
    print(f"[SMP3095-STAGE{target}] PATCHED exact Cosmos {TAG} source")
    print("[SMP3095-NATIVE] managed AP execution, GC, scheduler, IPI and AP timers remain disabled")


if __name__ == "__main__":
    main()
