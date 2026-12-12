# Touchpad feasibility (ASUS X540LA, Elan ELAN1000, HID over I2C)

Status: study only. No driver code was added (decision below: not confirmed, path c today).

## Facts (gathered on the target laptop without root, 2026-12-12)

| Fact | Source |
|---|---|
| Touchpad is ACPI `ELAN1000:00`, path `\_SB_.PCI0.I2C1.ETPD`, on bus i2c-1 (Linux driver i2c_hid / elan) | `/sys/bus/acpi/devices/ELAN1000:00/{path,physical_node}` |
| Its controller is ACPI `INT3433:00` (`\_SB_.PCI0.I2C1`), DesignWare I2C in Intel LPSS; `INT3432:00` is I2C0 | `/sys/bus/acpi/devices/INT3433:00/path` |
| Controllers are NOT PCI functions: `lspci -nnvv` lists no LPSS I2C/DMA function (only 00:00,02,03,04,14,16,1b,1c.x,1f.x and 02/03:00); the sysfs node is `/sys/devices/pci0000:00/INT3433:00` (platform device under the PCI root, no BDF) | `lspci -nnvv` (saved in evidence: lspci.txt) |
| LPSS is in "ACPI mode": the MMIO base lives only in the DSDT `_CRS` | no PCI BARs; `/proc/iomem` shows the INT3433 ranges as 00000000-00000000 for non-root |
| IRQ: INT3432 and INT3433 share IO-APIC GSI 7; ELAN1000 has its own IO-APIC GSI 39 (fasteoi) | `/proc/interrupts` |
| i8042 has no AUX port | earlier finding |

Needs root: real MMIO addresses (/proc/iomem, DSDT, SSDT), the ELAN HID descriptor register (_DSM GUID 3CDFF6F7-..., result is the HID descriptor address, usually 0x0001) and the I2C slave address (I2cSerialBus in ETPD _CRS, typically 0x15 for Elan). All are in the DSDT. `/sys/firmware/acpi/tables/*` are mode 0400 root.

One command for the user (copies the tables and the iomem lines to the evidence dir; read-only on the system):

```
sudo sh -c 'D=/home/zonderq/Pulpit/ZOnderqOS-wt/_evidence-2026-12-12/touchpad-spike/acpi; mkdir -p $D; cp /sys/firmware/acpi/tables/DSDT /sys/firmware/acpi/tables/SSDT* /sys/firmware/acpi/tables/APIC $D/; grep -E "INT343|i2c|ELAN" /proc/iomem > $D/iomem-lpss.txt; cat /sys/kernel/debug/gpio > $D/gpio.txt 2>&1; chown -R $SUDO_UID $D'
```

(also stored in the evidence dir as SUDO-COMMAND.txt). Afterwards `iasl -d DSDT` (package acpica-tools) yields readable ASL; look for `Device (I2C1)` (_CRS: Memory32Fixed base/length, Interrupt GSI 7) and `Device (ETPD)` (_CRS: I2cSerialBus address/speed, Interrupt GSI 39, _DSM HID descriptor address).

## What Cosmos 3.0.100 offers (read from ~/.cache/zonderqos-cosmos-3095/Cosmos/src)

* ACPI: only fixed-table helpers (MADT: CPUs, IO-APIC, overrides in `Cosmos.Kernel.Core.X64/AcpiMadt.cs`; MCFG; ARM64 GIC/IORT). No RSDT/DSDT walker, no AML interpreter, no `_CRS` parsing, no ACPI namespace bus. Searches for DSDT/AML give no code.
* Device nodes come from buses: PCI (host enumeration), USB, PS/2, Virtio, Synthetic, and the Platform bus. On x64 the Platform bus publishes only the i8042 node and the legacy PCI host (`X64PlatformInitializer.PublishPlatformNodes`). `PlatformBus.Publish` and `PlatformHAL` are `internal`; the driver analyzer forbids InternalsVisibleTo for driver assemblies (NAOT0009), so a ZonderqOS driver cannot publish a node for a fixed-address MMIO device.
* `DeviceBinding.MapRegion/MapRegisters` map only resources of the node being bound. `Native.MMIO.Read32/Write32(ulong)` is public but raw: it works for physical addresses below 4 GiB that Limine maps (LPSS BARs on Broadwell-U are normally ~0xFE10xxxx, below 4 GiB), but there is no public way to request a mapping above that.
* Interrupts: `PlatformLineInterruptSource` / `IoApicLineRouting` exist for GSI lines, but are tied to a node the kit created.

