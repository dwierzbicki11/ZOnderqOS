#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
dotnet restore ZonderqOS.csproj -m:1 -r linux-arm64 -p:CosmosArch=arm64 --configfile NuGet.Config
dotnet publish ZonderqOS.csproj -m:1 -c Release -r linux-arm64 -p:CosmosArch=arm64 \
  -p:ZonderqCosmosKeyboardApi=Input -p:ZonderqReadOnlyHardwareProbe=false \
  -p:ZonderqInputDiagnosticBoot=false -p:ZonderqRamRoot=false \
  --no-restore -o output-arm64 "$@"
test -s output-arm64/ZonderqOS.elf
test -s output-arm64/ZonderqOS.iso
readelf -h output-arm64/ZonderqOS.elf | grep -q AArch64
