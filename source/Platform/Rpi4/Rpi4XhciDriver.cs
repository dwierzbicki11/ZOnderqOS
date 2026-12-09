// Raspberry Pi 4 USB: the VL805 xHCI controller (four USB-A ports).
//
// Compiled only in the Raspberry Pi 4 build (-p:ZonderqRpi4Serial=true), where
// the Cosmos.Kernel.HAL / Cosmos.Kernel.Drivers copies carry
// InternalsVisibleTo("ZonderqOS") (tools/rpi4-serial-patch).
//
// The VL805 sits behind the BCM2711 PCIe bridge, which Cosmos cannot drive
// (not ECAM, and its bus addresses differ from CPU addresses). The pftf UEFI
// firmware has already trained the link, loaded the VL805 and assigned BAR0
// at CPU address 0x6_0000_0000; it hands the controller to ACPI operating
// systems as a fixed MMIO device. ZonderqOS does the same: it publishes a
// platform node for those registers and runs Cosmos' own xHCI implementation
// (XhciState) on it, minus the PCI steps. Events are polled (no MSI here);
// DMA memory is made non-cacheable by the patched DmaBuffer, since the PCIe
// bridge does not snoop the CPU caches.
#pragma warning disable COSMOS0003
using System;
using Cosmos.Kernel.Drivers.Pci.Bus.Xhci;
using Cosmos.Kernel.HAL.DriverKit;
using Cosmos.Kernel.HAL.DriverKit.Buses.Platform;
using Cosmos.Kernel.HAL.DriverKit.Buses.Usb;
using Cosmos.Kernel.HAL.DriverKit.Interrupts;
using Cosmos.Kernel.HAL.DriverKit.Resources;

namespace ZonderqOS.Platform.Rpi4
{
    [Driver(Feature = DriverFeature.Usb)]
    public sealed class Rpi4XhciDriver : Driver
    {
        public const string CompatibleId = "brcm,bcm2711-vl805-xhci";

        /// <summary>BAR0 as the pftf UEFI firmware assigns it (CPU view).</summary>
        private const ulong RegisterBase = 0x600000000UL;

        /// <summary>The VL805 BAR0 size.</summary>
        private const ulong RegisterLength = 0x1000;

        /// <summary>BCM2711 PCIe bridge registers (brcmstb), resource 1.</summary>
        private const ulong BridgeBase = 0xFD500000UL;
        private const ulong BridgeLength = 0x10000;

        /// <summary>Within the bridge: the 4 KiB window onto the selected function's configuration space, and its selector.</summary>
        private const ulong ExtCfgData = 0x8000;
        private const ulong ExtCfgIndex = 0x9000;

        /// <summary>Bus 1, device 0, function 0 (the VL805), in the selector's bus/device/function layout.</summary>
        private const uint Vl805Function = 1u << 20;

        private const ushort PciCommandMemory = 1 << 1;
        private const ushort PciCommandBusMaster = 1 << 2;

        private static readonly DeviceMatch[] DriverMatches = { PlatformMatch.Compatible(CompatibleId) };

        private static bool s_published;
        private int _nextIndex;

        public override string Name => nameof(Rpi4XhciDriver);

        public override ReadOnlySpan<DeviceMatch> Matches => DriverMatches;

        /// <summary>Publishes the controller once; the driver kit offers it to this driver.</summary>
        public static void Publish()
        {
            if (s_published) return;
            s_published = true;
            PlatformBus.Publish(
                new PlatformIdentity("xhci@600000000", new[] { CompatibleId }),
                new[]
                {
                    DeviceResource.MemoryWindow(RegisterBase, RegisterLength),
                    DeviceResource.MemoryWindow(BridgeBase, BridgeLength),
                },
                Array.Empty<InterruptSource>(),
                null);
        }

        public override ProbeResult Probe(DeviceBinding binding)
        {
            if (System.Runtime.CompilerServices.Unsafe.SizeOf<XhciTrb>() != XhciTrb.Size)
                return ProbeResult.Failed("the wire structs have the wrong size");

            // The firmware's ACPI _INI for XHC0 (SSDT RPI4XHCI): memory decode
            // and DMA on in the VL805 command register, through the bridge's
            // configuration window. Cosmos does not run AML, so it is done here;
            // without it every register reads back 0xDEADDEAD.
            RegisterWindow bridge = binding.MapRegisters(1);
            bridge.Write32(ExtCfgIndex, Vl805Function);
            uint ids = bridge.Read32(ExtCfgData);
            ushort command = bridge.Read16(ExtCfgData + 4);
            bridge.Write16(ExtCfgData + 4, (ushort)(command | PciCommandMemory | PciCommandBusMaster));
            binding.Log($"PCIe 01:00.0 vendor 0x{ids & 0xFFFF:x4} device 0x{ids >> 16:x4}, command 0x{command:x4} -> 0x{bridge.Read16(ExtCfgData + 4):x4}");
            if ((ids & 0xFFFF) != 0x1106)
                return ProbeResult.Failed("PCIe 01:00.0 is not the VIA VL805");

            RegisterWindow registers = binding.MapRegisters(0);
            XhciState state = new(binding, registers);
            binding.Log($"VL805 at 0x{RegisterBase:x}: version 0x{state.Version:x}, {state.MaxPorts} ports, {state.MaxSlots} slots");

            if (state.Version == 0 || state.Version == 0xFFFF)
                return ProbeResult.Failed("no xHCI registers at 0x600000000 (PCIe link down?)");
            if (state.RequiredRegisterLength > registers.Length)
                return ProbeResult.Failed("the register block runs past the window");
            if (!state.Supports4KiBPages)
                return ProbeResult.Failed("the controller does not support 4 KiB pages");

            string? failure = state.AllocateStructures();
            if (failure is not null)
                return ProbeResult.Failed(failure);

            state.Lock = binding.CreateLock();
            state.TakeOwnershipFromFirmware();
            state.ReadSupportedProtocols();
            failure = state.Reset();
            if (failure is not null)
                return ProbeResult.Failed(failure);

            state.ProgramRegisters();

            // No message interrupts on this path: events are polled.
            state.HasInterrupt = false;
            state.IsPolling = true;
            if (!state.Start(false))
                return ProbeResult.Failed("the controller did not start");

            state.Index = _nextIndex++;
            state.Bus = new UsbBus(binding, state);
            binding.DriverState = state;
            state.ProbeRootPorts();

            state.HotPlugRunning = binding.TryStartThread("rpi4-xhci-hotplug", state.HotPlugMain, out _);
            binding.Log($"version 0x{state.Version:x}, {state.MaxSlots} slots, {state.MaxPorts} ports, {state.ContextSize}-byte contexts, {state.ScratchpadBuffers} scratchpad buffers, events polled, {state.Bus.DeviceCount} device(s)");
            return ProbeResult.Bound;
        }

        public override void OnDetach(DeviceBinding binding, DetachReason reason)
        {
            if (binding.DriverState is not XhciState state)
                return;
            state.Bus.ReleaseAll(reason.HardwarePresent);
            if (reason.HardwarePresent)
                state.Stop();
            state.Running = false;
        }
    }
}
