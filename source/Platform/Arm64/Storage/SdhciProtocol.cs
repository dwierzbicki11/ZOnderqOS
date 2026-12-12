using System;

namespace ZonderqOS.Platform.Arm64.Storage
{
    public enum SdhciResponseType
    {
        None = 0,
        R1 = 1,
        R1b = 2,
        R2 = 3,
        R3 = 4,
        R6 = 5,
        R7 = 6
    }

    public sealed class SdhciCidInfo
    {
        public byte ManufacturerId;
        public string ProductName = string.Empty;
        public uint SerialNumber;
    }

    /// <summary>
    /// Pure SDHCI v3.0 protocol and BCM2711 Arasan EMMC2 helper functions:
    /// register offsets, 32-bit aligned RMW helpers (Arasan EMMC2 requires 32-bit MMIO),
    /// command/transfer-mode word builder, clock divider math, and CSD/CID decoders.
    /// Compiled into both the ARM64 kernel and Arm64PlatformSmoke host tests.
    /// </summary>
    public static class SdhciProtocol
    {
        // SDHCI v3.0 register offsets (all 32-bit aligned)
        public const ulong RegArg2 = 0x00UL;
        public const ulong RegBlkSizeCount = 0x04UL;
        public const ulong RegArg1 = 0x08UL;
        public const ulong RegCmdTm = 0x0CUL;
        public const ulong RegResp0 = 0x10UL;
        public const ulong RegResp1 = 0x14UL;
        public const ulong RegResp2 = 0x18UL;
        public const ulong RegResp3 = 0x1CUL;
        public const ulong RegData = 0x20UL;
        public const ulong RegPresentState = 0x24UL;
        public const ulong RegHostCtrlPower = 0x28UL;
        public const ulong RegClockTimeoutReset = 0x2CUL;
        public const ulong RegIntStatus = 0x30UL;
        public const ulong RegIntStatusEnable = 0x34UL;
        public const ulong RegIntSignalEnable = 0x38UL;
        public const ulong RegCapabilities0 = 0x40UL;
        public const ulong RegSlotIntVersion = 0xFCUL;

        // PRESENT_STATE bits
        public const uint PresentCmdInhibit = 1u << 0;
        public const uint PresentDatInhibit = 1u << 1;
        public const uint PresentCardInserted = 1u << 16;
        public const uint PresentWriteProtectPin = 1u << 19; // 1 = writable, 0 = write-protected on SDHCI

        // INT_STATUS bits
        public const uint IntCmdComplete = 1u << 0;
        public const uint IntTransferComplete = 1u << 1;
        public const uint IntBufWriteReady = 1u << 4;
        public const uint IntBufReadReady = 1u << 5;
        public const uint IntErrorMask = 0xFFFF8000u;

        // CLOCK_TIMEOUT_RESET (0x2C) bits
        public const uint ClkInternalEnable = 1u << 0;
        public const uint ClkInternalStable = 1u << 1;
        public const uint ClkSdEnable = 1u << 2;
        public const uint ResetAll = 1u << 24;
        public const uint ResetCmd = 1u << 25;
        public const uint ResetDat = 1u << 26;

        // HOST_CTRL_POWER (0x28) bits
        public const uint HostCtrl4BitBus = 1u << 1;
        public const uint HostCtrlHighSpeed = 1u << 2;
        public const uint PowerBusOn = 1u << 8;
        public const uint PowerVoltage33V = 0x7u << 9;

        /// <summary>Replaces byte lane (0..3) inside a 32-bit MMIO word.</summary>
        public static uint UpdateByteInWord(uint word, int byteLane, byte value)
        {
            int shift = (byteLane & 3) * 8;
            return (word & ~(0xFFu << shift)) | ((uint)value << shift);
        }

        /// <summary>Replaces 16-bit halfword lane (0 or 1) inside a 32-bit MMIO word.</summary>
        public static uint UpdateHalfwordInWord(uint word, int halfLane, ushort value)
        {
            int shift = (halfLane & 1) * 16;
            return (word & ~(0xFFFFu << shift)) | ((uint)value << shift);
        }

        /// <summary>
        /// Builds the combined 32-bit Transfer Mode (low 16) + Command (high 16) word
        /// written atomically to offset 0x0C on BCM2711 Arasan EMMC2.
        /// </summary>
        public static uint BuildCommandWord(
            byte cmdIndex,
            SdhciResponseType respType,
            bool isData = false,
            bool isRead = false,
            bool multiBlock = false,
            bool blockCountEnable = false,
            bool autoCmd12 = false)
        {
            uint tm = 0u;
            if (isData)
            {
                if (blockCountEnable) tm |= 1u << 1;
                if (autoCmd12) tm |= 1u << 2;
                if (isRead) tm |= 1u << 4;
                if (multiBlock) tm |= 1u << 5;
            }

            uint cmd = ((uint)(cmdIndex & 0x3Fu)) << 8;
            if (isData)
                cmd |= 1u << 5; // DATA_PRESENT

            switch (respType)
            {
                case SdhciResponseType.None:
                    break;
                case SdhciResponseType.R1:
                case SdhciResponseType.R6:
                case SdhciResponseType.R7:
                    cmd |= 0x02u | (1u << 3) | (1u << 4); // 48-bit + CRC + Index check
                    break;
                case SdhciResponseType.R1b:
                    cmd |= 0x03u | (1u << 3) | (1u << 4); // 48-bit busy + CRC + Index check
                    break;
                case SdhciResponseType.R2:
                    cmd |= 0x01u | (1u << 3);             // 136-bit + CRC check
                    break;
                case SdhciResponseType.R3:
                    cmd |= 0x02u;                         // 48-bit, no CRC/Index check (OCR)
                    break;
            }

            return (cmd << 16) | tm;
        }

