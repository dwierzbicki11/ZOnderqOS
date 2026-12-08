#!/usr/bin/env bash
# Deterministic stock Cosmos 3.0.99 x64 build.
# Restore and publish must use the same single RID/architecture pair; restoring
# the multi-RID project without these globals can leave an ARM64 assets graph
# that contains no Cosmos.Kernel.Native.X64 assembly sources.
set -euo pipefail
# Extra arguments are passed to dotnet publish (e.g. -p:ZonderqRequireReleaseKey=true).

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/ZonderqOS.csproj"
OUTPUT="$ROOT/output-x64"
ASSETS="$ROOT/obj/project.assets.json"

fail() { printf '[COSMOS-3099-X64][ERROR] %s\n' "$*" >&2; exit 1; }

for executable in dotnet python3 nasm clang lld xorriso; do
  command -v "$executable" >/dev/null 2>&1 || fail "Missing required tool: $executable"
done

printf '[COSMOS-3099-X64] Restoring the single linux-x64 graph...\n'
dotnet restore "$PROJECT" \
  -r linux-x64 -p:CosmosArch=x64 \
  --force --no-cache --configfile "$ROOT/NuGet.Config"

python3 - "$ASSETS" <<'PY'
import json, pathlib, sys

path = pathlib.Path(sys.argv[1])
assets = json.loads(path.read_text())
expected = "Cosmos.Kernel.Native.X64/3.0.99"
wrong = "Cosmos.Kernel.Native.ARM64/3.0.99"
targets = assets.get("targets", {})
rid = targets.get("net10.0/linux-x64", {})
if expected not in rid:
    raise SystemExit("[COSMOS-3099-X64][ERROR] project.assets.json has no " + expected)
if wrong in rid:
    raise SystemExit("[COSMOS-3099-X64][ERROR] x64 assets graph contains ARM64 native sources")
sources = assets.get("project", {}).get("restore", {}).get("sources", {})
if set(sources) != {"https://api.nuget.org/v3/index.json"}:
    raise SystemExit("[COSMOS-3099-X64][ERROR] unexpected NuGet sources: " + repr(sorted(sources)))
print("[COSMOS-3099-X64] Assets graph: PASS (stock 3.0.99 Native.X64)")
PY

printf '[COSMOS-3099-X64] Publishing full GUI ISO...\n'
dotnet publish "$PROJECT" \
  -c Release -r linux-x64 -p:CosmosArch=x64 \
  -p:ZonderqCosmosKeyboardApi=Input \
  -p:ZonderqReadOnlyHardwareProbe=false \
  -p:ZonderqInputDiagnosticBoot=false \
  -p:ZonderqRamRoot=false \
  -o "$OUTPUT" --no-restore "$@"

[[ -s "$OUTPUT/ZonderqOS.iso" ]] || fail "Publish completed without ZonderqOS.iso"
[[ -s "$OUTPUT/ZonderqOS.elf" ]] || fail "Publish completed without ZonderqOS.elf"
printf '[COSMOS-3099-X64] ISO: %s\n' "$OUTPUT/ZonderqOS.iso"
sha256sum "$OUTPUT/ZonderqOS.iso"
