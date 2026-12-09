# Cosmos 3.0.99 x64 build

> Since the move to Cosmos 3.0.100 (2026-12-09) the script is
> `tools/build-cosmos-x64.sh`; it reads the Cosmos version from
> `ZonderqOS.csproj`. `tools/build-cosmos-3099-x64.sh` remains as an alias.
> The root cause below still applies to every version.

## Root cause

`Cosmos.Kernel.Native.X64` version 3.0.99 is present on NuGet and contains the
required assembly sources. The failed packaging run did not restore that x64
graph. The project declares both `linux-x64` and `linux-arm64`; a previous
multi-RID/ARM64 restore left `obj/project.assets.json` containing
`Cosmos.Kernel.Native.ARM64`, then the x64 build reused it with `--no-restore`.
Consequently the Cosmos SDK imported no X64 native source list and packaging
failed with `No assembly source files found`.

The checked-in `global.json` also requested the nonexistent feature-band
version `10.0.0`. It now selects the installed .NET 10 feature band correctly.

Older `run.sh`, `tools/build-cosmos-3095-local.sh`, and 3.0.95 migration guards
belong to the earlier production track. They must not be used to build the
3.0.99 project. They were not rewritten because they also encode legacy
deployment and migration contracts outside the desktop-redesign scope.

## Deterministic x64 build

Run:

```sh
tools/build-cosmos-3099-x64.sh
```

The script performs a forced, single-RID restore using only `NuGet.Config`,
passes `CosmosArch=x64` to both restore and publish, and rejects the graph if:

- `net10.0/linux-x64` lacks `Cosmos.Kernel.Native.X64/3.0.99`;
- it contains `Cosmos.Kernel.Native.ARM64/3.0.99`; or
- a package source other than NuGet.org was used.

It then publishes the full Release GUI and verifies that both
`output-x64/ZonderqOS.iso` and `output-x64/ZonderqOS.elf` were produced. This
uses the stock Cosmos SDK and packages; it does not fabricate native packages,
skip dependencies, or modify the SDK installation.
