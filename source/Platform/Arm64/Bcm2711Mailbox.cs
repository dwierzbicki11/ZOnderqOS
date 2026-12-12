using System.Threading;

namespace ZonderqOS.Platform.Arm64
{
    /// <summary>
    /// BCM2711 VideoCore property mailbox (channel 8) at 0xFE00B880.
    /// Only usable after Arm64BoardInfo.IsBcm2711 is confirmed. The 16-byte aligned
    /// message buffer lives in the kernel image, is cleaned/invalidated around every
    /// transaction (the VideoCore is not coherent with the Cortex-A72 caches), and is
    /// passed by its legacy VC bus alias 0xC0000000 | pa.
    /// </summary>
    public static unsafe class Bcm2711Mailbox
    {
        private const ulong MailboxPhys = 0xFE00B880UL;
        private const ulong RegRead = 0x00;
        private const ulong RegStatus = 0x18;
        private const ulong RegWrite = 0x20;
        private const uint StatusFull = 0x80000000u;
        private const uint StatusEmpty = 0x40000000u;
        private const uint PropertyChannel = 8u;
        private const uint RequestCode = 0x00000000u;
        private const uint ResponseSuccess = 0x80000000u;
        private const ulong MaxBufferPhys = 0x3C000000UL;

        public const uint TagFirmwareRevision = 0x00000001u;
        public const uint TagBoardModel = 0x00010001u;
        public const uint TagBoardRevision = 0x00010002u;
        public const uint TagBoardSerial = 0x00010004u;
        public const uint TagArmMemory = 0x00010005u;
        public const uint TagVcMemory = 0x00010006u;
        public const uint TagGetClockRate = 0x00030002u;
        public const uint TagGetMaxClockRate = 0x00030004u;
        public const uint TagGetTemperature = 0x00030006u;
        public const uint TagGetMaxTemperature = 0x0003000Au;
        public const uint TagGetThrottled = 0x00030046u;

        public const uint ClockEmmc = 1u;
        public const uint ClockArm = 3u;
        public const uint ClockCore = 4u;
        public const uint ClockEmmc2 = 12u;

        private struct MessageBuffer { public fixed uint Words[64 + 4]; }
        private static MessageBuffer s_buffer;

        private static bool s_probed;
        private static bool s_available;
        private static ulong s_regs;
        private static string s_lastError = string.Empty;

        // Cached static board data
        private static bool s_staticLoaded;
        private static uint s_firmwareRevision;
        private static uint s_boardRevision;
        private static ulong s_boardSerial;
        private static uint s_armMemBase, s_armMemSize, s_vcMemBase, s_vcMemSize;
        private static uint s_armClockHz, s_armMaxClockHz, s_emmc2ClockHz;

        public static bool IsAvailable { get { Probe(); return s_available; } }
        public static string LastError => s_lastError;
        public static uint FirmwareRevision { get { LoadStatic(); return s_firmwareRevision; } }
        public static uint BoardRevision { get { LoadStatic(); return s_boardRevision; } }
        public static ulong BoardSerial { get { LoadStatic(); return s_boardSerial; } }
        public static uint ArmMemoryBase { get { LoadStatic(); return s_armMemBase; } }
        public static uint ArmMemorySize { get { LoadStatic(); return s_armMemSize; } }
        public static uint VcMemoryBase { get { LoadStatic(); return s_vcMemBase; } }
        public static uint VcMemorySize { get { LoadStatic(); return s_vcMemSize; } }
        public static uint ArmClockHz { get { LoadStatic(); return s_armClockHz; } }
        public static uint ArmMaxClockHz { get { LoadStatic(); return s_armMaxClockHz; } }
        public static uint Emmc2ClockHz { get { LoadStatic(); return s_emmc2ClockHz; } }

        private static void Probe()
        {
            if (s_probed)
                return;
            s_probed = true;

            if (!Arm64BoardInfo.IsBcm2711)
            {
                s_lastError = "not a BCM2711 board";
                return;
            }

            if (!Arm64PageTableMapper.EnsureBcm2711PeripheralWindowMapped())
            {
                s_lastError = "BCM2711 MMIO window could not be mapped";
                return;
            }

            s_regs = Arm64PageTableMapper.HhdmOffset + MailboxPhys;
            s_available = s_regs != MailboxPhys;
            if (!s_available)
                s_lastError = "HHDM offset unavailable";
        }

        private static void LoadStatic()
        {
            if (s_staticLoaded)
                return;
            s_staticLoaded = true;
            if (!IsAvailable)
                return;

            TryGetU32(TagFirmwareRevision, out s_firmwareRevision);
            TryGetU32(TagBoardRevision, out s_boardRevision);
            if (TryGetTwoU32(TagBoardSerial, 0, 0, out uint lo, out uint hi))
                s_boardSerial = ((ulong)hi << 32) | lo;
            TryGetTwoU32(TagArmMemory, 0, 0, out s_armMemBase, out s_armMemSize);
            TryGetTwoU32(TagVcMemory, 0, 0, out s_vcMemBase, out s_vcMemSize);
            if (TryGetTwoU32(TagGetClockRate, ClockArm, 0, out _, out uint armHz)) s_armClockHz = armHz;
            if (TryGetTwoU32(TagGetMaxClockRate, ClockArm, 0, out _, out uint armMax)) s_armMaxClockHz = armMax;
            if (TryGetTwoU32(TagGetClockRate, ClockEmmc2, 0, out _, out uint emmcHz)) s_emmc2ClockHz = emmcHz;
        }

