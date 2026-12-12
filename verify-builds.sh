#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT_DIR"

fail() {
    echo "[VERIFY][FAIL] $*" >&2
    exit 1
}

command -v zbuild >/dev/null 2>&1 || fail "Missing 'zbuild' in PATH."
command -v zq >/dev/null 2>&1 || fail "Missing 'zq' in PATH."

echo "[VERIFY] Building the x86_64 ISO through the shared build queue."
zbuild

iso="$ROOT_DIR/output-x64/ZonderqOS.iso"
[[ -s "$iso" ]] || fail "x86_64 build did not produce $iso"
echo "[VERIFY][OK] x86_64 ISO -> $iso"

echo "[VERIFY] Compiling the ARM64 target through the shared build queue."
zq build compile-arm64
echo "[VERIFY][OK] ARM64 compile gate passed."
