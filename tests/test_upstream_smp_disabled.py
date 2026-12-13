#!/usr/bin/env python3
"""Static guard: default runtime remains stock; native SMP is opt-in only."""
from pathlib import Path
import re
ROOT = Path(__file__).resolve().parents[1]


def test_stock_smp_policy():
    obsolete = (
        "patches/cosmos-smt", "patches/cosmos-3094",
        "tools/prepare-cosmos-smt.sh", "tools/verify-smt-local.sh",
        "run-3094.sh", "run-core.sh",
        "source/Core/HtopSmokeTest.cs",
        ".github/workflows/smt-stage22.yml",
        ".github/workflows/smt-stage23.yml",
    )
    for entry in obsolete:
        assert not (ROOT / entry).exists(), f"retired SMP code still active: {entry}"
    project = (ROOT / "ZonderqOS.csproj").read_text()
    launcher = (ROOT / "run.sh").read_text()
    builder = (ROOT / "tools/build-cosmos-3095-local.sh").read_text()
    sdk = re.search(r'Sdk="Cosmos\.Sdk/([0-9.]+)"', project)
    assert sdk, "Cosmos SDK must be pinned"
    for package in ("Cosmos.Kernel", "Cosmos.Kernel.System"):
        assert f'Include="{package}" Version="{sdk[1]}"' in project
    assert "<CosmosEnableScheduler>true</CosmosEnableScheduler>" in project
    assert re.search(r"(?<!\w)-smp\s+1(?!\w)", launcher), "QEMU needs exactly 1 vCPU"
    assert 'build-cosmos-3095-local.sh' in launcher
    assert 'prepare-cosmos-smt.sh' not in launcher
    cmd = (ROOT / "source/Shell/Commands/CmdSmtCheck.cs").read_text()
    assert "HtopSmokeTest" not in (ROOT / "Kernel.cs").read_text()
    assert "ZONDERQ_HTOP_SMOKE_TEST" not in project
    assert "no certified AP or managed multicore execution" in cmd
    assert "PASS: scheduler reports active managed CPUs" in cmd
    assert "HardwareSnapshot.Capture()" in cmd
    assert re.search(r'^VERSION="\$\{ZONDERQ_COSMOS_VERSION:-3\.0\.\d+\}"$', builder, re.M)
    assert 'STAGE4="${ZONDERQ_3095_NATIVE_STAGE4:-false}"' in builder
    assert 'WORK_ROOT="${WORK_ROOT}-native-stage4"' in builder
    assert 'output_file="ZonderqOS-3095-smp-stage4-probe.iso"' in builder
    assert "Native SMP overlays are probe-only" in builder
    assert "--force --no-cache" not in builder, "NuGet cache must be reusable"
    print("[SMP-PAUSED] PASS: stock default; native Stage 4 requires an explicit isolated probe build")


if __name__ == "__main__":
    test_stock_smp_policy()