        /// <summary>SoC temperature in millidegrees Celsius (live).</summary>
        public static bool TryGetTemperatureMilliC(out uint milliC)
        {
            milliC = 0;
            if (!TryGetTwoU32(TagGetTemperature, 0, 0, out _, out uint v))
                return false;
            milliC = v;
            return true;
        }

        public static bool TryGetMaxTemperatureMilliC(out uint milliC)
        {
            milliC = 0;
            if (!TryGetTwoU32(TagGetMaxTemperature, 0, 0, out _, out uint v))
                return false;
            milliC = v;
            return true;
        }

        /// <summary>
        /// Throttling state (live). Bit 0 under-voltage now, 1 ARM freq capped, 2 throttled,
        /// 3 soft temp limit; bits 16..19 the same conditions "has occurred" (sticky).
        /// </summary>
        public static bool TryGetThrottled(out uint flags)
        {
            flags = 0;
            // Request value 0: do not clear sticky bits.
            if (!TryGetTwoU32(TagGetThrottled, 0, 0, out uint v, out _))
                return false;
            flags = v;
            return true;
        }

        public static bool TryGetClockRate(uint clockId, out uint hz)
        {
            hz = 0;
            if (!TryGetTwoU32(TagGetClockRate, clockId, 0, out _, out uint v))
                return false;
            hz = v;
            return true;
        }

        private static bool TryGetU32(uint tag, out uint value)
        {
            value = 0;
            if (!TryGetTwoU32(tag, 0, 0, out uint v0, out _))
                return false;
            value = v0;
            return true;
        }

        /// <summary>One-tag property request with an 8-byte value buffer.</summary>
        private static bool TryGetTwoU32(uint tag, uint in0, uint in1, out uint out0, out uint out1)
        {
            out0 = 0;
            out1 = 0;
            if (!IsAvailable)
                return false;

            fixed (uint* raw = s_buffer.Words)
            {
                uint* msg = (uint*)(((ulong)raw + 15UL) & ~15UL);
                const int words = 8;
                msg[0] = words * 4u;        // total size
                msg[1] = RequestCode;
                msg[2] = tag;
                msg[3] = 8u;                // value buffer size
                msg[4] = 0u;                // request/response indicator
                msg[5] = in0;
                msg[6] = in1;
                msg[7] = 0u;                // end tag

                ulong va = (ulong)msg;
                ulong pa = Arm64NativeRegs.VaToPa(va);
                if (pa == 0 || pa + words * 4u > MaxBufferPhys)
                {
                    s_lastError = "mailbox buffer not in VC-addressable RAM";
                    return false;
                }

                CleanInvalidate(va, words * 4u);

                uint busAddr = 0xC0000000u | (uint)pa;
                uint* status = (uint*)(s_regs + RegStatus);
                uint* write = (uint*)(s_regs + RegWrite);
                uint* read = (uint*)(s_regs + RegRead);

                if (!WaitWhileStatus(status, StatusFull))
                {
                    s_lastError = "mailbox write timeout";
                    return false;
                }
                Volatile.Write(ref *write, (busAddr & ~0xFu) | PropertyChannel);

                bool got = false;
                for (int attempt = 0; attempt < 16 && !got; attempt++)
                {
                    if (!WaitWhileStatus(status, StatusEmpty))
                    {
                        s_lastError = "mailbox read timeout";
                        return false;
                    }
                    uint resp = Volatile.Read(ref *read);
                    if ((resp & 0xFu) == PropertyChannel && (resp & ~0xFu) == (busAddr & ~0xFu))
                        got = true;
                }
                if (!got)
                {
                    s_lastError = "mailbox response mismatch";
                    return false;
                }

                CleanInvalidate(va, words * 4u);
                if (Volatile.Read(ref msg[1]) != ResponseSuccess)
                {
                    s_lastError = "mailbox request rejected";
                    return false;
                }
                if ((Volatile.Read(ref msg[4]) & 0x80000000u) == 0)
                {
                    s_lastError = "tag 0x" + tag.ToString("X8") + " not answered";
                    return false;
                }

                out0 = msg[5];
                out1 = msg[6];
                return true;
            }
        }

        private static bool WaitWhileStatus(uint* status, uint bit)
        {
            ulong freq = Arm64NativeRegs.ReadCntFrqEl0();
            ulong start = Arm64NativeRegs.ReadCntPctEl0();
            ulong limit = freq != 0 ? freq / 5UL : 10000000UL;   // 200 ms
            while ((Volatile.Read(ref *status) & bit) != 0)
            {
                if (Arm64NativeRegs.ReadCntPctEl0() - start > limit)
                    return false;
            }
            return true;
        }

        private static void CleanInvalidate(ulong va, uint bytes)
        {
            ulong end = va + bytes;
            for (ulong line = va & ~63UL; line < end; line += 64UL)
                Arm64NativeRegs.DcCivac(line);
            Arm64NativeRegs.DsbSy();
        }
    }
}
