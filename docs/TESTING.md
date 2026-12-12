# Testing ZonderqOS

One regression pack covers the whole system:

```
./verify.sh                    host pack: pytest + every host test project (no QEMU, no kernel build)
./verify.sh --offline          same, internet cases reported as SKIP
tools/run-regression.sh        host pack, same as verify.sh, with the report wrapper
tools/run-regression.sh --qemu host pack, then the QEMU pack (needs a kernel build: zbuild)
tools/run-regression.sh --offline --qemu   QEMU pack without the internet page tour
```

Exit code is non-zero when anything FAILs. A test that cannot run (no network, no ISO, a known
broken project) is reported as SKIP with the reason; SKIP is never counted as PASS.

## Host pack (`verify.sh`)

No kernel build and no QEMU. Each step prints one line: `PASS`, `FAIL` or `SKIP`, with its time in seconds.

| Test | What it covers | Time (this laptop, 2026-12-12) | Needs |
|---|---|---|---|
| pytest `tests/test_*.py` (93 files, QEMU files excluded) | Source and release contracts (GUI, storage, update, security, release pipeline). Reads source text and runs the host-side checks. | ~100 s | Python 3, pytest |
| `BootGuardPolicySmoke` (C) | BootGuard slot policy, compiled with `cc -Werror` | < 1 s | cc |
| `WebEngineSmoke` | Web engine: HTML, CSS, layout, flex/grid, images, cookies, WebP/PNG decoding | ~8 s | .NET 10 SDK |
| `HttpClientSmoke` | HTTP client: local loopback server (redirects, chunked, cookies, idle pool) and one internet case (Wikipedia pages) | ~60 s (online), ~60 s (offline; the internet part is skipped) | .NET; internet for the last case |
| `InputScrollSmoke` | USB HID wheel parser and the scroll pipeline | ~8 s | .NET |
| `NetworkOtaSmoke` | URL parser and redirect downgrade rules, hostname matching, embedded trust store, HTTPS OTA over local TLS with Ed25519 and SHA-256, live TLS handshake to github.com | ~12 s (online); the github.com check is SKIP offline | .NET; internet for the live check |
| `UpdateEngineSmoke` | A/B boot slots, failover, OTA client, manifest, release key | ~5 s | .NET |
| `SecurityAuditSmoke` | Users, passwords, permissions, shadow file transactions, BootSlot ELF checks | ~35 s | .NET |
| `UniversalInstallerSmoke` | Installer engine: partition and copy steps, interrupted copy | ~50 s | .NET |
| `GuiStartMenuSmoke`, `GuiApplicationManagerSmoke` | Start menu, button and application manager logic (production files compiled, Cosmos stubbed) | ~10-15 s each | .NET |
| `GuiFileClipboardSmoke`, `GuiFileManagerV4Smoke`, `GuiFileNamePolicySmoke`, `GuiImageHeaderSmoke`, `GuiNotificationCenterSmoke`, `GuiScrollBarSmoke`, `GuiTaskbarTelemetrySmoke`, `GuiTaskManagerRefreshSmoke`, `GuiWindowInputSmoke` | GUI component logic: file manager and clipboard, image header guard, notifications, scroll bar, taskbar, task manager, window input | 6-14 s each | .NET |
| `HtopPerfSmoke`, `PackageInstallerSmoke`, `PackageManifestSmoke`, `PassVaultSmoke`, `ProcessSignalsSmoke`, `ServiceConfigSmoke`, `ServiceRuntimeSmoke`, `ShadowFileTransactionSmoke`, `UsbTetheringSmoke`, `Gen3AudioMainSmoke`, `Gen3NetworkMainSmoke`, `KeyboardApiSmoke` | Per-subsystem logic and contracts (`KeyboardApiSmoke` is a compile-only contract) | 5-30 s each | .NET |
| `RunFs.Tests`, `TmpFs.Tests` | Run and temporary file systems | ~7 s each | .NET |
| release key preflight | `keys/zonderq-release-ed25519.pub` present (missing = SKIP, OTA stays fail-closed) | < 1 s | - |

