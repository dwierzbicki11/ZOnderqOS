using System;
using System.Threading;
using Cosmos.Kernel.Core.Memory;
using Cosmos.Kernel.System.Diagnostics;
using CosmosGc = Cosmos.Kernel.Core.Memory.GarbageCollector.GarbageCollector;

namespace ZonderqOS.Platform.Arm64
{
    /// <summary>
    /// Zero-allocation serial memory telemetry sampler for ARM64.
    /// Writes directly to Device-mapped PL011 (QEMU virt 0x09000000, Raspberry Pi 4B
    /// 0xFE201000) or BCM2711 Mini-UART (0xFE215040) without heap allocations.
    /// </summary>
    public static unsafe class SerialMemoryTelemetry
    {
        private const ulong QemuVirtPl011Phys = 0x09000000UL;
        private const ulong Bcm2711GpioBasePhys = 0xFE200000UL;
        private const ulong Bcm2711Pl011Phys = 0xFE201000UL;
        private const ulong Bcm2711MiniUartPhys = 0xFE215040UL;

        private const ulong Pl011RegDr = 0x00UL;
        private const ulong Pl011RegFr = 0x18UL;
        private const uint Pl011FrTxFull = 1u << 5;
        private const ulong MiniUartRegIo = 0x00UL;
        private const ulong MiniUartRegLsr = 0x14UL;
        private const uint MiniUartLsrTxEmpty = 1u << 5;

        private static bool s_uartResolved;
        private static ulong s_uartVirt;
        private static bool s_useMiniUart;
        private static long lastSampleTicks = -1;
        private static ulong prevUsedPages = 0;
        private static bool hasPrevSample = false;

        private static void EnsureUart()
        {
            if (s_uartResolved)
                return;
            s_uartResolved = true;

            try
            {
                if (Arm64BoardInfo.IsBcm2711)
                {
                    if (!Arm64PageTableMapper.EnsureBcm2711PeripheralWindowMapped())
                        return;
                    ulong hhdm = Arm64PageTableMapper.HhdmOffset;
                    if (hhdm == 0)
                        return;
                    uint gpfsel1 = Volatile.Read(ref *(uint*)(hhdm + Bcm2711GpioBasePhys + 0x04UL));
                    uint gpio14Fn = (gpfsel1 >> 12) & 0x7u;
                    if (gpio14Fn == 2u)
                    {
                        s_useMiniUart = true;
                        s_uartVirt = hhdm + Bcm2711MiniUartPhys;
                    }
                    else
                    {
                        s_useMiniUart = false;
                        s_uartVirt = hhdm + Bcm2711Pl011Phys;
                    }
                }
                else if (Arm64BoardInfo.IsQemuVirt)
                {
                    ulong va = Arm64PageTableMapper.MapDeviceRange(QemuVirtPl011Phys, 0x1000UL);
                    if (va != 0)
                    {
                        s_useMiniUart = false;
                        s_uartVirt = va;
                    }
                }
            }
            catch
            {
                s_uartVirt = 0;
            }
        }

        public static void WriteChar(char c)
        {
            EnsureUart();
            ulong b = s_uartVirt;
            if (b == 0)
                return;

            try
            {
                if (s_useMiniUart)
                {
                    uint* lsr = (uint*)(b + MiniUartRegLsr);
                    for (int spin = 0; (Volatile.Read(ref *lsr) & MiniUartLsrTxEmpty) == 0 && spin < 200000; spin++) { }
                    Volatile.Write(ref *(uint*)(b + MiniUartRegIo), (uint)(byte)c);
                    return;
                }

                uint* fr = (uint*)(b + Pl011RegFr);
                for (int spin = 0; (Volatile.Read(ref *fr) & Pl011FrTxFull) != 0 && spin < 200000; spin++) { }
                Volatile.Write(ref *(uint*)(b + Pl011RegDr), (uint)(byte)c);
            }
            catch { }
        }

        public static void WriteAscii(string s)
        {
            if (s == null) return;
            for (int i = 0; i < s.Length; i++)
                WriteChar(s[i]);
        }

