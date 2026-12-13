#!/usr/bin/env bash
# run-regression.sh - the one regression pack for ZonderqOS.
#
#   tools/run-regression.sh                  host pack only: ./verify.sh (pytest + every host test project)
#   tools/run-regression.sh --qemu           host pack, then the QEMU pack
#   tools/run-regression.sh --offline        no internet: internet cases and the QEMU page tour are SKIP
#   tools/run-regression.sh --out DIR        keep logs, reports and screenshots in DIR
#
# QEMU pack (every VM runs through the shared queue, `zq qemu`, see docs/BUILD-AND-QEMU-LOCKING.md):
#   1. browser tour on three pages, --nic rtl8139          (tools/qemu-web-browser-e2e.py)
#   2. browser stress, --stress 2: [WEB_GC] reason=close live_kb of the last window close must not be
#      more than 25 % above the first one                  (tools/qemu-web-browser-e2e.py --stress 2)
#   3. mouse wheel with the PS/2 pointer                   (tools/qemu-scroll-e2e.py --pointer ps2)
# Every step must exit 0, report kernel_exceptions == 0 and pass its own checks.
#
# This script never builds the kernel. It needs output-x64/ZonderqOS.iso (and the ELF it boots);
# build them first with `zbuild` (= `zq build x64`), which also queues behind other builds.
#
# Exit code: 0 when everything that ran passed, 1 on any FAIL, 2 on bad usage.
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT" || exit 2

RUN_QEMU=0; OFFLINE=0; OUT=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --qemu) RUN_QEMU=1 ;;
    --offline) OFFLINE=1 ;;
    --out) shift; OUT="${1:-}"; [[ -n "$OUT" ]] || { echo "--out needs a directory" >&2; exit 2; } ;;
    -h|--help) sed -n '2,20p' "$0"; exit 0 ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

[[ -n "$OUT" ]] || OUT="$(mktemp -d "${TMPDIR:-/tmp}/zonderq-regression-XXXXXX")"
mkdir -p "$OUT" || exit 2
SUMMARY=()
FAILED=0
row() {   # row STATUS NAME DETAIL
  SUMMARY+=("$(printf '%-6s %-34s %s' "$1" "$2" "$3")")
  [[ "$1" == FAIL ]] && FAILED=1
  return 0
}
step() { printf '\n[REGRESSION] %s\n' "$*"; }

# ---------------------------------------------------------------- host pack
step "host pack: verify.sh $([[ $OFFLINE -eq 1 ]] && echo --offline)"
HOST_ARGS=(); [[ $OFFLINE -eq 1 ]] && HOST_ARGS+=(--offline)
./verify.sh "${HOST_ARGS[@]}" > "$OUT/host-verify.log" 2>&1
HOST_RC=$?
# Copy the per-test lines of the summary into this report, so the table shows each test.
sed -n '/verify summary/,$p' "$OUT/host-verify.log" | grep -E '^(PASS|FAIL|SKIP) ' | while IFS= read -r line; do
  printf '  %s\n' "$line"
done
if [[ $HOST_RC -eq 0 ]]; then
  row PASS "host pack (verify.sh)" "all host projects passed or skipped; log $OUT/host-verify.log"
else
  row FAIL "host pack (verify.sh)" "exit $HOST_RC; log $OUT/host-verify.log"
fi

