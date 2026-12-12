#!/usr/bin/env python3
"""Static contract for the opt-in Cosmos 3.0.95 native AP bootstrap."""
from pathlib import Path
import importlib.util

ROOT = Path(__file__).resolve().parents[1]
path = ROOT / "tools/port-cosmos-3095-native.py"
spec = importlib.util.spec_from_file_location("cosmos_3095_native_overlay", path)
assert spec is not None and spec.loader is not None
overlay = importlib.util.module_from_spec(spec)
spec.loader.exec_module(overlay)

assert overlay.TAG == "v3.0.95"
assert overlay.MAX_XAPIC_CPUS == 256
assert "MaxXApicCpuCount = 256" in overlay.MP_SOURCE
assert "response->CpuCount > MaxXApicCpuCount" in overlay.MP_SOURCE
assert "BspLapicId" in overlay.MP_SOURCE and "GotoAddress" in overlay.MP_SOURCE

assert "desc->ExtraArgument = desc->LapicId == bspLapicId ? 0 : nextId++;" in overlay.STAGE2_METHOD
assert "response->Cpus[i]->GotoAddress != null" in overlay.STAGE2_METHOD
assert "_native_x64_init_percpu" in overlay.ASM_STAGE3
assert "wrmsr" in overlay.ASM_STAGE3 and "gs:[0]" in overlay.ASM_STAGE3
assert "_smp3095_ap_stacks: .zero 4194304" in overlay.ASM_STAGE3_BSS
assert "_native_x64_smp3095_park_ap" in overlay.ASM_STAGE4
assert "cli" in overlay.ASM_STAGE4 and "hlt" in overlay.ASM_STAGE4
assert "sti" not in overlay.ASM_STAGE4
assert "call " not in overlay.ASM_STAGE4.lower()
assert "mov dword ptr [r8 + 8], 1" in overlay.ASM_STAGE4
assert "SchedulerManager" not in overlay.ASM_STAGE4
assert "GarbageCollector" not in overlay.ASM_STAGE4
assert "SchedulerManager" not in overlay.NATIVE_AP_SOURCE
assert "GarbageCollector" not in overlay.NATIVE_AP_SOURCE
assert "timeoutSeconds = 10" in overlay.STAGE4_PROOF
assert "X64CpuOps.IsTscCalibrated" in overlay.STAGE4_PROOF
assert "AP_TIMEOUT" in overlay.STAGE4_PROOF
assert "MANAGED_OFF" in overlay.STAGE4_PROOF

builder = (ROOT / "tools/build-cosmos-3095-local.sh").read_text()
assert 'STAGE4="${ZONDERQ_3095_NATIVE_STAGE4:-false}"' in builder
assert 'python3 "$ROOT/tools/port-cosmos-3095-stage4.py" "$SOURCE" --apply' in builder
assert 'WORK_ROOT="${WORK_ROOT}-native-stage4"' in builder
assert 'output_file="ZonderqOS-3095-smp-stage4-probe.iso"' in builder
assert "Native SMP overlays are probe-only" in builder
assert "Disposable project pinned to exact Cosmos " in builder
assert 'Cosmos.Kernel.System' in builder
assert 'if [[ "$STAGE1" != true && "$STAGE2" != true' in builder

runner = (ROOT / "tools/run-smp-3095-native-qemu-matrix.sh").read_text()
for cpus in (1, 2, 4, 8, 12, 16, 32):
    assert str(cpus) in runner
assert "zqemu" in runner
print("[SMP3095-NATIVE] PASS static AP isolation, timeout, xAPIC bound and matrix contract")
