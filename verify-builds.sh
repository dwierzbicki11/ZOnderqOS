#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT_DIR"

fail() {
    echo "[VERIFY][FAIL] $*" >&2
    exit 1
}

echo "[VERIFY] Building the x86_64 ISO through the shared build queue."
"$ROOT_DIR/tools/zq" build x64

iso="$ROOT_DIR/output-x64/ZonderqOS.iso"
[[ -s "$iso" ]] || fail "x86_64 build did not produce $iso"
echo "[VERIFY][OK] x86_64 ISO -> $iso"

echo "[VERIFY] Compiling the ARM64 target through the shared build queue."
"$ROOT_DIR/tools/zq" build compile-arm64
echo "[VERIFY][OK] ARM64 compile gate passed."
