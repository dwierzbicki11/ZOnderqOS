#!/usr/bin/env bash
# Single verification entry point for ZonderqOS.
#
#   ./verify.sh            pytest (host) + every C# Smoke and *.Tests project
#   ./verify.sh --offline  same, but the internet cases are SKIP (no network use)
#   ./verify.sh --online   force the internet cases even if the probe thinks we are offline
#   ./verify.sh --build    ... + stock Cosmos x64 ISO build (version pinned in ZonderqOS.csproj)
#   ./verify.sh --qemu     ... + QEMU boot tests (needs output-x64 ISO/ELF)
#   ./verify.sh --all      everything above
#   ./verify.sh --smoke NAME [NAME...]   only the named Smoke projects
#
# Internet cases: HttpClientSmoke and NetworkOtaSmoke reach the real internet. Without
# --online they run with --no-network when the probe (github.com:443) fails, and that part
# is reported as SKIP, never as PASS or FAIL. --offline forces the same behaviour.
#
# Exit code is non-zero if anything failed. Skipped items are listed with the
# reason; nothing skipped is ever reported as passed.
# Details, runtimes and what each test covers: docs/TESTING.md
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT"

# Smoke projects that do not compile against the current tree. Keep the reason
# next to the name and remove the entry when the project is fixed.
declare -A KNOWN_BROKEN=(
  [PerfRenderSmoke]="hand-written GUI stubs predate design system V3/V4"
  [TerminalPerfSmoke]="hand-written GUI stubs predate design system V3/V4"
)
# Host projects that must always be discovered (guards against a rename or a
# removed csproj silently dropping a regression gate).
REQUIRED_HOST=(WebEngineSmoke HttpClientSmoke InputScrollSmoke NetworkOtaSmoke)
# Smoke projects that have an internet case; they accept --no-network.
NET_TESTS=(HttpClientSmoke NetworkOtaSmoke)
# Host pytest files that boot QEMU; they run only with --qemu.
QEMU_PYTEST=(tests/test_beta_network_qemu.py tests/test_beta_sprint2_storage_qemu.py tests/test_arm64_qemu_boot.py)

RUN_BUILD=0; RUN_QEMU=0; ONLY_SMOKE=(); NET_MODE=auto
while [[ $# -gt 0 ]]; do
  case "$1" in
    --build) RUN_BUILD=1 ;;
    --qemu) RUN_QEMU=1 ;;
    --all) RUN_BUILD=1; RUN_QEMU=1 ;;
    --offline) NET_MODE=offline ;;
    --online) NET_MODE=online ;;
    --smoke) shift; while [[ $# -gt 0 && "$1" != --* ]]; do ONLY_SMOKE+=("$1"); shift; done; continue ;;
    -h|--help) sed -n '2,20p' "$0"; exit 0 ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

LOG_DIR="$(mktemp -d "${TMPDIR:-/tmp}/zonderq-verify-XXXXXX")"
declare -a RESULTS=()
FAILED=0; N_PASS=0; N_FAIL=0; N_SKIP=0
STEP_T0=$SECONDS
# record STATUS TEXT: one summary line; the time since the last step() is appended.
record() {
  local took=$((SECONDS - STEP_T0))
  RESULTS+=("$(printf '%-6s %-70s %5ss' "$1" "$2" "$took")")
  case "$1" in
    PASS) N_PASS=$((N_PASS+1)) ;;
    FAIL) N_FAIL=$((N_FAIL+1)); FAILED=1 ;;
    SKIP) N_SKIP=$((N_SKIP+1)) ;;
  esac
  return 0
}
step() { STEP_T0=$SECONDS; printf '\n[VERIFY] %s\n' "$*"; }

# Internet probe: DNS plus a TCP connect to github.com:443, both time-limited.
internet_up() {
  timeout 8 getent hosts github.com >/dev/null 2>&1 &&
    timeout 8 bash -c 'exec 3<>/dev/tcp/github.com/443' >/dev/null 2>&1
}
NET_UP=1
is_net_test() { local t; for t in "${NET_TESTS[@]}"; do [[ "$t" == "$1" ]] && return 0; done; return 1; }

