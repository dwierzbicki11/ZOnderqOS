using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using ZonderqOS.Hardware;
using ZonderqOS.Platform.Arm64;

namespace ZonderqOS.Platform
{
    /// <summary>
    /// ARM64 PCI discovery for sysfs / lspci. Source of the configuration space, in order:
    ///  1. ACPI MCFG (acpi_get_mcfg_info, the same table Cosmos uses), ECAM window.
    ///  2. Device tree "pci-host-ecam-generic" node (reg + bus-range).
    ///  3. Raspberry Pi 4 BCM2711 "brcmstb" root complex, read-only, only when firmware
    ///     describes it (ACPI or DTB) and the link is already up. Never reset or retrained.
    /// Without any of these, no devices are fabricated and discovery returns false.
    /// </summary>
    public static class PciSysfsProvider
    {
        public static string LastSource { get; private set; } = "none";

        public static bool TryDiscover(out List<DeviceDescriptor> devices)
        {
            devices = new List<DeviceDescriptor>();
            IPciConfigAccessor accessor = null;

            try
            {
                if (Arm64EcamPciConfigAccessor.TryCreateFromAcpi(out Arm64EcamPciConfigAccessor acpi))
                {
                    accessor = acpi;
                    LastSource = "ACPI MCFG ECAM 0x" + acpi.Base.ToString("X");
                }
                else if (Arm64EcamPciConfigAccessor.TryCreateFromDeviceTree(out Arm64EcamPciConfigAccessor dt))
                {
                    accessor = dt;
                    LastSource = "DTB pci-host-ecam-generic 0x" + dt.Base.ToString("X");
                }
                else if (Bcm2711PcieConfigAccessor.TryCreate(out Bcm2711PcieConfigAccessor bcm))
                {
                    accessor = bcm;
                    LastSource = "BCM2711 brcmstb PCIe 0xFD500000 (read-only)";
                }
            }
            catch
            {
                accessor = null;
            }

            if (accessor == null)
            {
                // No ECAM window or PCIe root complex described by firmware:
                // keep sysfs honest and fabricate nothing.
                LastSource = "none";
                return false;
            }

            try
            {
                devices = new PciDiscoveryService(new PciConfigDiscoverySource(accessor)).DiscoverDevices();
                return true;
            }
            catch
            {
                devices = new List<DeviceDescriptor>();
                return false;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ZonderqAcpiMcfgInfo
    {
        public byte Found;
        public byte StartBus;
        public byte EndBus;
        public byte Pad1;
        public ushort Segment;
        public ushort Pad2;
        public ulong BaseAddress;
    }

    /// <summary>PCIe ECAM: config(bus,dev,fn,off) = base + (bus-start)&lt;&lt;20 | dev&lt;&lt;15 | fn&lt;&lt;12 | off.</summary>
    internal sealed unsafe class Arm64EcamPciConfigAccessor : IPciConfigAccessor
    {
        [DllImport("*", ExactSpelling = true, EntryPoint = "acpi_get_mcfg_info"), SuppressGCTransition]
        private static extern ZonderqAcpiMcfgInfo* GetMcfgInfo();

        public readonly ulong Base;
        private readonly byte startBus;
        private readonly byte endBus;
        private readonly bool[] busMapped = new bool[256];
        private readonly bool[] busFailed = new bool[256];

        private Arm64EcamPciConfigAccessor(ulong ecamBase, byte start, byte end)
        {
            Base = ecamBase;
            startBus = start;
            endBus = end;
        }

        public static bool TryCreateFromAcpi(out Arm64EcamPciConfigAccessor accessor)
        {
            accessor = null;
            // The Raspberry Pi 4 UEFI MCFG describes the brcmstb controller with a
            // non-standard (non-ECAM) layout: generic ECAM reads there would fault.
            if (!Arm64BoardInfo.AcpiPresent || Arm64BoardInfo.IsBcm2711)
                return false;
            ZonderqAcpiMcfgInfo* info = GetMcfgInfo();
            if (info == null || info->Found == 0 || info->BaseAddress == 0 || info->Segment != 0)
                return false;
            if (info->EndBus < info->StartBus)
                return false;
            accessor = new Arm64EcamPciConfigAccessor(info->BaseAddress, info->StartBus, info->EndBus);
            return accessor.ProbeRootBus();
        }

        public static bool TryCreateFromDeviceTree(out Arm64EcamPciConfigAccessor accessor)
        {
            accessor = null;
            Arm64FdtSummary fdt = Arm64BoardInfo.DeviceTree;
            if (Arm64BoardInfo.IsBcm2711 || !fdt.Valid || !fdt.HasGenericEcam || fdt.EcamBaseAddress == 0)
                return false;
            accessor = new Arm64EcamPciConfigAccessor(fdt.EcamBaseAddress, fdt.EcamStartBus, fdt.EcamEndBus);
            return accessor.ProbeRootBus();
        }

        private bool ProbeRootBus()
        {
            ushort vendor = Read16(startBus, 0, 0, 0);
            return vendor != 0xFFFF && vendor != 0x0000;
        }

        private ulong ConfigAddress(byte bus, byte device, byte function, byte offset)
        {
            if (bus < startBus || bus > endBus || device > 31 || function > 7)
                return 0;
            ulong busBase = Base + ((ulong)(bus - startBus) << 20);
            if (!busMapped[bus])
            {
                if (busFailed[bus])
                    return 0;
                // 1 MiB of config space per bus.
                if (Arm64PageTableMapper.MapDeviceRange(busBase, 1UL << 20) == 0)
                {
                    busFailed[bus] = true;
                    return 0;
                }
                busMapped[bus] = true;
            }
            return Arm64PageTableMapper.HhdmOffset + busBase + ((ulong)device << 15) + ((ulong)function << 12) + offset;
        }

        public byte Read8(byte bus, byte device, byte function, byte offset)
        {
            uint dword = Read32(bus, device, function, (byte)(offset & 0xFC));
            return (byte)(dword >> ((offset & 3) * 8));
        }

        public ushort Read16(byte bus, byte device, byte function, byte offset)
        {
            uint dword = Read32(bus, device, function, (byte)(offset & 0xFC));
            return (ushort)(dword >> ((offset & 2) * 8));
        }

        private uint Read32(byte bus, byte device, byte function, byte offset)
        {
            ulong va = ConfigAddress(bus, device, function, offset);
            if (va == 0)
                return 0xFFFFFFFFu;
            return Volatile.Read(ref *(uint*)va);
        }
    }

    /// <summary>
    /// Read-only access to the BCM2711 "brcmstb" PCIe root complex left configured by
    /// the Raspberry Pi 4 UEFI firmware. Bus 0 is the root port's own config space at
    /// the register base; bus 1+ goes through EXT_CFG_INDEX (0x9000) / EXT_CFG_DATA
    /// (0x8000). The controller is never reset, retrained or reprogrammed.
    /// </summary>
    internal sealed unsafe class Bcm2711PcieConfigAccessor : IPciConfigAccessor
    {
        private const ulong PcieBasePhys = 0xFD500000UL;
        private const ulong MiscPcieStatus = 0x4068UL;
        private const uint StatusLinkUpMask = 0x30u;   // PHYLINKUP | DL_ACTIVE
        private const ulong ExtCfgData = 0x8000UL;
        private const ulong ExtCfgIndex = 0x9000UL;

        private readonly ulong regs;

        private Bcm2711PcieConfigAccessor(ulong virt) { regs = virt; }

        public static bool TryCreate(out Bcm2711PcieConfigAccessor accessor)
        {
            accessor = null;
            if (!Arm64BoardInfo.IsBcm2711)
                return false;
            // Only when firmware describes the controller. QEMU raspi4b does not emulate it.
            if (!Arm64BoardInfo.AcpiPresent && !Arm64BoardInfo.DeviceTree.HasBcm2711Pcie)
                return false;
            if (!Arm64PageTableMapper.EnsureBcm2711PeripheralWindowMapped())
                return false;

            ulong virt = Arm64PageTableMapper.HhdmOffset + PcieBasePhys;
            uint status = Volatile.Read(ref *(uint*)(virt + MiscPcieStatus));
            if ((status & StatusLinkUpMask) != StatusLinkUpMask)
                return false;

            accessor = new Bcm2711PcieConfigAccessor(virt);
            return true;
        }

        public byte Read8(byte bus, byte device, byte function, byte offset)
        {
            uint dword = Read32(bus, device, function, (byte)(offset & 0xFC));
            return (byte)(dword >> ((offset & 3) * 8));
        }

        public ushort Read16(byte bus, byte device, byte function, byte offset)
        {
            uint dword = Read32(bus, device, function, (byte)(offset & 0xFC));
            return (ushort)(dword >> ((offset & 2) * 8));
        }

        private uint Read32(byte bus, byte device, byte function, byte offset)
        {
            if (bus == 0)
            {
                // Only the root port (00:00.0) exists on bus 0.
                if (device != 0 || function != 0)
                    return 0xFFFFFFFFu;
                return Volatile.Read(ref *(uint*)(regs + offset));
            }

            // Behind the root port only device 0 is reachable (point-to-point link).
            if (device != 0 || bus > 1)
                return 0xFFFFFFFFu;

            uint index = ((uint)bus << 20) | ((uint)device << 15) | ((uint)function << 12);
            Volatile.Write(ref *(uint*)(regs + ExtCfgIndex), index);
            Arm64NativeRegs.DsbSy();
            return Volatile.Read(ref *(uint*)(regs + ExtCfgData + offset));
        }
    }
}
