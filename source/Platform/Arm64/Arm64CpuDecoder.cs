using System;
using System.Text;

namespace ZonderqOS.Platform.Arm64
{
    public sealed class Arm64MidrInfo
    {
        public byte Implementer;
        public byte Variant;
        public byte Architecture;
        public ushort PartNumber;
        public byte Revision;
        public string VendorName = "ARM";
        public string CoreName = "AArch64 Processor";
        public string RevisionTag = "r0p0";
    }

    public sealed class Arm64CacheTopology
    {
        public ulong L1InstructionBytes;
        public ulong L1DataBytes;
        public ulong L2UnifiedBytes;
        public ulong L3UnifiedBytes;
        public int CacheLineBytes;
    }

    /// <summary>
    /// Pure, hardware-independent ARMv8-A system register decoders (MIDR_EL1,
    /// ID_AA64ISAR0/1_EL1, ID_AA64PFR0_EL1, ID_AA64MMFR0/2_EL1, CLIDR_EL1,
    /// CCSIDR_EL1, CTR_EL0). Compiled into both the ARM64 kernel and host unit tests.
    /// </summary>
    public static class Arm64CpuDecoder
    {
        public static Arm64MidrInfo DecodeMidr(ulong midr)
        {
            byte impl = (byte)((midr >> 24) & 0xFFUL);
            byte variant = (byte)((midr >> 20) & 0xFUL);
            byte arch = (byte)((midr >> 16) & 0xFUL);
            ushort part = (ushort)((midr >> 4) & 0xFFFUL);
            byte rev = (byte)(midr & 0xFUL);

            return new Arm64MidrInfo
            {
                Implementer = impl,
                Variant = variant,
                Architecture = arch,
                PartNumber = part,
                Revision = rev,
                VendorName = ResolveImplementer(impl),
                CoreName = ResolvePartName(impl, part),
                RevisionTag = "r" + variant + "p" + rev
            };
        }

        public static string ResolveImplementer(byte implementer)
        {
            switch (implementer)
            {
                case 0x41: return "ARM";
                case 0x42: return "Broadcom";
                case 0x43: return "Cavium";
                case 0x44: return "DEC";
                case 0x46: return "Fujitsu";
                case 0x48: return "HiSilicon";
                case 0x49: return "Infineon";
                case 0x4D: return "Motorola";
                case 0x4E: return "NVIDIA";
                case 0x50: return "APM";
                case 0x51: return "Qualcomm";
                case 0x53: return "Samsung";
                case 0x56: return "Marvell";
                case 0x61: return "Apple";
                case 0x66: return "Faraday";
                case 0x69: return "Intel";
                case 0xC0: return "Ampere";
                default: return "ARM-Impl-0x" + implementer.ToString("X2");
            }
        }

        public static string ResolvePartName(byte implementer, ushort partNumber)
        {
            if (implementer == 0x41)
            {
                switch (partNumber)
                {
                    case 0xD03: return "Cortex-A53";
                    case 0xD04: return "Cortex-A35";
                    case 0xD05: return "Cortex-A55";
                    case 0xD06: return "Cortex-A65";
                    case 0xD07: return "Cortex-A57";
                    case 0xD08: return "Cortex-A72";
                    case 0xD09: return "Cortex-A73";
                    case 0xD0A: return "Cortex-A75";
                    case 0xD0B: return "Cortex-A76";
                    case 0xD0C: return "Neoverse-N1";
                    case 0xD0D: return "Cortex-A77";
                    case 0xD40: return "Neoverse-V1";
                    case 0xD41: return "Cortex-A78";
                    case 0xD44: return "Cortex-X1";
                    case 0xD46: return "Cortex-A510";
                    case 0xD47: return "Cortex-A710";
                    case 0xD49: return "Neoverse-N2";
                }
            }
            else if (implementer == 0x42)
            {
                switch (partNumber)
                {
                    case 0x100: return "Brahma-B53";
                    case 0x516: return "ThunderX2";
                }
            }
            else if (implementer == 0xC0 && partNumber == 0xAC3)
            {
                return "Ampere-1";
            }

            return "ARMv8-Part-0x" + partNumber.ToString("X3");
        }

