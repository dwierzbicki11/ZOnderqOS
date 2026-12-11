#pragma warning disable COSMOS0003 // the Cosmos driver kit is marked experimental
using System;
using Cosmos.Kernel.HAL.Devices.Network;
using Cosmos.Kernel.HAL.DriverKit;
using Cosmos.Kernel.HAL.DriverKit.Buses.Pci;
using Cosmos.Kernel.HAL.DriverKit.Resources;
using Cosmos.Kernel.HAL.DriverKit.Threading;
using R = ZonderqOS.Drivers.Realtek.RealtekRegisters;

namespace ZonderqOS.Drivers.Realtek
{
    /// <summary>
    /// Driver for Realtek PCIe Ethernet controllers: the Fast Ethernet RTL8101e/8102e/
    /// 8105e/8106e/8107e/8402 (PCI 10EC:8136) and the Gigabit RTL8111/8168 b..h/ep and
    /// RTL8411 (10EC:8168, 10EC:8161). One register model, C+ descriptor rings.
    ///
    /// The probe maps the register BAR (MMIO, else I/O ports), resets the MAC, reads
    /// the station address the chip loaded from its EEPROM/eFuse, builds the rings
    /// in DMA memory, programs RxConfig/TxConfig the way Linux's r8169 does for the
    /// chip version found in TxConfig, and publishes the interface to the Cosmos
    /// network stack. Frames are drained by a work item that both the PCI line
    /// interrupt (when routed) and a 10 ms timer schedule, like the stock E1000E
    /// driver. The PHY is left to the autonegotiation it does by itself; it is only
    /// woken up if firmware left it powered down.
    /// </summary>
    [Driver(Feature = DriverFeature.Network)]
    public sealed class RealtekEthernetDriver : Driver
    {
        private const ushort RealtekVendorId = 0x10EC;
        private const ushort DeviceFastEthernet = 0x8136;   // RTL810x
        private const ushort DeviceGigabit = 0x8168;        // RTL8111/8168
        private const ushort DeviceGigabit8161 = 0x8161;    // RTL8168 (some OEM boards)
        private const ushort Device8139 = 0x8139;           // RTL8139C+ (QEMU's rtl8139), C+ mode
        private const uint DrainPeriodMilliseconds = 10;
        private const int ResetPolls = 1000;                 // x 10 us = 10 ms
        private const int PhyPolls = 100;                    // x 25 us

        /// <summary>One line per probe, for diagnostics (net diag / Network Center).</summary>
        public static string LastProbeSummary { get; private set; } = string.Empty;

        private readonly DeviceMatch[] _matches =
        {
            new PciMatch(vendorId: RealtekVendorId, deviceId: DeviceFastEthernet),
            new PciMatch(vendorId: RealtekVendorId, deviceId: DeviceGigabit),
            new PciMatch(vendorId: RealtekVendorId, deviceId: DeviceGigabit8161),
            new PciMatch(vendorId: RealtekVendorId, deviceId: Device8139),
        };

        public override string Name => nameof(RealtekEthernetDriver);

        public override ReadOnlySpan<DeviceMatch> Matches => _matches;

