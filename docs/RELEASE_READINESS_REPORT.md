# ZonderqOS Release Readiness Report

Assessment date: 2026-12-12; primary baseline: `origin/main` at `c77ab13a` (Cosmos SDK 3.0.99); stabilization branch: `feat/copilot-release-stabilization`.

## Assessment

**Not ready for a public release.** The x64 ISO build and ARM64 compile gate now pass on this branch. Full QEMU boot/A/B update and rollback, long-duration memory, successful browser navigation, and physical-device validation remain incomplete. No memory comparison was measured.

The original checkout was on `feat/web-browser` and contained untracked user files. Those files were left untouched. Browser security findings apply to that separate, unmerged feature, not to the primary `origin/main` baseline; its corrective change is committed separately on `fix/copilot-web-form-security`.

Both branches have been pushed. No pull requests have been opened yet: the available GitHub integration is read-only and the `gh` CLI is unavailable. The push output supplied PR-creation links.

## Confirmed findings and fixes

| Finding | Status | Change |
|---|---|---|
| Recovery mode retried immediately when `Console.ReadLine()` returned `null`, permitting a busy loop on EOF. | Fixed | Added a 100 ms delay before retrying in `source/Core/RecoveryMode.cs`. |
| One application throwing from `Close()` aborted `ApplicationManager.CloseAll()`, preventing cleanup of the remaining session applications. | Fixed | Continue closing the remaining applications and emit a cleanup warning in `source/GUI/Application/ApplicationManager.cs`; added a focused regression contract. |
| `verify-builds.sh` deleted shared intermediate/output directories and called `cosmos build` directly, bypassing the machine's build queue. It also claimed an ARM64 ISO despite the current checkout having no full ARM64 image builder. | Fixed | Route x64 image and ARM64 compile checks through `tools/zq`; preserve intermediates; report the ARM64 action as a compile gate. The queue now resolves the checked-in Cosmos 3.0.99 x64 builder. |
| The 60-minute RAM soak helper built and started QEMU outside the shared queues, and generated Polish diagnostics/report headings. | Fixed in tooling | Build and QEMU phases now use separate `zq` lock invocations; messages and generated report headings are English. The 60-minute test itself was not run. |
| DHCP packet draining allocated a 4-byte `stackalloc` buffer inside its receive loop, triggering analyzer CA2014. | Fixed | Reuse one stack buffer per `DrainUdpPackets` call; the subsequent x64 and ARM64 builds no longer report CA2014. |
| The QEMU boot smoke test defaulted to stale 3.0.95/Debug artifacts and printed failures without returning a failing exit code. | Fixed in test tooling | Default to current `output-x64` artifacts, translate the generated boot menu entry to English, and return nonzero when a boot criterion is missing. |
| A USB preparation notice contained Polish text. | Fixed | Changed the user-facing notice to English. |
| Browser password forms could put credentials in a GET URL or submit them over plaintext HTTP. | Fixed on separate branch | `fix/copilot-web-form-security` (`3c393fee`) rejects password-bearing GET forms and HTTP password submissions at both the browser and fetcher boundaries. HTTPS password requests disable insecure HTTP, including redirects. This fix must be reviewed and merged into the browser feature before that feature is released. |

## Changed files

Primary branch:

- `source/Core/RecoveryMode.cs`
- `source/GUI/Application/ApplicationManager.cs`
- `source/System/Networking/ZonderqDhcpClient.cs`
- `tests/test_gui_memory_lifecycle.py`
- `tests/test_build_queue_contract.py`
- `verify-builds.sh`
- `tools/zq`
- `tools/qemu-ram-soak-60min.sh`
- `tools/prepare-zonderq-usb.sh`
- `tools/prune-branch-archive.sh`
- `tools/test-qemu-boot.sh`
- `docs/BUILD-AND-QEMU-LOCKING.md`
- `docs/RELEASE_READINESS_REPORT.md`

Separate browser-security branch:

- `source/Web/WebForms.cs`
- `source/Web/WebFetcher.cs`
- `source/GUI/Application/WebBrowserApp.cs`
- `tools/qemu-web-browser-e2e.py`
- `tests/WebEngineSmoke/Program.cs`
- `tests/test_web_form_security.py`

## Validation performed