        /// <summary>
        /// Decodes Linux-compatible ARM64 feature flags strictly from the bits set in
        /// ID_AA64PFR0_EL1, ID_AA64ISAR0_EL1, and ID_AA64ISAR1_EL1 (never fabricated).
        /// </summary>
        public static string DecodeIsaFeatures(ulong pfr0, ulong isar0, ulong isar1)
        {
            var sb = new StringBuilder(128);

            // ID_AA64PFR0_EL1
            int fp = SignExtend4((int)((pfr0 >> 16) & 0xFUL));
            int advSimd = SignExtend4((int)((pfr0 >> 20) & 0xFUL));
            uint sve = (uint)((pfr0 >> 32) & 0xFUL);
            if (fp >= 0) AppendFlag(sb, "fp");
            if (advSimd >= 0) AppendFlag(sb, "asimd");
            if (fp >= 1) AppendFlag(sb, "fphp");
            if (advSimd >= 1) AppendFlag(sb, "asimdhp");

            // ID_AA64ISAR0_EL1
            uint aes = (uint)((isar0 >> 4) & 0xFUL);
            uint sha1 = (uint)((isar0 >> 8) & 0xFUL);
            uint sha2 = (uint)((isar0 >> 12) & 0xFUL);
            uint crc32 = (uint)((isar0 >> 16) & 0xFUL);
            uint atomic = (uint)((isar0 >> 20) & 0xFUL);
            uint rdm = (uint)((isar0 >> 28) & 0xFUL);
            uint sha3 = (uint)((isar0 >> 32) & 0xFUL);
            uint sm3 = (uint)((isar0 >> 36) & 0xFUL);
            uint sm4 = (uint)((isar0 >> 40) & 0xFUL);
            uint dp = (uint)((isar0 >> 44) & 0xFUL);
            uint fhm = (uint)((isar0 >> 48) & 0xFUL);
            uint rndr = (uint)((isar0 >> 60) & 0xFUL);

            if (aes >= 1u) AppendFlag(sb, "aes");
            if (aes >= 2u) AppendFlag(sb, "pmull");
            if (sha1 >= 1u) AppendFlag(sb, "sha1");
            if (sha2 >= 1u) AppendFlag(sb, "sha2");
            if (crc32 >= 1u) AppendFlag(sb, "crc32");
            if (atomic >= 2u) AppendFlag(sb, "atomics");
            if (rdm >= 1u) AppendFlag(sb, "asimdrdm");
            if (sha3 >= 1u) AppendFlag(sb, "sha3");
            if (sm3 >= 1u) AppendFlag(sb, "sm3");
            if (sm4 >= 1u) AppendFlag(sb, "sm4");
            if (dp >= 1u) AppendFlag(sb, "asimddp");
            if (fhm >= 1u) AppendFlag(sb, "asimdfhm");
            if (sha2 >= 2u) AppendFlag(sb, "sha512");
            if (rndr >= 1u) AppendFlag(sb, "rng");

            // ID_AA64ISAR1_EL1
            uint dpb = (uint)(isar1 & 0xFUL);
            uint jscvt = (uint)((isar1 >> 12) & 0xFUL);
            uint fcma = (uint)((isar1 >> 16) & 0xFUL);
            uint lrcpc = (uint)((isar1 >> 20) & 0xFUL);
            uint sbExt = (uint)((isar1 >> 36) & 0xFUL);

            if (dpb >= 1u) AppendFlag(sb, "dcpop");
            if (jscvt >= 1u) AppendFlag(sb, "jscvt");
            if (fcma >= 1u) AppendFlag(sb, "fcma");
            if (lrcpc >= 1u) AppendFlag(sb, "lrcpc");
            if (sbExt >= 1u) AppendFlag(sb, "sb");
            if (sve >= 1u) AppendFlag(sb, "sve");

            return sb.Length > 0 ? sb.ToString() : "aarch64";
        }

        public static bool SupportsEl2Virtualization(ulong pfr0)
        {
            uint el2 = (uint)((pfr0 >> 8) & 0xFUL);
            return el2 != 0u;
        }