        public override ProbeResult Probe(DeviceBinding binding)
        {
            PciAccess pci = binding.Node.Access<PciAccess>();
            ushort deviceId = ((PciIdentity)binding.Node.Identity).DeviceId;
            bool is8139 = deviceId == Device8139;
            bool gigabit = deviceId != DeviceFastEthernet && !is8139;

            // 1. Registers: the memory BAR (BAR2 on PCIe parts, BAR1 on some), else BAR0's ports.
            int barIndex = -1;
            bool viaPorts = false;
            ReadOnlySpan<PciBar> bars = pci.Bars;
            int[] memoryCandidates = { 2, 1, 4 };
            for (int i = 0; i < memoryCandidates.Length && barIndex < 0; i++)
            {
                int b = memoryCandidates[i];
                if (b < bars.Length && bars[b].IsAssigned && !bars[b].IsIo && bars[b].Length >= 0x100)
                    barIndex = b;
            }
            if (barIndex < 0 && bars.Length > 0 && bars[0].IsAssigned && bars[0].IsIo && bars[0].Length >= 0x100)
            {
                barIndex = 0;
                viaPorts = true;
            }
            if (barIndex < 0)
                return Decline("no register window (no memory BAR and no 256-port I/O BAR)");

            RegisterWindow regs = binding.MapRegisters(barIndex);
            if (viaPorts)
                pci.EnableIoSpace(true);
            else
                pci.EnableMemorySpace(true);
            pci.EnableBusMastering(true);

            regs.Write16(R.IntrMask, 0);
            regs.Write16(R.IntrStatus, 0xFFFF);

            uint txConfig = regs.Read32(R.TxConfig);
            if (txConfig == 0xFFFFFFFF)
                return Decline("the controller does not answer (registers read all ones)");
            RealtekChip chip = is8139 ? RealtekChip.Rtl8139(txConfig) : RealtekChip.FromTxConfig(txConfig, gigabit);

            // 2. Reset the MAC (not the PHY), then wait for the bit to clear.
            regs.Write8(R.ChipCmd, R.ChipCmdReset);
            bool resetDone = false;
            for (int i = 0; i < ResetPolls; i++)
            {
                binding.Delay(10);
                if ((regs.Read8(R.ChipCmd) & R.ChipCmdReset) == 0)
                {
                    resetDone = true;
                    break;
                }
            }
            if (!resetDone)
                return Fail(binding, chip, "the MAC did not leave reset");

            // 3. Station address, loaded by the chip from its EEPROM/eFuse at power-up.
            byte[] address = new byte[6];
            bool allZero = true, allOnes = true;
            for (int i = 0; i < 6; i++)
            {
                address[i] = regs.Read8(R.Mac0 + (ulong)i);
                if (address[i] != 0) allZero = false;
                if (address[i] != 0xFF) allOnes = false;
            }
            if (allZero || allOnes)
                return Fail(binding, chip, "no valid MAC address");
            MacAddress mac = new MacAddress(address);

            // 4. 8168e and later: make sure the receive path is not gated (firmware
            //    such as a PXE/UEFI network stack may leave it so).
            if (chip.HasMisc)
                regs.Write32(R.Misc, regs.Read32(R.Misc) & ~R.MiscRxdvGated);

            // 5. A PHY that firmware powered down never links: wake it and renegotiate.
            string phyNote = WakePhy(binding, regs, chip);

            // 6. Rings and buffers in DMA memory. Old chips address 32 bits only.
            DmaBuffer rxRing, txRing, rxBuffers, txBuffers;
            if (!TryAllocate(binding, chip, RealtekEthernetState.RxRingBytes, RealtekEthernetState.RingAlignment, out rxRing) ||
                !TryAllocate(binding, chip, RealtekEthernetState.TxRingBytes, RealtekEthernetState.RingAlignment, out txRing) ||
                !TryAllocate(binding, chip, RealtekEthernetState.RxBuffersBytes, RealtekEthernetState.BufferAlignment, out rxBuffers) ||
                !TryAllocate(binding, chip, RealtekEthernetState.TxBuffersBytes, RealtekEthernetState.BufferAlignment, out txBuffers))
                return Fail(binding, chip, "no DMA memory the chip can address");

            var state = new RealtekEthernetState(binding, regs, mac, chip, rxRing, txRing, rxBuffers, txBuffers);
            state.InitializeRings();

            // 7. Program the MAC (order as Linux's rtl_hw_start).
            regs.Write8(R.Cfg9346, R.Cfg9346Unlock);
            ushort cplus = regs.Read16(R.CPlusCmd);
            cplus = (ushort)(cplus & ~(R.CPlusRxVlan | R.CPlusRxChecksum));
            if (chip.Is8139)
                cplus |= (ushort)(R.CPlusRxOn8139 | R.CPlusTxOn8139);   // switch the 8139 to C+ mode
            regs.Write16(R.CPlusCmd, cplus);
            if (gigabit && chip.Version >= 11)
                regs.Write8(R.MaxTxPacketSize, (byte)(chip.TxAutoFifo ? 0x27 : 0x3F));
            regs.Write16(R.IntrMitigate, 0);
            regs.Write16(R.RxMaxSize, RealtekEthernetState.MaxFrameBytes);
            regs.Write32(R.TxDescStartHigh, (uint)(txRing.PhysicalAddress >> 32));
            regs.Write32(R.TxDescStartLow, (uint)txRing.PhysicalAddress);
            regs.Write32(R.RxDescStartHigh, (uint)(rxRing.PhysicalAddress >> 32));
            regs.Write32(R.RxDescStartLow, (uint)rxRing.PhysicalAddress);
            regs.Write8(R.Cfg9346, R.Cfg9346Lock);

            regs.Write8(R.ChipCmd, (byte)(R.ChipCmdTxEnable | R.ChipCmdRxEnable));
            regs.Write32(R.RxConfig, chip.RxConfigBase | R.RxAcceptBroadcast | R.RxAcceptMulticast | R.RxAcceptMyPhys);
            regs.Write32(R.TxConfig, R.TxDmaBurstUnlimited | R.TxInterFrameGap | (chip.TxAutoFifo ? R.TxAutoFifo : 0u));
            regs.Write32(R.Mar0 + 4, 0xFFFFFFFF);
            regs.Write32(R.Mar0, 0xFFFFFFFF);
            regs.Write16(R.IntrStatus, 0xFFFF);

            binding.DriverState = state;

            // 8. The drain: scheduled by the line interrupt and by a periodic timer.
            WorkItem drain = binding.CreateWorkItem(state.Drain);
            state.DrainWork = drain;
            if (!drain.Schedule())
            {
                Quiet(binding, regs, pci);
                return Decline("no kit worker to run the drain on");
            }

            bool hasLine = binding.Node.Interrupts.Count > 0
                && binding.TryRequestInterrupt(binding.Node.Interrupts[0], state.OnInterrupt, out _);
            if (hasLine)
            {
                regs.Write16(R.IntrMask, (ushort)(R.IntRxOk | R.IntRxErr | R.IntLinkChange | R.IntRxOverflow | R.IntRxFifoOver));
                state.HasLine = true;
            }

            bool polling = binding.TrySchedulePeriodic(DrainPeriodMilliseconds, drain);
            if (!hasLine && !polling)
            {
                Quiet(binding, regs, pci);
                return Decline("no interrupt and no timer to poll with");
            }

            byte phy = state.ReadPhyStatus();
            state.LinkUp = (phy & R.PhyStatusLink) != 0;
            state.Lock = binding.CreateLock();
            state.Sink = binding.PublishNetwork(state);

            LastProbeSummary = chip.Name + ", mac " + mac + ", " + (viaPorts ? "I/O BAR0" : "MMIO BAR" + barIndex) +
                               ", link " + DescribeLink(phy) + (hasLine ? ", line irq" : ", no line") +
                               (polling ? ", polling " + DrainPeriodMilliseconds + " ms" : string.Empty) +
                               (string.IsNullOrEmpty(phyNote) ? string.Empty : ", " + phyNote);
            binding.Log(LastProbeSummary);
            return ProbeResult.Bound;
        }

