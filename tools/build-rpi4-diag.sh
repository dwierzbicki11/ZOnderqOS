#!/usr/bin/env bash
# Raspberry Pi 4 DIAGNOSTIC ARM64 build (experimental, not a release).
# Same stock Cosmos 3.0.99 build as ARM64, plus ZonderqRpi4Serial=true so the
# kernel's serial log goes to the Pi 4 UART on GPIO 14/15 (see
# tools/rpi4-serial-patch). The ARM64 intermediate directory is wiped before
# and after, so the patched library copy can never leak into a normal build.
#
#   tools/build-rpi4-diag.sh [OUTPUT_DIR]     (default: output-rpi4-diag)
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT="${1:-$ROOT/output-rpi4-diag}"
OBJ="$ROOT/obj/Release/net10.0/linux-arm64"
cleanup() { rm -rf "$OBJ"; }
trap cleanup EXIT
cleanup
cd "$ROOT"
dotnet restore ZonderqOS.csproj -r linux-arm64 -p:CosmosArch=arm64 --force --no-cache --configfile NuGet.Config
dotnet publish ZonderqOS.csproj -c Release -r linux-arm64 -p:CosmosArch=arm64 \
  -p:ZonderqRpi4Serial=true \
  -p:ZonderqCosmosKeyboardApi=Input -p:ZonderqReadOnlyHardwareProbe=false \
  -p:ZonderqInputDiagnosticBoot=false -p:ZonderqRamRoot=false \
  -o "$OUT" --no-restore
[[ -s "$OUT/ZonderqOS.elf" ]] || { echo "[RPI4-DIAG][ERROR] no ELF produced" >&2; exit 1; }
echo "[RPI4-DIAG] $OUT/ZonderqOS.elf"
sha256sum "$OUT/ZonderqOS.elf"
