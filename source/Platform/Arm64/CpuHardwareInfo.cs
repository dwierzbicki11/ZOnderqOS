using System;
using Cosmos.Kernel.System.Diagnostics;
using ZonderqOS.Platform.Arm64;

namespace ZonderqOS.Platform
{
    /// <summary>
    /// ARM64 CPU discovery from real ARMv8-A system registers (MIDR_EL1, ID_AA64*,
    /// CLIDR/CCSIDR, CTR_EL0), board identification and, on Raspberry Pi 4, the
    /// VideoCore mailbox clock rates. This file is compiled only for the ARM64
    /// Cosmos target. The GUI consumes the same CpuHardwareInfo contract on both
    /// architectures and never needs to reference x86 intrinsics or ARCH_* symbols.
    /// </summary>
    public sealed class CpuHardwareInfo
    {
        public string Architecture = "ARM64";
        public string Vendor = "ARM";
        public string Brand = "AArch64 Processor";
        public string Features = "AArch64";
        public int Family;
        public int Model;
        public int Stepping;
        public int PhysicalCores;
        public int LogicalProcessors;
        public int ThreadsPerCore = 1;
        public int SmtMaskWidth;
        public int BaseMHz;
        public int MaxMHz;
        public int BusMHz;
        public ulong L1Bytes;
        public ulong L2Bytes;
        public ulong L3Bytes;
        public bool HypervisorPresent;
        public bool VirtualizationSupported;
        public bool CpuidAvailable;
        public bool X2ApicSupported;
        public bool SmtSupported;
        public int MadtCpuCount;
        public int EnabledCpuCount;
        public int BspApicId = -1;
        public string ApicMode = "GIC";
        public string TopologySource = "FDT/MPIDR";

        // ARM64-specific detail (extra fields; the shared contract above is unchanged).
        public ulong Midr;
        public ulong Mpidr;
        public string CoreName = string.Empty;
        public string RevisionTag = string.Empty;
        public string BoardName = string.Empty;
        public int PhysicalAddressBits;
        public int CacheLineBytes;
        public ulong L1InstructionBytes;
        public ulong L1DataBytes;
        public int FirmwareCpuCount;

        private static CpuHardwareInfo cachedInfo;
        private static int cachedCpuCount = -1;

        public static CpuHardwareInfo Detect()
        {
            int managedCpuCount = 1;

            try
            {
                managedCpuCount = Math.Max(1, (int)SchedulerInfo.CpuCount);
            }
            catch
            {
                managedCpuCount = 1;
            }

            if (cachedInfo != null && cachedCpuCount == managedCpuCount)
                return cachedInfo;

            CpuHardwareInfo info = new CpuHardwareInfo();

            // Cosmos ARM64 currently exposes the scheduler-managed CPU count.
            // Do not pretend firmware-described cores are online until the HAL
            // actually brings secondary processors up (no SMP in ZonderqOS).
            info.PhysicalCores = managedCpuCount;
            info.LogicalProcessors = managedCpuCount;
            info.ThreadsPerCore = 1;

            try { FillFromSystemRegisters(info); } catch { }
            try { FillFromBoard(info); } catch { }

            cachedCpuCount = managedCpuCount;
            cachedInfo = info;
            return info;
        }

        private static void FillFromSystemRegisters(CpuHardwareInfo info)
        {
            ulong midr = Arm64NativeRegs.ReadMidrEl1();
            info.Midr = midr;
            info.Mpidr = Arm64NativeRegs.ReadMpidrEl1();
            info.CpuidAvailable = midr != 0;

            Arm64MidrInfo m = Arm64CpuDecoder.DecodeMidr(midr);
            info.Vendor = m.VendorName;
            info.CoreName = m.CoreName;
            info.RevisionTag = m.RevisionTag;
            info.Family = m.Architecture;
            info.Model = m.PartNumber;
            info.Stepping = m.Revision;

            ulong pfr0 = Arm64NativeRegs.ReadIdAa64Pfr0El1();
            ulong isar0 = Arm64NativeRegs.ReadIdAa64Isar0El1();
            ulong isar1 = Arm64NativeRegs.ReadIdAa64Isar1El1();
            ulong mmfr0 = Arm64NativeRegs.ReadIdAa64Mmfr0El1();
            ulong mmfr2 = Arm64NativeRegs.ReadIdAa64Mmfr2El1();
            info.Features = Arm64CpuDecoder.DecodeIsaFeatures(pfr0, isar0, isar1);
            info.VirtualizationSupported = Arm64CpuDecoder.SupportsEl2Virtualization(pfr0);
            info.PhysicalAddressBits = Arm64CpuDecoder.DecodePhysicalAddressBits(mmfr0);

            ulong clidr = Arm64NativeRegs.ReadClidrEl1();
            ulong ctr = Arm64NativeRegs.ReadCtrEl0();
            Arm64CacheTopology caches = Arm64CpuDecoder.DecodeCacheTopology(clidr, ctr, mmfr2, ReadCcsidr);
            info.CacheLineBytes = caches.CacheLineBytes;
            info.L1InstructionBytes = caches.L1InstructionBytes;
            info.L1DataBytes = caches.L1DataBytes;
            info.L1Bytes = caches.L1InstructionBytes + caches.L1DataBytes;
            info.L2Bytes = caches.L2UnifiedBytes;
            info.L3Bytes = caches.L3UnifiedBytes;

            // Generic Timer frequency is the only architected "bus" clock on ARM64.
            ulong cntfrq = Arm64NativeRegs.ReadCntFrqEl0();
            info.BusMHz = (int)(cntfrq / 1000000UL);
        }

        private static ulong ReadCcsidr(uint csselr)
        {
            return Arm64NativeRegs.ReadCcsidrEl1(csselr);
        }

        private static void FillFromBoard(CpuHardwareInfo info)
        {
            info.BoardName = Arm64BoardInfo.BoardName;
            info.FirmwareCpuCount = Arm64BoardInfo.DeviceTree.CpuNodeCount;
            info.HypervisorPresent = Arm64BoardInfo.IsQemuVirt;

            if (Arm64BoardInfo.IsBcm2711)
            {
                info.Brand = "Broadcom BCM2711 " + info.CoreName + " " + info.RevisionTag + " (" + info.BoardName + ")";
                if (Bcm2711Mailbox.IsAvailable)
                {
                    info.BaseMHz = (int)(Bcm2711Mailbox.ArmClockHz / 1000000u);
                    info.MaxMHz = (int)(Bcm2711Mailbox.ArmMaxClockHz / 1000000u);
                }
            }
            else
            {
                info.Brand = info.Vendor + " " + info.CoreName + " " + info.RevisionTag + " (" + info.BoardName + ")";
            }
        }
    }
}