        public override void OnDetach(DeviceBinding binding, DetachReason reason)
        {
            if (binding.DriverState is not RealtekEthernetState state || !reason.HardwarePresent)
                return;
            Quiet(binding, state.Registers, binding.Node.Access<PciAccess>());
        }

        internal static string DescribeLink(byte phy)
        {
            if ((phy & R.PhyStatusLink) == 0)
                return "down";
            string speed = (phy & R.PhyStatus1000) != 0 ? "1000" : (phy & R.PhyStatus100) != 0 ? "100" : "10";
            return "up " + speed + " Mb/s " + ((phy & R.PhyStatusFullDuplex) != 0 ? "full" : "half") + " duplex";
        }

        private static ProbeResult Decline(string why)
        {
            LastProbeSummary = "declined: " + why;
            return ProbeResult.Declined(why);
        }

        private static ProbeResult Fail(DeviceBinding binding, RealtekChip chip, string why)
        {
            LastProbeSummary = chip.Name + ": " + why;
            binding.Log(LastProbeSummary);
            return ProbeResult.Failed(why);
        }

        private static bool TryAllocate(DeviceBinding binding, RealtekChip chip, int length, int alignment, out DmaBuffer buffer)
        {
            if (binding.TryAllocateDma(length, alignment, DmaConstraints.Addressable32Bit, out DmaBuffer? low))
            {
                buffer = low;
                return true;
            }
            if (chip.Dma64 && binding.TryAllocateDma(length, alignment, DmaConstraints.None, out DmaBuffer? any))
            {
                buffer = any;
                return true;
            }
            buffer = null!;
            return false;
        }

