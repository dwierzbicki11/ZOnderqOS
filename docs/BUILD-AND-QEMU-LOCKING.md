# Shared build and QEMU queue (one machine, several developers/agents)

Status: in force since 2026-12-11. Applies to every human, Claude, Codex, Gemini/Antigravity
or script working on this machine, in the main checkout or in any `git worktree`.

## Why

All kernel builds share one Cosmos work directory (`~/.cache/zonderqos-cosmos-3095`: the staged
SDK project, the isolated HOME and the NuGet cache). Two builds at the same time can corrupt it,
and the failure looks like a code error. QEMU under TCG (no KVM here) is slow and uses 0.5-2 GB
per VM, and a 4-core / 7 GB laptop cannot run several. So code is developed in parallel,
but **builds and VMs queue**.

## The two locks

| Lock file | Held by |
|---|---|
| `/tmp/zonderq-build.lock` | kernel builds, `dotnet restore/build/publish/msbuild` of `ZonderqOS.csproj` (any architecture, any configuration) |
| `/tmp/zonderq-qemu.lock` | every `qemu-system-*` run: e2e scripts, boot tests, soak tests, screenshot tools |

They are plain `flock(2)` locks, so any tool that uses the same files excludes the others.
You may use `flock` directly in a script; the `zq` tool below adds owner info, waiting messages,
timeouts and the rules.

## The tool: `tools/zq` (installed as `zq`, `zbuild`, `zqemu` in `~/.local/bin`)

Install or update (any checkout): `tools/zq install`. It resolves the repository from the **current
directory**, so the same installed copy works from every worktree.

```
zbuild                        # = zq build x64: the x64 GUI ISO (tools/build-cosmos-x64.sh,
                              # or tools/build-cosmos-3099-x64.sh in older checkouts)
zq build x64 [ARGS]           # same, extra args go to the selected script
zq build rpi4                 # Raspberry Pi 4 ARM64 diagnostic image (tools/build-rpi4-diag.sh)
zq build arm64 [ARGS]         # ARM64 image script when the checkout has one (tools/build-cosmos-arm64.sh ...)
zq build local3095            # tools/build-cosmos-3095-local.sh
zq build compile-x64          # CI compile gate: dotnet restore + msbuild -t:Compile (linux-x64)
zq build compile-arm64        # CI compile gate for ARM64 (linux-arm64, CosmosArch=arm64)
zq build -- COMMAND...        # any command that touches the Cosmos cache or ZonderqOS.csproj
zq dotnet publish ZonderqOS.csproj -c Debug -r linux-x64 ...    # = zq build -- dotnet ...
zqemu python3 tools/qemu-web-browser-e2e.py ...                  # = zq qemu COMMAND...
zq qemu bash tools/test-qemu-boot.sh
zq list                       # which targets exist in this checkout
zq status                     # who holds / waits for each lock, load, free memory, running VMs
```

* The queue is first-come in practice but not strictly FIFO (it is `flock`). Default wait: 3600 s for
  builds, 7200 s for QEMU (`ZQ_BUILD_TIMEOUT`, `ZQ_QEMU_TIMEOUT`); exit code **75** means "timed out
  waiting", not "your command failed".
* The lock is held exactly as long as the command runs. A daemon the command leaves behind does not
  keep the queue blocked (the lock fd is not inherited).
* `zq` is re-entrant for the same lock (a script already started by `zq build` that calls `zq build`
  again just runs). **Never nest the build lock and the QEMU lock**: `zq` refuses it, because two
  people nesting in opposite order would deadlock. Build first, then run the VM, as two commands.
* The ARM64 image script names above are looked up, not assumed: if your checkout has none,
  `zq build arm64` says so and you use `compile-arm64`, `rpi4` or `zq build -- <your command>`.

## Rules

1. **Every build and every QEMU run goes through the queue.** Not `tools/build-cosmos-x64.sh`
   directly, not a bare `qemu-system-x86_64 ...`, not `dotnet publish ZonderqOS.csproj` by hand.
2. **No lock for host-only work.** Plain host test projects (`tests/WebEngineSmoke`, other `tests/*`
   run with `dotnet run`/`dotnet test`), Python/shell tests that do not start QEMU, git, editing and
   reading do not need the lock and may run in parallel. If such a test project ever starts to use the
   Cosmos SDK cache, run it with `zq dotnet`.
3. **Do not kill, signal or delete other people's processes, locks, worktrees or output
   directories.** Only stop processes you started, by PID. A queued job is not a hung job:
   `zq status` shows the holder.
4. **One worktree, one output.** Builds write to the worktree's own `obj/` and `output-*/`; never point
   two builds at the same output directory. The main checkout's `output-x64/` is what gets flashed:
   do not build into it from a feature branch.
5. **Do not shorten test scope because the queue is long.** Batch many URLs/scenarios into one QEMU
   run instead (a boot costs minutes under TCG) and keep the timeouts generous (the machine is often
   at load 10+, so a timeout is usually load, not a bug: look at `zq status` first).
6. **Keep VMs small and bounded:** `-m 2048M` at most unless the test needs more, always `-display none`
   or headless, always with a hard timeout, and make sure your script stops its QEMU on exit.
7. One kernel build at a time also means: after `zq build compile-arm64` the `obj/` of that worktree
   holds ARM64 assets; the x64 build scripts restore again by themselves, but do not run two different
   architectures in the same worktree concurrently by other means.

## Fallback without `zq` (CI, other shells)

```
flock -o -w 3600 /tmp/zonderq-build.lock tools/build-cosmos-x64.sh
flock -o -w 7200 /tmp/zonderq-qemu.lock python3 tools/qemu-web-browser-e2e.py ...
```
(`-o` keeps the lock fd away from the command's children.)

## For other tools and agents (Codex, Gemini/Antigravity, Claude)

Put one line in your task instructions: "Before building run `zbuild` (or `zq build ...`), before any
QEMU run use `zqemu ...`; read docs/BUILD-AND-QEMU-LOCKING.md; never kill other sessions' processes."