        /// <summary>
        /// Computes the SDHCI v3.0 10-bit divided clock field for register 0x2C (low 16 bits):
        /// SDCLK = baseClockHz / (2 * div), or baseClockHz when div == 0.
        /// Returns bits ready to OR with timeout control (high 16 bits), with INT_CLK_EN set.
        /// </summary>
        public static uint ComputeClockControlLow16(uint baseClockHz, uint targetHz)
        {
            if (baseClockHz == 0u || targetHz == 0u)
                return ClkInternalEnable;

            uint div = 0u;
            if (baseClockHz > targetHz)
            {
                // Ceiling division of baseClockHz / (2 * targetHz)
                ulong denom = 2UL * targetHz;
                ulong d = (baseClockHz + denom - 1UL) / denom;
                if (d < 1UL) d = 1UL;
                if (d > 1023UL) d = 1023UL;
                div = (uint)d;
            }

            uint divLo = (div & 0xFFu) << 8;
            uint divHi = ((div >> 8) & 0x03u) << 6;
            return divLo | divHi | ClkInternalEnable;
        }

        /// <summary>
        /// Decodes SD card capacity in 512-byte sectors from SDHCI RESP[0..3] after CMD9.
        /// SDHCI hardware strips CRC7 + end bit (CSD[7:0]), placing CSD[127:8] into:
        ///   r3[23:0]  = CSD[127:104]   (CSD_STRUCTURE [127:126] -> r3[23:22])
        ///   r2[31:0]  = CSD[103:72]    (v1 READ_BL_LEN [83:80] -> r2[11:8]; v1 C_SIZE[11:10] -> r2[1:0])
        ///   r1[31:0]  = CSD[71:40]     (v2 C_SIZE [69:48] -> r1[29:8]; v1 C_SIZE[9:0] -> r1[31:22]; v1 C_SIZE_MULT [49:47] -> r1[9:7])
        ///   r0[31:0]  = CSD[39:8]
        /// </summary>
        public static ulong ParseCsdSectorCount(uint r3, uint r2, uint r1, uint r0)
        {
            uint csdStructure = (r3 >> 22) & 0x3u;
            if (csdStructure == 1u)
            {
                // CSD Version 2.0 (SDHC / SDXC): C_SIZE = CSD[69:48] -> r1[29:8]
                ulong cSize = (r1 >> 8) & 0x3FFFFFUL;
                return (cSize + 1UL) * 1024UL;
            }
            if (csdStructure == 0u)
            {
                // CSD Version 1.0 (SDSC)
                int readBlLen = (int)((r2 >> 8) & 0xFu);
                if (readBlLen < 9 || readBlLen > 11)
                    return 0UL;
                ulong cSize = ((ulong)(r2 & 0x3u) << 10) | ((r1 >> 22) & 0x3FFu);
                int cSizeMult = (int)((r1 >> 7) & 0x7u);
                ulong mult = 1UL << (cSizeMult + 2);
                ulong blockLen = 1UL << readBlLen;
                ulong totalBytes = (cSize + 1UL) * mult * blockLen;
                return totalBytes / 512UL;
            }

            return 0UL;
        }

        /// <summary>
        /// Decodes SD CID manufacturer ID, 5-char product name, and serial number from
        /// SDHCI RESP[0..3] after CMD2 (shifted down by 8 bits vs raw 128-bit CID).
        /// </summary>
        public static SdhciCidInfo ParseCidInfo(uint r3, uint r2, uint r1, uint r0)
        {
            byte mid = (byte)((r3 >> 16) & 0xFFu);
            char[] pnm = new char[5];
            pnm[0] = SanitizeAscii((byte)(r2 >> 24));
            pnm[1] = SanitizeAscii((byte)(r2 >> 16));
            pnm[2] = SanitizeAscii((byte)(r2 >> 8));
            pnm[3] = SanitizeAscii((byte)r2);
            pnm[4] = SanitizeAscii((byte)(r1 >> 24));
            uint psn = ((r1 & 0xFFFFu) << 16) | (r0 >> 16);

            return new SdhciCidInfo
            {
                ManufacturerId = mid,
                ProductName = new string(pnm).Trim(),
                SerialNumber = psn
            };
        }

        private static char SanitizeAscii(byte b)
        {
            return b >= 32 && b < 127 ? (char)b : ' ';
        }
    }
}