        /// <summary>
        /// Reads the PHY's control register and, only if firmware left the PHY powered
        /// down, powers it up with autonegotiation. Returns a note for the log.
        /// </summary>
        private static string WakePhy(DeviceBinding binding, RegisterWindow regs, RealtekChip chip)
        {
            if (chip.PhyAccessUnsupported || chip.Version == 0)
                return string.Empty;
            if (!TryReadPhy(binding, regs, chip, R.MiiControl, out ushort bmcr))
                return "phy unreadable";
            if ((bmcr & R.MiiControlPowerDown) == 0)
                return string.Empty;
            ushort wake = (ushort)((bmcr & ~R.MiiControlPowerDown) | R.MiiControlAutoNeg | R.MiiControlRestartAutoNeg);
            return WritePhy(binding, regs, chip, R.MiiControl, wake) ? "phy woken from power-down" : "phy power-up failed";
        }

        private static bool TryReadPhy(DeviceBinding binding, RegisterWindow regs, RealtekChip chip, ushort reg, out ushort value)
        {
            if (chip.PhyViaOcp)
            {
                uint ocp = (uint)(R.OcpStandardPhyBase + reg * 2);
                regs.Write32(R.GphyOcp, ocp << 15);
                for (int i = 0; i < PhyPolls; i++)
                {
                    binding.Delay(25);
                    uint v = regs.Read32(R.GphyOcp);
                    if ((v & 0x80000000u) != 0)
                    {
                        value = (ushort)v;
                        return true;
                    }
                }
            }
            else
            {
                regs.Write32(R.PhyAccess, (uint)(reg & 0x1F) << 16);
                for (int i = 0; i < PhyPolls; i++)
                {
                    binding.Delay(25);
                    uint v = regs.Read32(R.PhyAccess);
                    if ((v & 0x80000000u) != 0)
                    {
                        value = (ushort)v;
                        binding.Delay(20);
                        return true;
                    }
                }
            }
            value = 0;
            return false;
        }

        private static bool WritePhy(DeviceBinding binding, RegisterWindow regs, RealtekChip chip, ushort reg, ushort value)
        {
            ulong register = chip.PhyViaOcp ? R.GphyOcp : R.PhyAccess;
            uint command = chip.PhyViaOcp
                ? 0x80000000u | ((uint)(R.OcpStandardPhyBase + reg * 2) << 15) | value
                : 0x80000000u | ((uint)(reg & 0x1F) << 16) | value;
            regs.Write32(register, command);
            for (int i = 0; i < PhyPolls; i++)
            {
                binding.Delay(25);
                if ((regs.Read32(register) & 0x80000000u) == 0)
                {
                    binding.Delay(20);
                    return true;
                }
            }
            return false;
        }

        /// <summary>Receiver and transmitter off, interrupts masked, no more DMA.</summary>
        private static void Quiet(DeviceBinding binding, RegisterWindow regs, PciAccess pci)
        {
            regs.Write16(R.IntrMask, 0);
            regs.Write8(R.ChipCmd, 0);
            regs.Write16(R.IntrStatus, 0xFFFF);
            pci.EnableBusMastering(false);
            binding.Delay(100);
        }
    }
}