# ---------------------------------------------------------------- QEMU pack
if [[ $RUN_QEMU -eq 1 ]]; then
  step "QEMU pack"
  ISO="$ROOT/output-x64/ZonderqOS.iso"
  ELF="$ROOT/output-x64/ZonderqOS.elf"
  if [[ ! -s "$ISO" || ! -s "$ELF" ]]; then
    echo "[REGRESSION] missing $ISO or $ELF"
    echo "[REGRESSION] build the kernel first: zbuild   (= zq build x64; queued behind other builds)"
    row FAIL "QEMU pack" "no output-x64 ISO/ELF in this checkout (run zbuild)"
  else
    ZQ="$(command -v zq || true)"; [[ -n "$ZQ" ]] || ZQ="$ROOT/tools/zq"
    # Every VM goes through the queue: $ZQ qemu COMMAND...
    qemu_step() {   # qemu_step NAME LOGFILE COMMAND...
      local name="$1" log="$2"; shift 2
      echo "[REGRESSION] $name: queued via zq qemu ..."
      "$ZQ" qemu "$@" > "$log" 2>&1
      local rc=$?
      echo "[REGRESSION] $name: exit $rc (log $log)"
      return $rc
    }
    # Pulls the JSON report the e2e scripts print at the end of stdout.
    report_json() {   # report_json FILE -> JSON text on stdout
      python3 -I - "$1" <<'PY'
import json, re, sys
text = open(sys.argv[1], errors="ignore").read()
m = re.search(r"(?m)^\{", text)
if not m:
    sys.exit(1)
obj, _ = json.JSONDecoder().raw_decode(text[m.start():])
print(json.dumps(obj))
PY
    }
    json_get() {   # json_get JSON KEYPATH(python expr on d)
      python3 -I -c 'import json,sys; d=json.loads(sys.argv[1]); print(eval(sys.argv[2]))' "$1" "$2" 2>/dev/null
    }

    # 1. browser tour (needs the internet: example.com and Wikipedia)
    if [[ $OFFLINE -eq 1 ]]; then
      row SKIP "QEMU browser tour" "offline: pages need the internet (--offline)"
    else
      TOUR_OUT="$OUT/web-tour"; mkdir -p "$TOUR_OUT"
      qemu_step "browser tour" "$OUT/web-tour.stdout" \
        python3 tools/qemu-web-browser-e2e.py --nic rtl8139 --out "$TOUR_OUT" \
          --url http://example.com/ \
          --url https://en.m.wikipedia.org/wiki/Poland \
          --url https://pl.m.wikipedia.org/wiki/Polska
      rc=$?
      J="$(report_json "$OUT/web-tour.stdout")" || J=""
      if [[ -z "$J" ]]; then
        row FAIL "QEMU browser tour" "no JSON report (exit $rc, log $OUT/web-tour.stdout)"
      else
        kexc="$(json_get "$J" "d['kernel_exceptions']")"
        ipok="$(json_get "$J" "d['ip_configured']")"
        detail="exit $rc, kernel_exceptions=$kexc, ip_configured=$ipok, pages=3"
        if [[ $rc -eq 0 && "$kexc" == 0 && "$ipok" == True ]]; then row PASS "QEMU browser tour" "$detail"
        else row FAIL "QEMU browser tour" "$detail"; fi
      fi
    fi

    # 2. browser stress: live_kb after the last window close vs the first one
    STRESS_OUT="$OUT/web-stress"; mkdir -p "$STRESS_OUT"
    qemu_step "browser stress" "$OUT/web-stress.stdout" \
      python3 tools/qemu-web-browser-e2e.py --nic rtl8139 --stress 2 --out "$STRESS_OUT"
    rc=$?
    J="$(report_json "$OUT/web-stress.stdout")" || J=""
    if [[ -z "$J" ]]; then
      row FAIL "QEMU browser stress" "no JSON report (exit $rc, log $OUT/web-stress.stdout)"
    else
      kexc="$(json_get "$J" "d['kernel_exceptions']")"
      # [WEB_GC] reason=close lines from the serial log, in order (one per window close).
      closes="$(grep -o '\[WEB_GC\] reason=close pause_ms=[0-9]* live_kb=[0-9]*' "$STRESS_OUT/serial.log" 2>/dev/null \
                 | sed 's/.*live_kb=//')"
      n_close="$(printf '%s\n' "$closes" | grep -c . || true)"
      gc_check="$(python3 -I - "$n_close" "$closes" <<'PY'
import sys
n = int(sys.argv[1])
vals = [int(v) for v in sys.argv[2].split()] if sys.argv[2].strip() else []
if n < 2 or len(vals) < 2:
    print("FAIL closes=%d (need >= 2 window closes)" % len(vals)); sys.exit(0)
first, last = vals[0], vals[-1]
ratio = last / first if first else float("inf")
status = "PASS" if last * 100 <= first * 125 else "FAIL"
print("%s live_kb first_close=%d last_close=%d ratio=%.3f closes=%s" % (status, first, last, ratio, vals))
PY
)"
      detail="exit $rc, kernel_exceptions=$kexc, $gc_check"
      if [[ $rc -eq 0 && "$kexc" == 0 && "$gc_check" == PASS* ]]; then row PASS "QEMU browser stress" "$detail"
      else row FAIL "QEMU browser stress" "$detail"; fi
    fi

    # 3. mouse wheel with PS/2 pointer; "(expect >0)" labels must change, "(expect ~0)" must not
    SCROLL_OUT="$OUT/scroll-ps2"; mkdir -p "$SCROLL_OUT"
    qemu_step "scroll ps2" "$OUT/scroll-ps2.stdout" \
      python3 tools/qemu-scroll-e2e.py --pointer ps2 --out "$SCROLL_OUT"
    rc=$?
    J="$(report_json "$OUT/scroll-ps2.stdout")" || J=""
    if [[ -z "$J" ]]; then
      row FAIL "QEMU scroll ps2" "no JSON report (exit $rc, log $OUT/scroll-ps2.stdout)"
    else
      kexc="$(json_get "$J" "d['kernel_exceptions']")"
      diff_check="$(python3 -I -c '
import json, sys
d = json.loads(sys.argv[1])["diffs"]
if not d:
    print("FAIL no diffs recorded"); sys.exit(0)
bad = []
for label, ratio in d.items():
    if "(expect >0)" in label and not ratio > 0:
        bad.append(label)
    if "(expect ~0)" in label and not ratio <= 0.01:
        bad.append(label)
print(("FAIL wrong: " + "; ".join(bad)) if bad else "PASS %d comparisons" % len(d))
' "$J")"
      detail="exit $rc, kernel_exceptions=$kexc, $diff_check"
      if [[ $rc -eq 0 && "$kexc" == 0 && "$diff_check" == PASS* ]]; then row PASS "QEMU scroll ps2" "$detail"
      else row FAIL "QEMU scroll ps2" "$detail"; fi
    fi
  fi
fi

printf '\n========== ZonderqOS regression summary ==========\n'
printf '%s\n' "${SUMMARY[@]}"
printf 'Output: %s\n' "$OUT"
if [[ $FAILED -eq 0 ]]; then printf 'RESULT: PASS\n'; else printf 'RESULT: FAIL\n'; fi
exit $FAILED