| Check | Result |
|---|---|
| Targeted Python contracts: GUI lifecycle, fault isolation, build queue, stabilization, A/B update contracts, and release signing | **32 passed** |
| `bash -n` on changed shell scripts | **Passed** |
| `git diff --check` | **Passed** |
| `tools/audit-runtime-english.py` | Reviewed 339 tracked runtime files; **0 runtime-message candidates**. Remaining candidates are 11 strings in the checked-in legacy `output-3095` v1.0.2/Build 3120 package and a Polish-font glyph table false positive. The old generated package was not edited in place; regenerate it through the release pipeline if it is still distributed. |
| Host C# smoke projects: `Gen3AudioMainSmoke`, `TmpFs.Tests`, `RunFs.Tests`, `ProcessSignalsSmoke` | **Passed**. `Gen3AudioMainSmoke` emitted existing nullable-reference compiler warnings in `source/Core/AudioPcmMixer.cs`. |
| Browser host suite `WebEngineSmoke` on the browser-security branch | **PASS (279 checks)** |
| Browser security Python contract on the browser-security branch | **1 passed** |
| x64 ISO build via `zbuild` on the browser-security branch | **Passed**; produced a 31 MiB ISO and 27 MiB ELF. ISO SHA-256: `298c96fd4e846af1ca8ef1684186bc24c6993c1aa8dc1b7787a87d80b75fff0e`. |
| QEMU network-manager GUI test on the browser branch | **1 passed in 50.08 s** (`test_beta_network_qemu.py::test_gui_network_manager_launch`, 1 GiB guest). |
| Browser QEMU tour at 800×600 | **Not passed**. The earlier attempt captured the login screen rather than demonstrating browser navigation and raised `SameFileError` while copying its default serial log onto itself. That same-file bug is fixed; the tour has not been rerun, so no successful browser navigation is claimed. |
| Primary-branch x64 build and ARM64 compile gate after the DHCP fix | **Passed** via `./verify-builds.sh`. ISO SHA-256: `a484c6144ee0333c65560fdc84abf10903c1a033c6dc22f0e70f8e46f5925d73`. The build still reports nullable and unused/uninitialized-field warnings; analyzer CA2014 is absent after the fix. |
| Updated QEMU boot smoke script | **Syntax check passed; QEMU run deferred**. At the latest resource check only about 647 MiB was available, load average was about 15, and another worktree held the build queue. |
| Browser QEMU harness after its same-file fix | `py_compile`, `--help`, and `git diff --check` passed; runtime navigation remains unverified. |
| GitHub Actions for the two pushed branches | **No runs observed** at the time checked. |
| QEMU A/B update/rollback, long-duration RAM soak, full GUI/browser stress, physical hardware | **Not run in this task**. |

The 148 MiB startup-RAM figure is the user's supplied baseline, not a measurement made during this work. No forced-GC workaround or performance claim was added.

## Unresolved risks and framework limits

- The primary baseline uses stock Cosmos SDK 3.0.99; the browser-security build was tested against the separate browser branch's SDK baseline. No SDK migration or claim of compatibility across the two baselines is made here.
- `tools/zq list` reports no full ARM64 image script in the primary checkout. `zq build compile-arm64` is a compile gate, not a bootable ARM64 image or runtime test.
- BootGuard/slot recovery checks do not establish firmware-verified cryptographic boot of BootGuard, Limine, and the kernel. A/B protects recovery from failed updates; it is not a secure-boot guarantee.
- FAT32 data is not shown to be encrypted at rest. Account and ACL checks are OS-level; offline media modification is outside those controls. Full process isolation has not been demonstrated.
- A failing application is removed from the manager's session list and other applications continue closing, but the kernel cannot guarantee release of resources owned by an app whose own cleanup threw.
- GitHub PR #226 (`fix(security): keep IntegrityGuard baseline in step with managed writes`) remains open against `main`; its GitHub status was pending with no reported status checks during this review. Resolve and verify it before release.
- The legacy `output-3095` package contains Polish release text and an old manifest. It was left intact rather than editing a generated package without regenerating and validating the release artifact.

## Release blockers

1. Obtain successful bounded QEMU boot and browser-navigation runs, then execute A/B update/rollback and memory/resource lifecycle scenarios.
2. Review and merge the separate browser-security fix before releasing the browser feature.
3. Resolve and verify open security PR #226 and perform the required physical-device checks before declaring release readiness.

**Readiness decision: BLOCKED — x64 and ARM64 compile gates pass, but QEMU runtime, A/B rollback, memory-soak, browser-navigation, and hardware evidence remains insufficient for a public release.**