## Decision

* (a) LPSS as PCI function: **ruled out** on this firmware (no PCI function; ACPI mode).
* (b) fixed MMIO address plus kit mapping: **not confirmed**. The address is not readable without root, and the kit has no public way to create a platform node. A workaround exists in principle (bind a driver to an unrelated existing node, e.g. the i8042 or PCI host node, and use `Native.MMIO` on a hard-coded sub-4 GiB address, reading GSI 7/39 via IO-APIC code), but it is a hack that bypasses the kit's ownership model, is x86-only and machine-specific, and cannot be validated until the DSDT dump exists.
* (c) **Today: not feasible cleanly without Cosmos changes** (a public platform-node publisher or a small ACPI `_CRS` reader). Hence no probe code was written, per the task rules.

Re-decide after the DSDT dump: if I2C1 has a Memory32Fixed below 4 GiB, a read-only probe via the hack above (read 0xFC IC_COMP_TYPE = 0x44570140, 0xF8 IC_COMP_VERSION, 0xF4 IC_COMP_PARAM_1) becomes a ~half-day experiment; ZonderqOS must decline on non-matching machines (QEMU: address unmapped, so the probe must be gated by DMI/CPUID or a PCI ID of the 9CA0-series PCH, e.g. LPC 8086:9CC5).

## What a real driver needs (work packages, rough estimate)

1. ACPI-lite: locate RSDP and DSDT, extract I2C1/ETPD resources (fixed offsets from the dump, or a minimal AML `_CRS` scanner). 1-2 days; or 0.5 day if hard-coded for this laptop.
2. Platform glue: node publishing/mapping and IO-APIC line routing for GSI 7 (shared with INT3432, level, active low) and GSI 39. Needs Cosmos change or hack. 1-3 days.
3. LPSS/DesignWare master: take the controller out of reset (LPSS private registers at +0x200: reset release, clock), program IC_CON/IC_TAR/SCL timings (IC_FS_SCL_HCNT/LCNT from ACPI SSCN/FMCN or fixed values), FIFO, TX_ABRT handling, polled transfers first. 3-4 days.
4. HID-over-I2C: read descriptor (register from _DSM), reset command, SET_POWER on, read input reports on interrupt (length-prefixed), fetch the report descriptor. 2 days.
5. ELAN report parsing: parse the HID report descriptor (Digitizer/Touch Pad usage page 0x0D, contact id, tip, X/Y, contact count); Windows Precision Touchpad mode via feature report; relative motion from the first finger, tap-to-click, two-finger scrolling (feed existing ScrollDelta), palm filter. 3-4 days.
6. Integration: publish through the pointer sink like UsbHidMouseDriver, power/suspend, bring-up on hardware with serial logging. 2-3 days (hardware iteration dominates).

Total roughly 2-3 weeks for one developer with the hardware at hand, assuming Cosmos allows a platform node or the hack is accepted.

## Risks

* Wrong MMIO or reset sequence on a live LPSS block can hang the machine or upset the ELAN device (no recovery without reboot); first steps must stay read-only.
* GSI 7 is shared with INT3432 (I2C0): the line must be handled as level, shared; an unhandled storm blocks the system.
* ELAN may need a vendor init/mode switch to leave mouse-emulation; the report layout must be checked on the real descriptor.
* Cosmos upgrades can change the internal APIs the hack depends on.
* Only this laptop model can be validated; QEMU has no equivalent device (would need a synthetic emulation).

## How the user can test later

No probe exists yet. After the sudo dump the next step is the probe described above; its result would appear in the serial log as a line starting with `[I2cHid]` (present: component type/version; absent: "not present"). Until then nothing to test on the laptop.
