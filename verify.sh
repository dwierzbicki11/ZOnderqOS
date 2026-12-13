#!/usr/bin/env bash
# Single verification entry point for ZonderqOS.
#
#   ./verify.sh            pytest (host) + every C# Smoke and *.Tests project
#   ./verify.sh --build    ... + stock Cosmos x64 and ARM64 ISO builds
#   ./verify.sh --qemu     ... + QEMU boot tests (needs output-x64 ISO/ELF)
#   ./verify.sh --all      all builds and QEMU checks, including ARM64 and OTA A/B
#   ./verify.sh --smoke NAME [NAME...]   only the named Smoke projects
#
# Exit code is non-zero for failure or missing required coverage.
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT"

# Host pytest files that boot QEMU; they run only with --qemu.
QEMU_PYTEST=(tests/test_beta_network_qemu.py tests/test_beta_sprint2_storage_qemu.py tests/test_disk_doctor_qemu.py)

RUN_BUILD=0; RUN_QEMU=0; ONLY_SMOKE=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --build) RUN_BUILD=1 ;;
    --qemu) RUN_QEMU=1 ;;
    --all) RUN_BUILD=1; RUN_QEMU=1 ;;
    --smoke) shift; while [[ $# -gt 0 && "$1" != --* ]]; do ONLY_SMOKE+=("$1"); shift; done; continue ;;
    -h|--help) sed -n '2,12p' "$0"; exit 0 ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

if (( ${#ONLY_SMOKE[@]} && (RUN_BUILD || RUN_QEMU) )); then
  echo "--smoke cannot be combined with --build, --qemu or --all." >&2
  exit 2
fi
LOG_DIR="$(mktemp -d "${TMPDIR:-/tmp}/zonderq-verify-XXXXXX")" || exit 2
declare -a RESULTS=()
FAILED=0
record() { RESULTS+=("$(printf '%-6s %s' "$1" "$2")"); [[ "$1" == FAIL || "$1" == BLOCKED ]] && FAILED=1; return 0; }
step() { printf '\n[VERIFY] %s\n' "$*"; }

wait_for_build_queue() {
  flock -w "${ZQ_BUILD_TIMEOUT:-3600}" "${ZQ_BUILD_LOCK:-/tmp/zonderq-build.lock}" true
}

# 1. Python host tests
if [[ ${#ONLY_SMOKE[@]} -eq 0 ]]; then
  step "pytest (host)"
  ignore=(); for f in "${QEMU_PYTEST[@]}"; do ignore+=(--ignore="$f"); done
  if python3 -m pytest -q -p no:cacheprovider "${ignore[@]}" tests > "$LOG_DIR/pytest.log" 2>&1; then
    if (( RUN_BUILD && RUN_QEMU )) && tail -1 "$LOG_DIR/pytest.log" | grep -Eq '[1-9][0-9]* (skipped|xfailed)'; then
      record BLOCKED "pytest: required coverage skipped (log: $LOG_DIR/pytest.log)"
    else
      record PASS "pytest: $(tail -1 "$LOG_DIR/pytest.log")"
    fi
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
fi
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
    if [[ ${#ONLY_SMOKE[@]} -eq 0 && -z "$(git ls-files "tests/$name")" ]]; then record SKIP "smoke $name: no project (untracked build leftovers only)"; continue; fi
    record FAIL "smoke $name: no $proj"; continue
  fi
  step "smoke $name"
  # Library projects are compile-only contracts (e.g. KeyboardApiSmoke).
  if {
    tools/zq build -- dotnet build "$proj" -c Release -m:1 &&
      { ! grep -q "<OutputType>Exe</OutputType>" "$proj" ||
        dotnet run --no-build --project "$proj" -c Release; }
  } > "$LOG_DIR/$name.log" 2>&1; then
    record PASS "smoke $name"
  else
    record FAIL "smoke $name (log: $LOG_DIR/$name.log)"
  fi
done

# 3. Release preflight (key + version metadata); never fails the run on a dirty tree.
if [[ ${#ONLY_SMOKE[@]} -eq 0 ]]; then
  if [[ -f keys/zonderq-release-ed25519.pub ]]; then
    record PASS "release key present: keys/zonderq-release-ed25519.pub"
  else
    if (( RUN_BUILD && RUN_QEMU )); then
      record BLOCKED "release verification: production public key missing"
    else
      record SKIP "release key: public key missing"
    fi
  fi
fi

# 4. x64 build
if [[ $RUN_BUILD -eq 1 ]]; then
  step "Cosmos x64 build"
  tools/zq status
  X64_BUILT=0
  if tools/zq build x64 > "$LOG_DIR/build-x64.log" 2>&1; then
    X64_BUILT=1
    record PASS "build x64: $(sha256sum output-x64/ZonderqOS.iso | cut -c1-16)… output-x64/ZonderqOS.iso"
  else
    record FAIL "build x64 (log: $LOG_DIR/build-x64.log)"
  fi
  ARM64_BUILT=0
  step "Cosmos ARM64 build"
  tools/zq status
  if tools/zq build arm64 > "$LOG_DIR/build-arm64.log" 2>&1; then
    ARM64_BUILT=1
    record PASS "build arm64"
  else
    record FAIL "build arm64 (log: $LOG_DIR/build-arm64.log)"
  fi
fi

# 5. QEMU
if [[ $RUN_QEMU -eq 1 ]]; then
  if (( RUN_BUILD && ! X64_BUILT )); then
    record BLOCKED "qemu x64: fresh x64 build failed"
  elif [[ ! -s output-x64/ZonderqOS.iso ]] || ! command -v qemu-system-x86_64 >/dev/null; then
    record BLOCKED "qemu: output-x64/ZonderqOS.iso or qemu-system-x86_64 missing"
  elif ! wait_for_build_queue; then
    record BLOCKED "qemu x64: shared build queue is still busy"
  else
    step "QEMU boot tests"
    tools/zq status
    if tools/zq qemu python3 -m pytest -q -p no:cacheprovider "${QEMU_PYTEST[@]}" > "$LOG_DIR/pytest-qemu.log" 2>&1; then
      if (( RUN_BUILD )) && tail -1 "$LOG_DIR/pytest-qemu.log" | grep -Eq '[1-9][0-9]* (skipped|xfailed)'; then
        record BLOCKED "qemu pytest: required coverage skipped (log: $LOG_DIR/pytest-qemu.log)"
      else
        record PASS "qemu pytest: $(tail -1 "$LOG_DIR/pytest-qemu.log")"
      fi
    else
      record FAIL "qemu pytest: $(tail -1 "$LOG_DIR/pytest-qemu.log") (log: $LOG_DIR/pytest-qemu.log)"
    fi
  fi
  if (( RUN_BUILD )); then
    if (( ! ARM64_BUILT )) || ! command -v qemu-system-aarch64 >/dev/null || [[ ! -r "${ZONDERQ_ARM64_FIRMWARE:-}" ]]; then
      record BLOCKED "qemu ARM64: requires fresh image, qemu-system-aarch64 and ZONDERQ_ARM64_FIRMWARE"
    elif ! wait_for_build_queue; then
      record BLOCKED "qemu ARM64: shared build queue is still busy"
    elif tools/zq qemu python3 tools/test-arm64-boot.py "$ZONDERQ_ARM64_FIRMWARE" output-arm64/ZonderqOS.iso > "$LOG_DIR/qemu-arm64.log" 2>&1; then
      record PASS "qemu ARM64 kernel startup"
    else
      record FAIL "qemu ARM64 (log: $LOG_DIR/qemu-arm64.log)"
    fi
    if [[ -n "${ZONDERQ_OTA_TEST_INPUTS:-}" && -r "$ZONDERQ_OTA_TEST_INPUTS" ]]; then
      if ! wait_for_build_queue; then
        record BLOCKED "qemu OTA A/B: shared build queue is still busy"
      else
        mapfile -t ota_args < "$ZONDERQ_OTA_TEST_INPUTS"
        if tools/zq qemu python3 tools/qemu-ota-ab-e2e.py "${ota_args[@]}" --scenario all > "$LOG_DIR/ota-ab.log" 2>&1; then
          record PASS "qemu OTA A/B"
        else
          record FAIL "qemu OTA A/B (log: $LOG_DIR/ota-ab.log)"
        fi
      fi
    else
      record BLOCKED "qemu OTA A/B: provide test images and keys in ZONDERQ_OTA_TEST_INPUTS (one argument per line)"
    fi
  else
    record SKIP "ARM64 and OTA A/B require --all"
  fi
fi

printf '\n========== ZonderqOS verify summary ==========\n'
printf '%s\n' "${RESULTS[@]}"
printf 'Logs: %s\n' "$LOG_DIR"
exit $FAILED