# 1. Python host tests
if [[ ${#ONLY_SMOKE[@]} -eq 0 ]]; then
  step "pytest (host)"
  ignore=(); for f in "${QEMU_PYTEST[@]}"; do ignore+=(--ignore="$f"); done
  if python3 -m pytest -q -p no:cacheprovider "${ignore[@]}" tests > "$LOG_DIR/pytest.log" 2>&1; then
    record PASS "pytest: $(tail -1 "$LOG_DIR/pytest.log")"
  else
    record FAIL "pytest: $(tail -1 "$LOG_DIR/pytest.log") (log: $LOG_DIR/pytest.log)"
  fi
fi

# 2. C# Smoke projects
smokes=()
if [[ ${#ONLY_SMOKE[@]} -gt 0 ]]; then
  smokes=("${ONLY_SMOKE[@]}")
else
  for dir in tests/*Smoke tests/*.Tests; do [[ -d "$dir" ]] && smokes+=("$(basename "$dir")"); done
  for req in "${REQUIRED_HOST[@]}"; do
    [[ -f "tests/$req/$req.csproj" ]] || record FAIL "required host project missing: tests/$req/$req.csproj"
  done
fi

if [[ "$NET_MODE" == auto ]] && [[ " ${smokes[*]} " == *" HttpClientSmoke "* || " ${smokes[*]} " == *" NetworkOtaSmoke "* ]]; then
  if internet_up; then NET_MODE=online; else NET_MODE=offline; fi
fi
[[ "$NET_MODE" == auto ]] && NET_MODE=online
echo "[VERIFY] internet cases: $NET_MODE"

for name in "${smokes[@]}"; do
  proj="tests/$name/$name.csproj"
  if [[ "$name" == BootGuardPolicySmoke ]]; then
    # C test of the BootGuard slot policy (same command as p0-update-security.yml).
    step "smoke $name (C)"
    if cc -std=c11 -O2 -Wall -Wextra -Werror -pedantic -I tools/efi-bootguard \
         tools/efi-bootguard/boot_policy.c tests/BootGuardPolicySmoke/boot_policy_test.c \
         -o "$LOG_DIR/boot-policy-smoke" > "$LOG_DIR/$name.log" 2>&1 \
       && "$LOG_DIR/boot-policy-smoke" >> "$LOG_DIR/$name.log" 2>&1; then
      record PASS "smoke $name (C)"
    else
      record FAIL "smoke $name (log: $LOG_DIR/$name.log)"
    fi
    continue
  fi
  if [[ ! -f "$proj" ]]; then
    # Only build leftovers (bin/obj) without a project: nothing to run.
    if [[ -z "$(git ls-files "tests/$name")" ]]; then record SKIP "smoke $name: no project (untracked build leftovers only)"; continue; fi
    record FAIL "smoke $name: no $proj"; continue
  fi
  if [[ -n "${KNOWN_BROKEN[$name]:-}" && ${#ONLY_SMOKE[@]} -eq 0 ]]; then
    record SKIP "smoke $name: ${KNOWN_BROKEN[$name]}"; continue
  fi
  step "smoke $name"
  # Library projects are compile-only contracts (e.g. KeyboardApiSmoke): build them.
  args=()
  if is_net_test "$name" && [[ "$NET_MODE" == offline ]]; then args=(-- --no-network); fi
  if grep -q "<OutputType>Exe</OutputType>" "$proj"; then runner=(dotnet run --project "$proj" -c Release); else runner=(dotnet build "$proj" -c Release); fi
  if "${runner[@]}" "${args[@]}" > "$LOG_DIR/$name.log" 2>&1; then
    if [[ ${#args[@]} -gt 0 ]]; then
      record PASS "smoke $name (offline run: internet cases not executed)"
      record SKIP "smoke $name: internet cases (offline; run verify.sh --online with network)"
    else
      record PASS "smoke $name"
    fi
  else
    record FAIL "smoke $name (log: $LOG_DIR/$name.log)"
  fi
done

# 3. Release preflight (key + version metadata); never fails the run on a dirty tree.
if [[ ${#ONLY_SMOKE[@]} -eq 0 ]]; then
  step "release key"
  if [[ -f keys/zonderq-release-ed25519.pub ]]; then
    record PASS "release key present: keys/zonderq-release-ed25519.pub"
  else
    record SKIP "release key: keys/zonderq-release-ed25519.pub missing (run tools/release-keygen.sh); OTA stays fail-closed"
  fi
fi

# 4. x64 & ARM64 builds (serialized via tools/zq when present)
if [[ $RUN_BUILD -eq 1 ]]; then
  step "Cosmos x64 build"
  x64_cmd=(tools/build-cosmos-x64.sh)
  arm64_cmd=(tools/build-cosmos-arm64.sh)
  if [[ -x tools/zq ]]; then
    x64_cmd=(tools/zq build x64)
    arm64_cmd=(tools/zq build arm64)
  fi
  if "${x64_cmd[@]}" > "$LOG_DIR/build-x64.log" 2>&1; then
    record PASS "build x64: $(sha256sum output-x64/ZonderqOS.iso | cut -c1-16)… output-x64/ZonderqOS.iso"
  else
    record FAIL "build x64 (log: $LOG_DIR/build-x64.log)"
  fi
  step "Cosmos ARM64 build"
  if "${arm64_cmd[@]}" > "$LOG_DIR/build-arm64.log" 2>&1; then
    record PASS "build arm64: $(sha256sum output-arm64/ZonderqOS.iso | cut -c1-16)… output-arm64/ZonderqOS.iso"
  else
    record FAIL "build arm64 (log: $LOG_DIR/build-arm64.log)"
  fi
fi

# 5. QEMU
if [[ $RUN_QEMU -eq 1 ]]; then
  step "QEMU boot tests"
  if [[ ! -s output-x64/ZonderqOS.iso ]] || ! command -v qemu-system-x86_64 >/dev/null; then
    record FAIL "qemu: output-x64/ZonderqOS.iso or qemu-system-x86_64 missing"
  else
    if python3 -m pytest -q -p no:cacheprovider "${QEMU_PYTEST[@]}" > "$LOG_DIR/pytest-qemu.log" 2>&1; then
      record PASS "qemu pytest: $(tail -1 "$LOG_DIR/pytest-qemu.log")"
    else
      record FAIL "qemu pytest: $(tail -1 "$LOG_DIR/pytest-qemu.log") (log: $LOG_DIR/pytest-qemu.log)"
    fi
  fi
  record SKIP "qemu OTA A/B e2e: needs two test-key kernels, run tools/qemu-ota-ab-e2e.py"
fi

printf '\n========== ZonderqOS verify summary ==========\n'
printf '%s\n' "${RESULTS[@]}"
printf 'Totals: %d PASS, %d FAIL, %d SKIP (time column = seconds for the step)\n' "$N_PASS" "$N_FAIL" "$N_SKIP"
printf 'Logs: %s\n' "$LOG_DIR"
exit $FAILED