Projects are discovered by the glob `tests/*Smoke` and `tests/*.Tests`. `verify.sh` fails if one of
`WebEngineSmoke`, `HttpClientSmoke`, `InputScrollSmoke` or `NetworkOtaSmoke` is missing.

### Known broken (SKIP, not run by default)

| Project | Why it does not compile |
|---|---|
| `PerfRenderSmoke` | Needs `ZonderqOS.GUI.PngLoader` and the design system (`UiPalette`, `ScrollBar`) |
| `TerminalPerfSmoke` | Needs `SystemTheme`, `UiPalette` and `ScrollBar` from the design system |

Run them with `./verify.sh --smoke PerfRenderSmoke` to see the current errors. Remove the
entry from `KNOWN_BROKEN` in `verify.sh` when they compile again.

### Options

* `--offline` runs the internet cases with `--no-network`; they are reported as SKIP.
* `--online` runs them even when the probe (DNS and TCP to github.com:443) fails.
* Without either option, the probe decides.
* `--build` builds the x64 ISO (`tools/build-cosmos-x64.sh`). Use `zbuild` instead when other agents share the machine.
* `--qemu` runs the two QEMU pytest files (`tests/test_beta_network_qemu.py`, `tests/test_beta_sprint2_storage_qemu.py`). Run through the queue: `zqemu` or `zq qemu ./verify.sh --qemu`.
* `--smoke NAME...` runs only the named projects.

## QEMU pack (`tools/run-regression.sh --qemu`)

Needs `output-x64/ZonderqOS.iso` and `output-x64/ZonderqOS.elf`. The script never builds: if they are
missing it FAILs and tells you to run `zbuild` (`zq build x64`, queued behind other builds).

Every VM runs through the shared queue (`zq qemu ...`, see `docs/BUILD-AND-QEMU-LOCKING.md`). Each
step waits its turn, so a long wait is normal; `zq status` shows the holder.

| Step | Command | Pass condition | Time | Needs |
|---|---|---|---|---|
| Browser tour | `tools/qemu-web-browser-e2e.py --nic rtl8139` on three pages (example.com, Polish Wikipedia pages) | exit 0, `kernel_exceptions` = 0, IP configured | ~10 min | internet (QEMU user networking), QEMU, OVMF |
| Browser stress | `tools/qemu-web-browser-e2e.py --nic rtl8139 --stress 2` | exit 0, `kernel_exceptions` = 0, and `[WEB_GC] reason=close live_kb` of the last window close is at most 1.25 x the first close | ~15 min | internet (some pages), QEMU |
| Mouse wheel | `tools/qemu-scroll-e2e.py --pointer ps2` | exit 0, `kernel_exceptions` = 0; comparisons labelled `expect >0` changed pixels, `expect ~0` changed at most 1 % | ~8 min | QEMU (no internet) |

`--offline` skips the browser tour (its pages need the internet). The stress and the wheel test still run.

Output: `tools/run-regression.sh --out DIR` keeps the logs, JSON reports, `serial.log` and screenshots in `DIR`.
Without `--out` a temporary directory is printed at the end.

## Other test scripts (not part of the pack)

* `tools/test-*.py`, `tools/qemu-*.py`: QEMU end-to-end scripts (installer, dual boot, OTA A/B, GUI audits). Each one boots a VM, so run it through `zqemu`.
* `tests/test_beta_*_qemu.py`: QEMU pytest files, run with `--qemu`.
* `tests/test_arm64_qemu_boot.py` and others that start QEMU are not in the pack.

## Adding a test

* A new host project goes in `tests/<Name>Smoke/` with a csproj. The glob finds it; use `EnableDefaultCompileItems` only if you need to.
* Link product files with `<Compile Include="../../source/..." Link="...">`. Do not copy them. Add a stub only when a file needs a Cosmos or kernel type, and keep it inside the test project.
* A test that needs the internet accepts `--no-network` and prints `[SKIP]` for that case. Add it to `NET_TESTS` in `verify.sh`.
* Do not weaken a check to make the pack pass. Report the failure.
