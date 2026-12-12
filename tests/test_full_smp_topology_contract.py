#!/usr/bin/env python3
"""Static contract for the x64 topology discovery stage."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
cpu = (ROOT / "source/Platform/X64/CpuHardwareInfo.cs").read_text()
snapshot = (ROOT / "source/Core/HardwareSnapshot.cs").read_text()
lscpu = (ROOT / "source/Shell/Commands/CmdLscpu.cs").read_text()

required_cpu = (
    "DetectMadtTopology",
    "X2ApicSupported",
    "SmtSupported",
    "MadtCpuCount",
    "EnabledCpuCount",
    "BspApicId",
    "TopologySource",
)
for symbol in required_cpu:
    assert symbol in cpu, f"missing topology symbol: {symbol}"

for symbol in (
    "MADT+CPUID",
    "madt->CpuCount",
    "cpu.IsEnabled",
    "LocalApic.GetId",
):
    assert symbol in cpu, f"missing MADT/CPUID behavior: {symbol}"

assert "SmtSupported" in snapshot
assert "TopologySource" in snapshot
assert "MADT CPU entries:" in lscpu
assert "Enabled CPU entries:" in lscpu
assert "Topology source:" in lscpu

fixed_limits = (
    "LogicalProcessors = 4;",
    "LogicalProcessors = 8;",
    "LogicalProcessors = 16;",
)
for limit in fixed_limits:
    assert limit not in cpu, f"fixed topology limit remains: {limit}"

print("[SMP-TOPOLOGY] PASS: dynamic MADT/CPUID topology contract")