        public static void WriteInt(long value)
        {
            if (value < 0)
            {
                WriteChar('-');
                WriteUInt((ulong)(-value));
            }
            else
            {
                if (value > 0) WriteChar('+');
                WriteUInt((ulong)value);
            }
        }

        public static void WriteUInt(ulong value)
        {
            if (value == 0)
            {
                WriteChar('0');
                return;
            }
            ulong divisor = 1;
            ulong temp = value;
            while (temp >= 10)
            {
                divisor *= 10;
                temp /= 10;
            }
            while (divisor > 0)
            {
                byte digit = (byte)((value / divisor) % 10);
                WriteChar((char)('0' + digit));
                divisor /= 10;
            }
        }

        public static void SampleIfDue(long nowTicks, long frequency)
        {
            if (frequency <= 0) return;
            long intervalTicks = frequency * 10L; // 10 seconds cadence
            if (lastSampleTicks >= 0 && (nowTicks - lastSampleTicks) < intervalTicks)
                return;

            lastSampleTicks = nowTicks;

            try
            {
                ulong totalPages = PageAllocator.TotalPageCount;
                ulong freePages = PageAllocator.FreePageCount;
                ulong usedPages = totalPages >= freePages ? totalPages - freePages : 0;
                ulong pageSize = PageAllocator.PageSize;
                ulong usedBytes = usedPages * pageSize;
                ulong usedMb = usedBytes / (1024UL * 1024UL);
                ulong usedHundredths = (usedBytes % (1024UL * 1024UL)) * 100UL / (1024UL * 1024UL);
                ulong uptimeSec = (ulong)(nowTicks / frequency);

                long deltaPages = hasPrevSample ? (long)usedPages - (long)prevUsedPages : 0;
                prevUsedPages = usedPages;
                hasPrevSample = true;

                ulong gcHeapKb = 0, gcCommKb = 0, gcFragKb = 0;
                ulong gcGen = 0, gcFreed = 0;
                try
                {
                    if (CosmosGc.IsEnabled)
                    {
                        gcHeapKb = CosmosGc.GetHeapSizeBytes() / 1024UL;
                        gcCommKb = CosmosGc.GetTotalCommittedBytes() / 1024UL;
                        gcFragKb = CosmosGc.GetFragmentedBytes() / 1024UL;
                        int g = CosmosGc.GetCollectionIndex();
                        gcGen = g > 0 ? (ulong)g : 0;
                        int f = CosmosGc.GetTotalObjectsFreed();
                        gcFreed = f > 0 ? (ulong)f : 0;
                    }
                }
                catch { }

                ulong threadCount = 0;
                try { threadCount = (ulong)Math.Max(0, SchedulerDiagnostics.ThreadCount); } catch { }

                WriteAscii("[MEM-ARM64] sec=");
                WriteUInt(uptimeSec);
                WriteAscii(" total_p=");
                WriteUInt(totalPages);
                WriteAscii(" free_p=");
                WriteUInt(freePages);
                WriteAscii(" used_p=");
                WriteUInt(usedPages);
                WriteAscii(" used_mb=");
                WriteUInt(usedMb);
                WriteChar('.');
                if (usedHundredths < 10) WriteChar('0');
                WriteUInt(usedHundredths);
                WriteAscii(" pool_mb=");
                WriteUInt(totalPages * pageSize / (1024UL * 1024UL));
                WriteAscii(" gc_heap_kb=");
                WriteUInt(gcHeapKb);
                WriteAscii(" gc_comm_kb=");
                WriteUInt(gcCommKb);
                WriteAscii(" gc_frag_kb=");
                WriteUInt(gcFragKb);
                WriteAscii(" gc_gen=");
                WriteUInt(gcGen);
                WriteAscii(" gc_freed=");
                WriteUInt(gcFreed);
                WriteAscii(" delta_p=");
                WriteInt(deltaPages);
                WriteAscii(" threads=");
                WriteUInt(threadCount);
                WriteChar('\n');
            }
            catch { }
        }
    }
}
