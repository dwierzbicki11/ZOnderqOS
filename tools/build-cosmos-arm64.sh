#!/usr/bin/env bash
# Deterministic stock Cosmos ARM64 build. The Cosmos version is the one
# ZonderqOS.csproj pins (Sdk="Cosmos.Sdk/<version>"); the restore must resolve
# exactly that Cosmos.Kernel.Native.ARM64 version.
# Restore and publish must use the same single RID/architecture pair; restoring
# the multi-RID project without these globals can leave an x64 assets graph
# that contains no Cosmos.Kernel.Native.ARM64 assembly sources.
set -euo pipefail
# Extra arguments are passed to dotnet publish (e.g. -p:ZonderqRequireReleaseKey=true).

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
PROJECT="$ROOT/ZonderqOS.csproj"
OUTPUT="$ROOT/output-arm64"
ASSETS="$ROOT/obj/project.assets.json"
COSMOS_VERSION="$(sed -n 's/.*Sdk="Cosmos\.Sdk\/\([0-9.]*\)".*/\1/p' "$PROJECT" | head -1)"
[[ -n "$COSMOS_VERSION" ]] || { echo "[COSMOS-ARM64][ERROR] no Cosmos.Sdk version in $PROJECT" >&2; exit 1; }

fail() { printf '[COSMOS-ARM64][ERROR] %s\n' "$*" >&2; exit 1; }

for executable in dotnet python3 xorriso; do
  command -v "$executable" >/dev/null 2>&1 || fail "Missing required tool: $executable"
done

printf '[COSMOS-ARM64] Restoring the single linux-arm64 graph...\n'
dotnet restore "$PROJECT" -m:1 \
  -r linux-arm64 -p:CosmosArch=arm64 \
  --force --no-cache --configfile "$ROOT/NuGet.Config"

python3 - "$ASSETS" "$COSMOS_VERSION" <<'PY'
import json, pathlib, sys

path = pathlib.Path(sys.argv[1])
assets = json.loads(path.read_text())
expected = "Cosmos.Kernel.Native.ARM64/" + sys.argv[2]
wrong = "Cosmos.Kernel.Native.X64/" + sys.argv[2]
targets = assets.get("targets", {})
rid = targets.get("net10.0/linux-arm64", {})
if expected not in rid:
    raise SystemExit("[COSMOS-ARM64][ERROR] project.assets.json has no " + expected)
if wrong in rid:
    raise SystemExit("[COSMOS-ARM64][ERROR] ARM64 assets graph contains x64 native sources")
sources = assets.get("project", {}).get("restore", {}).get("sources", {})
if set(sources) != {"https://api.nuget.org/v3/index.json"}:
    raise SystemExit("[COSMOS-ARM64][ERROR] unexpected NuGet sources: " + repr(sorted(sources)))
print("[COSMOS-ARM64] Assets graph: PASS (stock " + sys.argv[2] + " Native.ARM64)")
PY

printf '[COSMOS-ARM64] Publishing full ARM64 GUI ISO & ELF...\n'
dotnet publish "$PROJECT" -m:1 \
  -c Release -r linux-arm64 -p:CosmosArch=arm64 \
  -p:ZonderqCosmosKeyboardApi=Input \
  -p:ZonderqReadOnlyHardwareProbe=false \
  -p:ZonderqInputDiagnosticBoot=false \
  -p:ZonderqRamRoot=false \
  -o "$OUTPUT" --no-restore "$@"

[[ -s "$OUTPUT/ZonderqOS.iso" ]] || fail "Publish completed without ZonderqOS.iso"
[[ -s "$OUTPUT/ZonderqOS.elf" ]] || fail "Publish completed without ZonderqOS.elf"

python3 - "$OUTPUT/ZonderqOS.elf" <<'PY'
import struct, sys
data = open(sys.argv[1], "rb").read(24)
if len(data) < 20 or data[:4] != b"\x7fELF" or data[4] != 2:
    raise SystemExit("[COSMOS-ARM64][ERROR] ZonderqOS.elf is not a valid ELF64 binary")
e_machine = struct.unpack_from("<H", data, 18)[0]
if e_machine != 183:
    raise SystemExit(f"[COSMOS-ARM64][ERROR] unexpected ELF e_machine={e_machine}, expected 183 (EM_AARCH64)")
print("[COSMOS-ARM64] ELF header: PASS (ELF64 EM_AARCH64)")
PY

printf '[COSMOS-ARM64] ISO: %s\n' "$OUTPUT/ZonderqOS.iso"
sha256sum "$OUTPUT/ZonderqOS.iso" "$OUTPUT/ZonderqOS.elf"
