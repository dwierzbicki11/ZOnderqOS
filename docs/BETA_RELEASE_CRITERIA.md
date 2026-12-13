# ZonderqOS Beta release criteria

Status: **BLOCKED**. This document defines the evidence required to call a
commit a Beta candidate. It does not authorize tagging, signing, publishing,
or merging.

## Baseline

- The candidate must use the stock Cosmos Kernel Gen3 version pinned in
  `ZonderqOS.csproj` (`3.0.100` at the time of this audit).
- The candidate commit and every test artifact must be recorded. Evidence from
  another branch, commit, Cosmos version, or a generated legacy output is not
  transferable.
- UI and runtime messages must be English. Generated artifacts must be audited
  again; auditing source files alone is insufficient.
- A skipped, timed-out, or not-run check is not a pass.

## Required gates

| Gate | Required evidence | Beta blocking |
|---|---|---|
| Host verification | `./verify.sh` exits 0; the summary contains no `FAIL`. Every `SKIP` is reviewed and accepted in the candidate record. | Yes |
| x64 release build | A clean-tree x64 ISO/ELF build using the pinned SDK and the shared build queue; commit stamp and SHA-256 recorded. | Yes |
| ARM64 | The supported ARM64 compile gate passes. It must be labelled compile-only until a bootable image has been tested. | Yes |
| Boot | Bounded QEMU boot reaches the expected GUI on the candidate artifact and fails nonzero when the criterion is absent. | Yes |
| Installer and storage | QEMU/OVMF dual-boot, installer safety, protected-volume, read-only media, disk-full, and interrupted-copy scenarios pass. | Yes |
| Updates | Signed OTA install, A/B boot selection, failed-update rollback, signature rejection, wrong-key rejection, and HTTPS trust failure pass. | Yes |
| Security | Account/integrity contracts, BootGuard policy tests, and browser credential-transport contracts pass. No unresolved P0/P1 security issue is accepted. | Yes |
| RAM stability | A documented long-duration soak completes without panic, unbounded growth, or resource exhaustion; start/end/peak RAM and duration are recorded. | Yes |
| Language | `tools/audit-runtime-english.py` passes on source and the candidate artifact contains no known Polish runtime/release messages. | Yes |
| Physical hardware | Installer/boot, keyboard/mouse/display, storage and supported networking are checked on the declared reference hardware. Unsupported devices are documented honestly. | Yes |
| Release preflight | Maintainer runs `tools/release.sh --check` locally on a clean candidate. CI must not receive or inspect the private signing key. | Yes |

## Candidate record

The release reviewer must record:

1. full commit ID, Cosmos version, version/build number, and UTC test date;
2. exact commands and exit codes;
3. ISO/ELF SHA-256 values and the artifact retention location;
4. QEMU machine, firmware, CPU count, and guest RAM configuration;
5. RAM soak duration plus start, peak, and end measurements;
6. physical device model and the tested/unsupported hardware matrix;
7. every skip, warning, known issue, and explicit risk acceptance;
8. independent reviewer decision: `GO` or `NO-GO`.

## Current blockers

The repository evidence available during this audit does not establish a Beta
release. In particular, successful candidate-specific QEMU A/B rollback,
long-duration RAM measurements, browser navigation, and physical-device runs
are not recorded. `docs/beta-readiness.md` is historical sprint evidence and
still references Cosmos 3.0.99; it must not be used as the current release
decision. `docs/RELEASE_READINESS_REPORT.md` also concludes that release is
blocked.

## CI scope and trust boundary

`.github/workflows/beta-release-contracts.yml` checks only repository contracts
that are safe on a hosted runner. Heavy builds, QEMU, RAM soak, physical tests,
signing, tagging, merging, and publishing remain explicit manual gates. The
workflow has read-only repository permissions, no secrets, and no release or
artifact-upload step.
