#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ISO="${1:-$ROOT/output-3095/ZonderqOS-3095-smp-stage4-probe.iso}"
if [[ $# -gt 0 ]]; then
  shift
fi
CPUS=("$@")
if [[ ${#CPUS[@]} -eq 0 ]]; then
  CPUS=(1 2 4 8 12 16 32)
fi
[[ -s "$ISO" ]] || {
  echo "[SMP3095-STAGE4-MATRIX][FAIL] missing ISO: $ISO" >&2
  exit 2
}
command -v zqemu >/dev/null || {
  echo "[SMP3095-STAGE4-MATRIX][FAIL] zqemu is required for every VM run" >&2
  exit 2
}

LOG_DIR="$ROOT/output-3095/native-stage4-qemu"
mkdir -p "$LOG_DIR"
cd "$ROOT"
for cpus in "${CPUS[@]}"; do
  case "$cpus" in
    1|2|4|8|12|16|32) ;;
    *) echo "[SMP3095-STAGE4-MATRIX][FAIL] unsupported CPU count: $cpus" >&2; exit 2 ;;
  esac
  log="$LOG_DIR/${cpus}cpu.log"
  echo "[SMP3095-STAGE4-MATRIX] starting cpus=$cpus"
  zqemu bash "$ROOT/tools/smoke-smp-3095-native-qemu.sh" "$ISO" "$log" "$cpus"
done
echo "[SMP3095-STAGE4-MATRIX] PASS completed: ${CPUS[*]}"
