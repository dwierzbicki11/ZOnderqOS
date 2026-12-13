# Beta stabilization progress

- Branch: `stabilization/beta-audit`, based on audited commit `a578d1e9`. AI Team and beta-consolidation stay in their own worktrees. Audit logs backed up under `~/.local/state/zonderqos/beta-audit-a578d1e9/`.
- P0 complete: USB validation, identity check, exclusive write and dry run in `tools/flash-clean-to-usb.*`; signed HTTPS staging in `tools/zupdate-cloud-sync.*` and `tools/verify-release-bundle.py`. The flasher writes the selected complete ISO. OTA requires a configured release directory and an explicit `ZONDERQDATA` mount. Host regressions cover unsafe targets, tampered signatures, missing signatures, damaged payloads and interrupted downloads.
- P1 complete at component level: targeted storage QEMU passed in 45.42 s on the audit image after spacing QMP keys and polling the persisted completion marker. Updated the six affected Smoke projects, SMP, decoder ACL, RAM report and queue contracts. The full host run passed 665 tests and 300 subtests. HttpClientSmoke passed 266 checks. NetworkOtaSmoke passed HTTPS, Ed25519 and SHA-256 checks.
- P2 performance complete: PerfRenderSmoke and TerminalPerfSmoke passed with their existing assertions and limits. Both now run in `verify.sh`.
- Stock Cosmos 3.0.100 x64 and ARM64 publishes succeeded. ARM64 output is ELF64 AArch64 and the ISO includes BOOTAA64.EFI in the UEFI image. ARM64 runtime evidence is pending. Local emulator and firmware are under `/tmp/zonderq-beta-arm-deps/`.
- Full `./verify.sh --all` finished with 37 Smoke/Tests passed, both builds passed, and QEMU x64 6/6 in 369.81 s. ARM64 QEMU failed before starting the guest on an emulator module assertion. The A/B interruption did not reach staging within the initial deadline. Full console: `/tmp/zonderq-beta-verify-all.log`; stage logs: `/tmp/zonderq-verify-1tfEPw/`.
- At checkpoint: corrected A/B run was still active in command session 49764. Foreign-signature and corrupt-image rejection passed. Installation verified the slot B ELF against build 3124 and persisted ACTIVE_SLOT=B, FALLBACK_SLOT=A, PENDING_SLOT=B. The B reboot/health confirmation, rollback and power-loss cases had no final result yet. ARM64 launches with the virtio GPU failed in the local QEMU module loader, including the matching-module retry. The RAM framebuffer retry remains pending.
- OTA fixtures: two x64 kernels (3123/3124) built with ephemeral Ed25519 keys in a private detached checkout. Fixture location is recorded in `/tmp/zonderq-beta-targeted/ota-workdir`. The harness includes corrupt bundles and interrupted inactive-slot staging. The first run exposed obsolete seed state and Limine menu syntax; corrected both to exercise the strict BootGuard parser and slot macro on the next run.
- Beta decision: NO-GO. ARM64 runtime, A/B completion, physical hardware and long RAM soak are unverified.

## Resume

- Use branch `stabilization/beta-audit`. Last implementation commit at checkpoint is `821071e1`. The branch also contains this checkpoint. The original modified ISO and untracked user files remain outside all commits.
- Start by reading the live `/tmp/zonderq-beta-recheck/ota-ab.log` and running `tools/zq status`. VM result images and serial logs are in `/tmp/zonderq-beta-ota-iA9WAp/results-v2/`. If the existing run still holds the QEMU lock, let it finish. Logs through the checkpoint are backed up in `~/.local/state/zonderqos/beta-audit-a578d1e9/sprint/`.
- Once the build and QEMU queues are free, retry ARM64 using the fresh ISO and the built-in RAM framebuffer. Inspect timer, memory and driver initialization in the output.

```bash
tools/zq status
arm=/tmp/zonderq-beta-arm-deps/root
env PATH="$arm/usr/bin:$PATH" QEMU_MODULE_DIR="$arm/usr/lib/x86_64-linux-gnu/qemu" \
  tools/zq qemu python3 tools/test-arm64-boot.py \
  "$arm/usr/share/qemu-efi-aarch64/QEMU_EFI.fd" output-arm64/ZonderqOS.iso \
  > /tmp/zonderq-beta-recheck/qemu-arm64-ramfb.log 2>&1
```

- If A/B is incomplete after checking its live log, rerun only the missing scenario with the existing isolated test kernels. Use `--scenario interrupt`, `--scenario rollback`, or `--scenario all` as indicated by the logs. Start with `tools/zq status` and use a new results directory. A full `verify.sh --all` rerun is unnecessary for these focused checks.

```bash
ota=$(cat /tmp/zonderq-beta-targeted/ota-workdir)
tools/zq qemu python3 tools/qemu-ota-ab-e2e.py \
  --kernel-a "$ota/kernel-a.elf" --kernel-b "$ota/kernel-b.elf" \
  --build-a 3123 --build-b 3124 --private-key "$ota/test.key" \
  --foreign-private-key "$ota/foreign.key" --scenario interrupt \
  --keep "$(mktemp -d "$ota/results-resume-XXXXXX")"
```
