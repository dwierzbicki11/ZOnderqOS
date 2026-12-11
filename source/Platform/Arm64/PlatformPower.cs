using System;
using System.Threading;
using Cosmos.Kernel.Boot.Limine;
using Cosmos.Kernel.Core.ARM64;

namespace ZonderqOS.Platform
{
    /// <summary>
    /// ARM64 power-state control (BCM2711 PM Watchdog reset on Raspberry Pi 4B,
    /// DTB/PSCI conduit reset &amp; power-off on QEMU virt and generic UEFI ARM64).
    ///
    /// Avoids executing unconditional HVC #0 on physical Raspberry Pi 4B where
    /// running at EL1 without an EL2 hypervisor faults with EC=0x00.
    /// </summary>
    public static unsafe class PlatformPower
    {
        private const ulong Bcm2711GicdBase = 0xFF841000UL;
        private const ulong Bcm2711PmBasePhys = 0xFE100000UL;
        private const ulong PmRstcOffset = 0x1CUL;
        private const ulong PmWdogOffset = 0x24UL;
        private const uint PmPassword = 0x5A000000u;
        private const uint PmRstcWrcfgFullReset = 0x00000020u;
        private const uint PmRstcWrcfgClr = 0xFFFFFFCFu;

        private const ulong PsciSystemOff = 0x84000008UL;
        private const ulong PsciSystemReset = 0x84000009UL;

        public static void Reboot()
        {
            if (IsBcm2711Platform())
            {
                RebootBcm2711Watchdog();
                return;
            }

            InvokePsci(PsciSystemReset);

            try
            {
                Cosmos.Kernel.System.Power.Reboot();
            }
            catch { }

            HaltForever();
        }

        /// <summary>
        /// Attempts to power off the machine. Returns false when the hardware has no
        /// software power-cut (e.g., Raspberry Pi 4B without PMIC cut) so callers can
        /// display a "safe to power off" screen and wait in WFI.
        /// </summary>
        public static bool TryPowerOff()
        {
            if (IsBcm2711Platform())
            {
                // Physical RPi4 has no software power-off rail cut and HVC #0 faults at EL1.
                return false;
            }

            InvokePsci(PsciSystemOff);
            return false;
        }

        /// <summary>
        /// Attempts clean power-off, then masks interrupts and parks the BSP in WFI.
        /// Used by fatal panic and recovery paths.
        /// </summary>
        public static void ShutdownOrHalt()
        {
            TryPowerOff();
            HaltForever();
        }

        private static bool IsBcm2711Platform()
        {
            try
            {
                AcpiGic.GicInfo* gic = AcpiGic.GetGicInfo();
                if (gic != null && gic->Found != 0 && gic->DistBase == Bcm2711GicdBase)
                    return true;
            }
            catch { }

            try
            {
                if (Limine.DTB.Response != null && Limine.DTB.Response->Address != null)
                {
                    var fdt = Arm64.Arm64FdtReader.Parse((byte*)Limine.DTB.Response->Address);
                    if (fdt.Valid && fdt.Compatible.IndexOf("brcm,bcm2711", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            catch { }

            return false;
        }

        private static void RebootBcm2711Watchdog()
        {
            ulong pmBase = Arm64.Arm64PageTableMapper.MapDeviceRange(Bcm2711PmBasePhys, 0x1000UL);
            if (pmBase != 0)
            {
                Arm64.Arm64NativeRegs.DisableIrqFiq();
                Arm64.Arm64NativeRegs.DsbSy();

                uint* pmRstc = (uint*)(pmBase + PmRstcOffset);
                uint* pmWdog = (uint*)(pmBase + PmWdogOffset);

                Volatile.Write(ref *pmWdog, PmPassword | 10u);
                uint cur = Volatile.Read(ref *pmRstc);
                Volatile.Write(ref *pmRstc, PmPassword | (cur & PmRstcWrcfgClr) | PmRstcWrcfgFullReset);
                Arm64.Arm64NativeRegs.DsbSy();
            }

            HaltForever();
        }

        private static void InvokePsci(ulong functionId)
        {
            bool useSmc = DetectPsciConduitIsSmc();
            Arm64.Arm64NativeRegs.DsbSy();
            if (useSmc)
                Arm64.Arm64NativeRegs.PsciSmc(functionId, 0, 0, 0);
            else
                Arm64.Arm64NativeRegs.PsciHvc(functionId, 0, 0, 0);
        }

        private static bool DetectPsciConduitIsSmc()
        {
            try
            {
                if (Limine.DTB.Response != null && Limine.DTB.Response->Address != null)
                {
                    var fdt = Arm64.Arm64FdtReader.Parse((byte*)Limine.DTB.Response->Address);
                    if (fdt.Valid)
                    {
                        if (string.Equals(fdt.PsciMethod, "smc", StringComparison.OrdinalIgnoreCase))
                            return true;
                        if (string.Equals(fdt.PsciMethod, "hvc", StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                }
            }
            catch { }

            // QEMU virt (ACPI / UEFI) exposes PSCI via HVC at EL1.
            return false;
        }

        private static void HaltForever()
        {
            Arm64.Arm64NativeRegs.DisableIrqFiq();
            Arm64.Arm64NativeRegs.DsbSy();
            while (true)
            {
                Arm64.Arm64NativeRegs.Wfi();
            }
        }
    }
}
