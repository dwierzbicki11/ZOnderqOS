#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ISO="${1:?usage: smoke-smp-3095-native-qemu.sh ISO LOG CPUS}"
LOG="${2:?missing serial log path}"
CPUS="${3:?missing expected CPU count}"

[[ "${ZQ_QEMU_LOCK_HELD:-}" == 1 ]] || {
  echo "[SMP3095-STAGE4][FAIL] run this test through zqemu." >&2
  exit 2
}
case "$CPUS" in
  1) TOPOLOGY=1 ;;
  2) TOPOLOGY=sockets=1,cores=1,threads=2 ;;
  4) TOPOLOGY=sockets=1,cores=2,threads=2 ;;
  8) TOPOLOGY=sockets=1,cores=4,threads=2 ;;
  12) TOPOLOGY=sockets=1,cores=6,threads=2 ;;
  16) TOPOLOGY=sockets=1,cores=8,threads=2 ;;
  32) TOPOLOGY=sockets=1,cores=16,threads=2 ;;
  *) echo "[SMP3095-STAGE4][FAIL] supported matrix counts: 1 2 4 8 12 16 32" >&2; exit 2 ;;
esac
[[ -s "$ISO" ]] || { echo "[SMP3095-STAGE4][FAIL] missing ISO: $ISO" >&2; exit 2; }
timeout_seconds="${SMP_QEMU_TIMEOUT_SECONDS:-300}"
[[ "$timeout_seconds" =~ ^[1-9][0-9]*$ ]] || {
  echo "[SMP3095-STAGE4][FAIL] SMP_QEMU_TIMEOUT_SECONDS must be a positive integer" >&2
  exit 2
}
command -v qemu-system-x86_64 >/dev/null || {
  echo "[SMP3095-STAGE4][FAIL] qemu-system-x86_64 not installed" >&2
  exit 2
}
mkdir -p "$(dirname "$LOG")"
: > "$LOG"

qemu-system-x86_64 \
  -machine q35,accel=tcg -cpu Nehalem -smp "$TOPOLOGY" -m 2048M \
  -boot d -cdrom "$ISO" -nic none -vga std \
  -display none -monitor none -serial "file:$LOG" \
  -no-reboot -no-shutdown 2>"$LOG.stderr" &
qemu_pid=$!
cleanup() {
  if kill -0 "$qemu_pid" 2>/dev/null; then
    kill "$qemu_pid" 2>/dev/null || true
  fi
  wait "$qemu_pid" 2>/dev/null || true
}
trap cleanup EXIT INT TERM

deadline=$((SECONDS + timeout_seconds))
while (( SECONDS < deadline )); do
  if ! kill -0 "$qemu_pid" 2>/dev/null; then
    tail -n 100 "$LOG.stderr" "$LOG" >&2 2>/dev/null || true
    echo "[SMP3095-STAGE4][FAIL] QEMU exited before native AP proof" >&2
    exit 1
  fi
  if grep -Eqi 'kernel panic|fatal:[[:space:]]*exception|triple.fault|page fault' "$LOG"; then
    tail -n 100 "$LOG" >&2
    echo "[SMP3095-STAGE4][FAIL] kernel exception in guest serial" >&2
    exit 1
  fi
  if grep -Fq '[SMP3095-STAGE4] cpus=' "$LOG" && grep -Fq '[Kernel] Calling Run()...' "$LOG"; then
    python3 "$ROOT/tests/verify_3095_native_smp.py" "$LOG" --cpus "$CPUS"
    sleep 5
    kill -0 "$qemu_pid" 2>/dev/null || {
      echo "[SMP3095-STAGE4][FAIL] guest exited during stability window" >&2
      exit 1
    }
    python3 "$ROOT/tests/verify_3095_native_smp.py" "$LOG" --cpus "$CPUS"
    echo "[SMP3095-STAGE4-QEMU] PASS cpus=$CPUS native APs parked; managed AP work OFF"
    exit 0
  fi
  sleep 1
done
tail -n 120 "$LOG" >&2 || true
tail -n 80 "$LOG.stderr" >&2 || true
echo "[SMP3095-STAGE4][FAIL] native AP proof timeout after ${timeout_seconds}s" >&2
exit 1
