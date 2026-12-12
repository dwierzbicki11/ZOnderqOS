#!/usr/bin/env python3
"""Validate real Cosmos 3.0.95 native parked-AP serial evidence."""
from __future__ import annotations

import argparse
from pathlib import Path
import re

ACPI = re.compile(r"^\[ACPI\] Found (\d+) CPU\(s\)$")
STAGE1 = re.compile(r"^\[SMP3095-STAGE1\] Limine MP cpus=(\d+) bsp_apic=(\d+) AP_NOT_STARTED$")
STAGE2 = re.compile(r"^\[SMP3095-STAGE2\] cpus=(\d+) dense=0\.\.(\d+) AP_NOT_STARTED$")
STAGE3 = re.compile(r"^\[SMP3095-STAGE3\] BSP_GS=0 cpus=(\d+) AP_STACKS_RESERVED AP_NOT_STARTED$")
STAGE4 = re.compile(r"^\[SMP3095-STAGE4\] cpus=(\d+) native_ap_online=(\d+) AP_PARKED MANAGED_OFF$")
PANIC = re.compile(r"kernel panic|fatal:\s*exception|triple.fault|page fault", re.I)


def validate(log: str, expected_cpus: int) -> str:
    if not 1 <= expected_cpus <= 256:
        raise ValueError("requested CPU count is outside the xAPIC limit")
    lines = [line.strip() for line in log.replace("\r", "").splitlines()]
    if any(PANIC.search(line) for line in lines):
        raise ValueError("kernel failure marker")
    if not any("[Kernel] Calling Run()..." in line for line in lines):
        raise ValueError("guest did not reach the kernel main loop")

    evidence = (
        (ACPI, expected_cpus, "ACPI"),
        (STAGE1, expected_cpus, "Limine MP"),
        (STAGE2, expected_cpus, "dense CPU map"),
        (STAGE3, expected_cpus, "BSP GS/AP stacks"),
        (STAGE4, expected_cpus, "native AP rendezvous"),
    )
    matches = []
    for pattern, _, name in evidence:
        found = [match for line in lines if (match := pattern.fullmatch(line))]
        if len(found) != 1:
            raise ValueError(f"missing or duplicate {name} evidence")
        matches.append(found[0])

    if int(matches[0][1]) != expected_cpus or int(matches[1][1]) != expected_cpus:
        raise ValueError("ACPI and Limine CPU counts do not match the requested topology")
    if int(matches[1][2]) >= 256:
        raise ValueError("BSP APIC ID exceeds xAPIC range")
    if int(matches[2][1]) != expected_cpus or int(matches[2][2]) != expected_cpus - 1:
        raise ValueError("dense CPU map is incomplete")
    if int(matches[3][1]) != expected_cpus:
        raise ValueError("BSP GS/AP stack count differs from requested topology")
    if int(matches[4][1]) != expected_cpus or int(matches[4][2]) != expected_cpus - 1:
        raise ValueError("native AP online count is incomplete")
    if any("[SMP3095-STAGE" in line and "FAIL" in line for line in lines):
        raise ValueError("native SMP stage emitted a failure marker")
    if any("[SMP3095-STAGE23] PASS" in line for line in lines):
        raise ValueError("managed Stage 23 evidence is not part of this test")
    return (
        f"[SMP3095-STAGE4-GATE] PASS cpus={expected_cpus} "
        f"native_ap_online={expected_cpus - 1}; APs parked, managed OFF"
    )


def selftest() -> None:
    good = "\n".join((
        "[ACPI] Found 8 CPU(s)",
        "[SMP3095-STAGE1] Limine MP cpus=8 bsp_apic=0 AP_NOT_STARTED",
        "[SMP3095-STAGE2] cpus=8 dense=0..7 AP_NOT_STARTED",
        "[SMP3095-STAGE3] BSP_GS=0 cpus=8 AP_STACKS_RESERVED AP_NOT_STARTED",
        "[SMP3095-STAGE4] cpus=8 native_ap_online=7 AP_PARKED MANAGED_OFF",
        "[Kernel] Calling Run()...",
    ))
    assert "PASS cpus=8" in validate(good, 8)
    invalid = (
        good.replace("native_ap_online=7", "native_ap_online=6"),
        good.replace("dense=0..7", "dense=0..6"),
        good.replace("Found 8", "Found 4"),
        good + "\n" + good.splitlines()[4],
        good.replace("AP_PARKED MANAGED_OFF", "AP_NOT_STARTED"),
        good + "\nKernel Panic",
        good + "\n[SMP3095-STAGE23] PASS cpus=8",
    )
    for candidate in invalid:
        try:
            validate(candidate, 8)
        except ValueError:
            continue
        raise AssertionError(f"invalid SMP evidence accepted:\n{candidate}")
    one_cpu = good.replace("cpus=8", "cpus=1").replace("bsp_apic=0", "bsp_apic=0")
    one_cpu = one_cpu.replace("Found 8", "Found 1").replace("dense=0..7", "dense=0..0")
    one_cpu = one_cpu.replace("native_ap_online=7", "native_ap_online=0")
    assert "PASS cpus=1" in validate(one_cpu, 1)
    print("[SMP3095-STAGE4-GATE] PASS parser negative checks; no QEMU proof implied")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("log", type=Path, nargs="?")
    parser.add_argument("--cpus", type=int, default=8)
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args()
    if args.self_test:
        selftest()
        return
    if args.log is None:
        parser.error("real serial log required unless --self-test")
    try:
        print(validate(args.log.read_text(errors="replace"), args.cpus))
    except ValueError as error:
        parser.exit(1, f"[SMP3095-STAGE4-GATE][FAIL] {error}\n")


if __name__ == "__main__":
    main()
