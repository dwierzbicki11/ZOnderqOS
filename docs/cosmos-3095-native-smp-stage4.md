# Cosmos 3.0.95 native x64 AP bootstrap (Stages 1-4)

The overlays in `tools/port-cosmos-3095-stage{1,2,3,4}.py` are opt-in and
require an isolated Cosmos checkout whose `HEAD` is exactly `v3.0.95`.
They verify every source anchor and reject partial or unrelated changes.
Stage 4 composes the preceding stages from that exact tag; it does not apply
the archived 3.0.85/3.0.94 patches. The inspected cache resolves to commit
`88bf3d9394084351b94f98077755ab990bb705a4`; the archived
`archive/smp-paused-2026-10-26` tag was used only as prior art and its
transforms were re-anchored against this exact 3.0.95 source.

The normal build remains the unmodified stock runtime. To build the isolated
native-only probe, use the repository queue:

```sh
zq status
ZONDERQ_3095_NATIVE_STAGE4=true zbuild local3095 probe
```

Stage 4 uses a separate `*-native-stage4` Cosmos cache, NuGet cache and output
ISO. It requires the exact 3.0.95 runtime submodule and does not change the
stock cache's source or packages. The builder pins only its disposable project
snapshot and direct kernel references to the local 3.0.95 feed; the checkout's
project file is untouched. The `probe` mode is required; the disk build profile
is rejected for all native overlay stages.

Stages 1-3 validate Limine MP discovery, dense IDs (`BSP=0`), BSP GS storage
and 256 xAPIC ID slots with reserved 16 KiB AP stacks. Stage 4 publishes the
native entry to each AP, switches to its private stack, installs GS, verifies
the dense ID, publishes one READY slot, then loops in native `CLI; HLT`.
The BSP uses a calibrated TSC deadline and panics on preflight, publication or
readiness failure. AP entry executes no managed code and enables no interrupts.

Run the full 1/2/4/8/12/16/32 matrix (each VM is queued separately):

```sh
bash tools/run-smp-3095-native-qemu-matrix.sh
```

To limit runs on a constrained host, pass selected counts, for example
`bash tools/run-smp-3095-native-qemu-matrix.sh ISO 1 8`. Every VM is started
through `zqemu`, headless, TCG-only, bounded, and capped at 2048 MiB.

This is **native AP online-and-parked evidence only**. It is not managed SMP.
No AP IPI, AP timer, GC rendezvous, managed thread residency, or scheduler
dispatch is implemented or certified by these stages.