        public static int DecodePhysicalAddressBits(ulong mmfr0)
        {
            switch (mmfr0 & 0xFUL)
            {
                case 0x0: return 32;
                case 0x1: return 36;
                case 0x2: return 40;
                case 0x3: return 42;
                case 0x4: return 44;
                case 0x5: return 48;
                case 0x6: return 52;
                default: return 40;
            }
        }

        public static bool UsesCcidxFormat(ulong mmfr2)
        {
            uint ccidx = (uint)((mmfr2 >> 20) & 0xFUL);
            return ccidx >= 1u;
        }

        public static int DecodeCacheLineBytes(ulong ctrEl0)
        {
            int dminLine = (int)((ctrEl0 >> 16) & 0xFUL);
            int bytes = 4 << dminLine;
            return bytes >= 16 && bytes <= 512 ? bytes : 64;
        }

        /// <summary>
        /// Decodes cache size in bytes from CCSIDR_EL1 (supporting both ARMv8.0 legacy
        /// 32-bit format and ARMv8.3-CCIDX 64-bit format).
        /// </summary>
        public static ulong DecodeCcsidrBytes(ulong ccsidr, bool ccidx)
        {
            if (ccsidr == 0)
                return 0;

            int lineSizeExp = (int)(ccsidr & 0x7UL);
            ulong lineBytes = 1UL << (lineSizeExp + 4);
            ulong ways;
            ulong sets;

            if (ccidx)
            {
                ways = ((ccsidr >> 3) & 0x1FFFFFUL) + 1UL;
                sets = ((ccsidr >> 32) & 0xFFFFFFUL) + 1UL;
            }
            else
            {
                ways = ((ccsidr >> 3) & 0x3FFUL) + 1UL;
                sets = ((ccsidr >> 13) & 0x7FFFUL) + 1UL;
            }

            return lineBytes * ways * sets;
        }

        /// <summary>
        /// Walks CLIDR_EL1 cache levels (L1..L3) using a caller-supplied CCSIDR_EL1 reader
        /// delegate so the exact logic runs both on bare-metal ARM64 and in host unit tests.
        /// </summary>
        public static Arm64CacheTopology DecodeCacheTopology(
            ulong clidr,
            ulong ctrEl0,
            ulong mmfr2,
            Func<uint, ulong> readCcsidr)
        {
            var topo = new Arm64CacheTopology
            {
                CacheLineBytes = DecodeCacheLineBytes(ctrEl0)
            };

            if (readCcsidr == null)
                return topo;

            bool ccidx = UsesCcidxFormat(mmfr2);

            for (int level = 0; level < 3; level++)
            {
                uint ctype = (uint)((clidr >> (level * 3)) & 0x7UL);
                if (ctype == 0u)
                    break;

                // ctype: 1=I-only, 2=D-only, 3=Separate I+D, 4=Unified
                if (ctype == 1u || ctype == 3u)
                {
                    ulong ccsidrI = readCcsidr((uint)((level << 1) | 1));
                    ulong sizeI = DecodeCcsidrBytes(ccsidrI, ccidx);
                    if (level == 0) topo.L1InstructionBytes = sizeI;
                }

                if (ctype == 2u || ctype == 3u)
                {
                    ulong ccsidrD = readCcsidr((uint)(level << 1));
                    ulong sizeD = DecodeCcsidrBytes(ccsidrD, ccidx);
                    if (level == 0) topo.L1DataBytes = sizeD;
                    else if (level == 1) topo.L2UnifiedBytes += sizeD;
                    else if (level == 2) topo.L3UnifiedBytes += sizeD;
                }
                else if (ctype == 4u)
                {
                    ulong ccsidrU = readCcsidr((uint)(level << 1));
                    ulong sizeU = DecodeCcsidrBytes(ccsidrU, ccidx);
                    if (level == 0) topo.L1DataBytes = sizeU;
                    else if (level == 1) topo.L2UnifiedBytes = sizeU;
                    else if (level == 2) topo.L3UnifiedBytes = sizeU;
                }
            }

            return topo;
        }

        private static int SignExtend4(int nibble)
        {
            return (nibble & 0x8) != 0 ? nibble | unchecked((int)0xFFFFFFF0) : nibble;
        }

        private static void AppendFlag(StringBuilder sb, string flag)
        {
            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(flag);
        }
    }
}
