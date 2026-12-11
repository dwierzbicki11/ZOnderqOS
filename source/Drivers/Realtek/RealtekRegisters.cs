namespace ZonderqOS.Drivers.Realtek
{
    /// <summary>
    /// Register map of the Realtek RTL8101/8102/8105/8106/8107 (Fast Ethernet) and
    /// RTL8111/8168 (Gigabit) PCIe controllers, the family Linux drives with r8169.
    /// Offsets and bits follow Realtek's datasheets as Linux documents them.
    /// </summary>
    internal static class RealtekRegisters
    {
        public const ulong Mac0 = 0x00;              // station address, 6 bytes
        public const ulong Mar0 = 0x08;              // multicast filter, 8 bytes
        public const ulong TxDescStartLow = 0x20;
        public const ulong TxDescStartHigh = 0x24;
        public const ulong ChipCmd = 0x37;           // 8-bit
        public const ulong TxPoll = 0x38;            // 8-bit
        public const ulong IntrMask = 0x3C;          // 16-bit
        public const ulong IntrStatus = 0x3E;        // 16-bit, write 1 to clear
        public const ulong TxConfig = 0x40;
        public const ulong RxConfig = 0x44;
        public const ulong Cfg9346 = 0x50;           // 8-bit config lock
        public const ulong PhyAccess = 0x60;         // PHYAR
        public const ulong PhyStatus = 0x6C;         // 8-bit
        public const ulong GphyOcp = 0xB8;           // PHY access of the 8168g and later
        public const ulong RxMaxSize = 0xDA;         // 16-bit
        public const ulong CPlusCmd = 0xE0;          // 16-bit
        public const ulong IntrMitigate = 0xE2;      // 16-bit
        public const ulong RxDescStartLow = 0xE4;
        public const ulong RxDescStartHigh = 0xE8;
        public const ulong MaxTxPacketSize = 0xEC;   // 8-bit, 128-byte units
        public const ulong Misc = 0xF0;              // 8168e and later

        // RTL8139C+ (QEMU's rtl8139): same C+ rings, a few registers elsewhere.
        public const ulong TxPoll8139 = 0xD9;        // 8-bit
        public const ulong BasicModeStatus8139 = 0x64; // 16-bit, MII status
        public const ushort CPlusRxOn8139 = 1 << 1;
        public const ushort CPlusTxOn8139 = 1 << 0;
        public const ushort MiiStatusLink = 0x0004;

        public const byte ChipCmdReset = 0x10;
        public const byte ChipCmdRxEnable = 0x08;
        public const byte ChipCmdTxEnable = 0x04;

        public const byte TxPollNormalQueue = 0x40;

        public const ushort IntRxOk = 0x0001;
        public const ushort IntRxErr = 0x0002;
        public const ushort IntTxOk = 0x0004;
        public const ushort IntTxErr = 0x0008;
        public const ushort IntRxOverflow = 0x0010;
        public const ushort IntLinkChange = 0x0020;
        public const ushort IntRxFifoOver = 0x0040;
        public const ushort IntSystemError = 0x8000;

        public const uint TxDmaBurstUnlimited = 7u << 8;
        public const uint TxInterFrameGap = 3u << 24;
        public const uint TxAutoFifo = 1u << 7;

        public const uint RxFifoThresholdNone = 7u << 13;
        public const uint Rx128IntEnable = 1u << 15;
        public const uint RxMultiEnable = 1u << 14;
        public const uint RxEarlyOff = 1u << 11;
        public const uint RxDmaBurstUnlimited = 7u << 8;
        public const uint RxAcceptBroadcast = 0x08;
        public const uint RxAcceptMulticast = 0x04;
        public const uint RxAcceptMyPhys = 0x02;

        public const byte Cfg9346Unlock = 0xC0;
        public const byte Cfg9346Lock = 0x00;

        public const byte PhyStatusLink = 0x02;
        public const byte PhyStatusFullDuplex = 0x01;
        public const byte PhyStatus10 = 0x04;
        public const byte PhyStatus100 = 0x08;
        public const byte PhyStatus1000 = 0x10;

        public const ushort CPlusRxVlan = 1 << 6;
        public const ushort CPlusRxChecksum = 1 << 5;

        public const uint MiscRxdvGated = 1u << 19;

        // Descriptor opts1
        public const uint DescOwn = 1u << 31;
        public const uint DescRingEnd = 1u << 30;
        public const uint DescFirstFrag = 1u << 29;
        public const uint DescLastFrag = 1u << 28;
        public const uint DescSizeMask = 0x3FFF;
        public const uint RxStatusErrorSummary = 1u << 21;   // RxRES

        public const ushort MiiControl = 0;            // BMCR
        public const ushort MiiStatus = 1;             // BMSR
        public const ushort MiiControlPowerDown = 0x0800;
        public const ushort MiiControlAutoNeg = 0x1000;
        public const ushort MiiControlRestartAutoNeg = 0x0200;
        public const ushort OcpStandardPhyBase = 0xA400;
    }

    /// <summary>A chip of the family: what TxConfig's XID bits name, and how it is set up.</summary>
    internal sealed class RealtekChip
    {
        public int Version;          // Linux's RTL_GIGA_MAC_VER_xx, 0 when unknown
        public string Name;

        /// <summary>An RTL8139C+ in C+ mode (QEMU's rtl8139), not an r8169-family part.</summary>
        public bool Is8139;

        public RealtekChip(int version, string name)
        {
            Version = version;
            Name = name;
        }

        public static RealtekChip Rtl8139(uint txConfig)
        {
            return new RealtekChip(0, "RTL8139C+ (TxConfig 0x" + txConfig.ToString("x8") + ")") { Is8139 = true };
        }

        /// <summary>Same mask/value table as Linux's rtl8169_get_mac_version, first match wins.</summary>
        private static readonly int[] XidTable =
        {
            // mask, value, version
            0x7cf, 0x54b, 53, 0x7cf, 0x54a, 52, 0x7cf, 0x502, 51, 0x7cf, 0x541, 46,
            0x7cf, 0x5c8, 44, 0x7cf, 0x509, 42, 0x7cf, 0x4c0, 40,
            0x7c8, 0x488, 38, 0x7cf, 0x481, 36, 0x7cf, 0x480, 35,
            0x7c8, 0x2c8, 34, 0x7cf, 0x2c1, 32, 0x7c8, 0x2c0, 33,
            0x7cf, 0x281, 25, 0x7c8, 0x280, 26, 0x7cf, 0x28a, 28, 0x7cf, 0x28b, 31,
            0x7cf, 0x3c9, 23, 0x7cf, 0x3c8, 18, 0x7c8, 0x3c8, 24, 0x7cf, 0x3c0, 19,
            0x7cf, 0x3c2, 20, 0x7cf, 0x3c3, 21, 0x7c8, 0x3c0, 22,
            0x7c8, 0x380, 17, 0x7c8, 0x300, 11,
            0x7c8, 0x448, 39, 0x7c8, 0x440, 37, 0x7cf, 0x409, 29, 0x7c8, 0x408, 30,
            0x7cf, 0x349, 8, 0x7cf, 0x249, 8, 0x7cf, 0x348, 7, 0x7cf, 0x248, 7, 0x7cf, 0x240, 14,
            0x7c8, 0x348, 9, 0x7c8, 0x248, 9, 0x7c8, 0x340, 10,
        };

        public static RealtekChip FromTxConfig(uint txConfig, bool gigabit)
        {
            int xid = (int)((txConfig >> 20) & 0xfcf);
            int version = 0;
            for (int i = 0; i + 2 < XidTable.Length; i += 3)
            {
                if ((xid & XidTable[i]) == XidTable[i + 1])
                {
                    version = XidTable[i + 2];
                    break;
                }
            }

            // The Fast Ethernet parts of a gigabit design report its XID.
            if (!gigabit && version == 42) version = 43;
            if (!gigabit && version == 46) version = 48;
            return new RealtekChip(version, NameOf(version) + " (XID 0x" + xid.ToString("x3") + ")");
        }

        public static string NameOf(int v)
        {
            if (v >= 7 && v <= 9) return "RTL8102e";
            if (v == 10) return "RTL8101e";
            if (v == 11 || v == 17) return "RTL8168b/8111b";
            if (v == 14) return "RTL8401";
            if (v >= 18 && v <= 24) return "RTL8168c/8111c";
            if (v >= 25 && v <= 28 || v == 31) return "RTL8168d/8111d";
            if (v == 29 || v == 30) return "RTL8105e";
            if (v == 32 || v == 33) return "RTL8168e/8111e";
            if (v == 34) return "RTL8168evl/8111evl";
            if (v == 35 || v == 36) return "RTL8168f/8111f";
            if (v == 37) return "RTL8402";
            if (v == 38) return "RTL8411";
            if (v == 39) return "RTL8106e";
            if (v == 40 || v == 42) return "RTL8168g/8111g";
            if (v == 43) return "RTL8106eus";
            if (v == 44) return "RTL8411b";
            if (v == 46) return "RTL8168h/8111h";
            if (v == 48) return "RTL8107e";
            if (v == 51) return "RTL8168ep/8111ep";
            if (v == 52 || v == 53) return "RTL8168fp/RTL8117";
            return "unknown Realtek chip";
        }

        /// <summary>RxConfig before the accept bits, per version (Linux rtl_init_rxcfg).</summary>
        public uint RxConfigBase
        {
            get
            {
                if (Is8139)
                    return RealtekRegisters.RxFifoThresholdNone | RealtekRegisters.RxDmaBurstUnlimited;
                int v = Version;
                if (v >= 10 && v <= 17)
                    return RealtekRegisters.RxFifoThresholdNone | RealtekRegisters.RxDmaBurstUnlimited;
                if ((v >= 18 && v <= 24) || (v >= 34 && v <= 36) || v == 38)
                    return RealtekRegisters.Rx128IntEnable | RealtekRegisters.RxMultiEnable | RealtekRegisters.RxDmaBurstUnlimited;
                if (v >= 40 && v <= 53)
                    return RealtekRegisters.Rx128IntEnable | RealtekRegisters.RxMultiEnable |
                           RealtekRegisters.RxDmaBurstUnlimited | RealtekRegisters.RxEarlyOff;
                return RealtekRegisters.Rx128IntEnable | RealtekRegisters.RxDmaBurstUnlimited;
            }
        }

        /// <summary>The 8168evl and later (not the 8106e) want TxConfig's auto FIFO bit.</summary>
        public bool TxAutoFifo => Version >= 34 && Version != 39 && Version <= 53;

        /// <summary>The 8168g and later reach the PHY through GPHY_OCP; the 8168dp needs a gate this driver does not handle.</summary>
        public bool PhyViaOcp => Version >= 40;
        public bool PhyAccessUnsupported => Version == 28 || Version == 31;

        /// <summary>Chips from the 8168c on address 64-bit DMA; older ones need buffers below 4 GiB.</summary>
        public bool Dma64 => Version >= 18;

        /// <summary>The 8168e and later carry the MISC register and its RX gate.</summary>
        public bool HasMisc => Version >= 32;
    }
}
