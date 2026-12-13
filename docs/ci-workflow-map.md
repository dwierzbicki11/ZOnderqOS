# CI workflow map and consolidation plan (2026-12-08)

Status: **map only, nothing deleted yet.** 37 workflows in `.github/workflows/`.
Remote branches today: `main`, `feat/storage-gen3`, `fix/alpha-integrity-account-sync`,
`fix/beta1-crash-safe-account-writes`, `fix/beta1-integrity-managed-writes`.

## Target layout

| Workflow | Trigger | Content |
|---|---|---|
| `verify.yml` | push to `main`; PR to `main` and `feat/**`; manual dispatch | `./verify.sh`: host pytest + every `tests/*Smoke` and `tests/*.Tests` project |
| `compile.yml` | PR to `main` and `feat/**`; manual dispatch | x64 + ARM64 `-t:Compile` (merges the 10 identical path-filtered compile gates) |
| `bootguard-efi.yml` | PR touching `tools/bootguard/**`, `source/Core/Updates/**` | BootGuard C policy tests + OVMF chainload |
| `qemu.yml` (to create) | nightly + `workflow_dispatch` | x64 ISO build on the pinned Cosmos version + `./verify.sh --qemu` |
| `release.yml` (later) | `workflow_dispatch` | `tools/release.sh --check` only; signing stays on the maintainer's machine |
| `passvault-security.yml` | PR touching security paths | kept: fast, focused security signal |

## Current workflows

### A. Smoke / unit gates — covered by `verify.yml`
After `verify.yml` is green on `main`, these become redundant:

| File | Runs | Note |
|---|---|---|
| `acl-hardening.yml` | ShadowFileTransactionSmoke | push trigger on deleted branch |
| `package-manager.yml` | PackageInstallerSmoke, PackageManifestSmoke | push trigger on deleted branch |
| `process-signals.yml` | ProcessSignalsSmoke, ServiceRuntimeSmoke | |
| `services.yml` | ServiceConfigSmoke, ServiceRuntimeSmoke | |
| `runfs.yml` | RunFs.Tests, TmpFs.Tests | push trigger on deleted branch |
| `gen3-audio-main-port.yml` | Gen3AudioMainSmoke | pinned to 3.0.97 |
| `gen3-network-main-port.yml` | Gen3NetworkMainSmoke | pinned to 3.0.97 |
| `keyboard-api-smoke.yml` | KeyboardApiSmoke | pinned to 3.0.95 |
| `sysbench-safety.yml` | two pytest files | push trigger on deleted branch |
| `alpha-i18n-full-inventory.yml` | `tools/audit-runtime-english.py` | keep the script; call it from `verify.sh` |
| `p0-update-security.yml` | UpdateEngineSmoke, GuiWindowInputSmoke, trust-gate pytest | |

### B. Identical x64+ARM64 compile gates — merge into `compile.yml`
`boot-session-health.yml`, `config-backup.yml`, `coreutils.yml`, `hardware-inspector.yml`,
`notification-hardening.yml`, `persistent-crash-report.yml`, `settings-reliability.yml`,
`shell-session.yml`, `system-doctor.yml`, `system-guardian.yml`.
All ten run the same restore + `-t:Compile` for both architectures, filtered by
different source paths; their push triggers point at feature branches that no
longer exist.

### C. QEMU / OVMF — pinned to Cosmos 3.0.95/3.0.97, migrate before removal
| File | Runs | Migration note |
|---|---|---|
| `gui-800-qemu.yml`, `gui-hd-qemu.yml` | `build-cosmos-3095-local.sh` + `tools/qmp-gui-*.py` | port the QMP scripts to `output-x64` from `build-cosmos-x64.sh` |
| `services-qemu.yml` | `smoke-services-qemu.sh` | same |
| `gui-responsive-3095.yml` | GUI Smokes on 3.0.95 | Smokes already in `verify.yml` |
| `alpha-usb-candidate.yml` | `cosmos build` 3.0.97 + GUI Smokes | superseded by `tools/release.sh` |
| `alpha-p0-release-gate.yml` | BootGuard OVMF + Smokes | keep BootGuard part in `bootguard-efi.yml` |
| `alpha1-release-gates.yml` | includes `qemu-ram-soak-60min.sh` | RAM soak is out of policy; drop that step |
| `cosmos-3095-migration.yml`, `cosmos-version-guard.yml` | 3.0.95 migration checks | replace with the assets-graph check already inside `build-cosmos-x64.sh` (it follows the version pinned in ZonderqOS.csproj) |
| `bootguard-efi.yml` | BootGuard C tests + OVMF | **keep** |

### D. Repository housekeeping
`archive-ported-branches.yml`, `branch-consolidation.yml` (pinned 3.0.94),
`branch-inventory.yml`, `prune-branch-archive.yml`, `prune-merged-cleanup.yml`.
They run on every push to `main` but only matter during branch clean-ups;
switch them to `workflow_dispatch` only.

## Order of work
1. [x] Add `verify.yml`; keep everything else running for one or two PRs.
2. [x] Add `compile.yml`; delete group B in a separate issue after the new gate is green on a few PRs.
3. Delete group A once `verify.yml` has covered the same projects on `main`.
4. Port group C QMP scripts to the current Cosmos inside `qemu.yml`; then delete the 3.0.95/3.0.97 files.
5. Group D: `workflow_dispatch` only.
Each step is its own PR so a lost check is visible in review.
