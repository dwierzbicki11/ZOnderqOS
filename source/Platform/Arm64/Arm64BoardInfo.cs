using System;
using Cosmos.Kernel.Boot.Limine;
using Cosmos.Kernel.Core.ARM64;

namespace ZonderqOS.Platform.Arm64
{
    public enum Arm64BoardKind
    {
        Unknown = 0,
        QemuVirt = 1,
        RaspberryPi4 = 2,
        GenericUefi = 3
    }

    /// <summary>
    /// Runtime ARM64 board identification using only public Cosmos 3.0.100 data:
    /// ACPI MADT GIC info (AcpiGic), the Limine DTB response, and the Limine RSDP response.
    /// Never touches board-specific MMIO before the board has been identified.
    /// </summary>
    public static unsafe class Arm64BoardInfo
    {
        public const ulong Bcm2711GicdBase = 0xFF841000UL;
        public const ulong QemuVirtGicdBase = 0x08000000UL;

        private static bool s_detected;
        private static Arm64BoardKind s_kind;
        private static Arm64FdtSummary s_fdt = new Arm64FdtSummary();
        private static bool s_acpiPresent;
        private static bool s_gicFound;
        private static byte s_gicVersion;
        private static ulong s_gicDistBase;
        private static ulong s_gicRedistBase;
        private static ulong s_gicCpuIfBase;
        private static bool s_itsFound;
        private static ulong s_itsBase;

        public static Arm64BoardKind Kind { get { Detect(); return s_kind; } }
        public static bool IsBcm2711 { get { Detect(); return s_kind == Arm64BoardKind.RaspberryPi4; } }
        public static bool IsQemuVirt { get { Detect(); return s_kind == Arm64BoardKind.QemuVirt; } }
        public static bool AcpiPresent { get { Detect(); return s_acpiPresent; } }
        public static bool DeviceTreePresent { get { Detect(); return s_fdt.Valid; } }
        public static Arm64FdtSummary DeviceTree { get { Detect(); return s_fdt; } }
        public static bool GicFound { get { Detect(); return s_gicFound; } }
        public static byte GicVersion { get { Detect(); return s_gicVersion; } }
        public static ulong GicDistributorBase { get { Detect(); return s_gicDistBase; } }
        public static ulong GicRedistributorBase { get { Detect(); return s_gicRedistBase; } }
        public static ulong GicCpuInterfaceBase { get { Detect(); return s_gicCpuIfBase; } }
        public static bool GicItsFound { get { Detect(); return s_itsFound; } }
        public static ulong GicItsBase { get { Detect(); return s_itsBase; } }

        public static string FirmwareInterface
        {
            get
            {
                Detect();
                if (s_acpiPresent && s_fdt.Valid) return "UEFI + ACPI + DTB";
                if (s_acpiPresent) return "UEFI + ACPI";
                if (s_fdt.Valid) return "DTB";
                return "unknown";
            }
        }

        public static string BoardName
        {
            get
            {
                Detect();
                if (!string.IsNullOrEmpty(s_fdt.Model))
                    return s_fdt.Model;
                switch (s_kind)
                {
                    case Arm64BoardKind.RaspberryPi4: return "Raspberry Pi 4 (BCM2711)";
                    case Arm64BoardKind.QemuVirt: return "QEMU virt";
                    case Arm64BoardKind.GenericUefi: return "Generic UEFI ARM64";
                    default: return "Unknown ARM64 board";
                }
            }
        }

        public static void Detect()
        {
            if (s_detected)
                return;
            s_detected = true;

            try
            {
                s_acpiPresent = Limine.Rsdp.Response != null && Limine.Rsdp.Response->Address != null;
            }
            catch { s_acpiPresent = false; }

            try
            {
                AcpiGic.GicInfo* gic = AcpiGic.GetGicInfo();
                if (gic != null && gic->Found != 0)
                {
                    s_gicFound = true;
                    s_gicVersion = gic->Version;
                    s_gicDistBase = gic->DistBase;
                    s_gicRedistBase = gic->RedistBase;
                    s_gicCpuIfBase = gic->CpuIfBase;
                    s_itsFound = gic->ItsFound != 0;
                    s_itsBase = gic->ItsBase;
                }
            }
            catch { s_gicFound = false; }

            try
            {
                if (Limine.DTB.Response != null && Limine.DTB.Response->Address != null)
                    s_fdt = Arm64FdtReader.Parse((byte*)Limine.DTB.Response->Address);
            }
            catch { s_fdt = new Arm64FdtSummary(); }

            s_kind = Classify();
        }

        private static Arm64BoardKind Classify()
        {
            string compat = s_fdt.Compatible ?? string.Empty;
            if ((s_gicFound && s_gicDistBase == Bcm2711GicdBase) ||
                compat.IndexOf("brcm,bcm2711", StringComparison.OrdinalIgnoreCase) >= 0)
                return Arm64BoardKind.RaspberryPi4;

            if ((s_gicFound && s_gicDistBase == QemuVirtGicdBase) ||
                compat.IndexOf("linux,dummy-virt", StringComparison.OrdinalIgnoreCase) >= 0)
                return Arm64BoardKind.QemuVirt;

            if (s_acpiPresent || s_fdt.Valid)
                return Arm64BoardKind.GenericUefi;

            return Arm64BoardKind.Unknown;
        }
    }
}
