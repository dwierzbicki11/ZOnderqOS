// Raspberry Pi 4 early serial console and Device-memory MMIO setup for Cosmos ARM64.
//
// Why: stock Cosmos writes the PL011 through its raw physical address in Normal
// (cacheable) memory. Real Cortex-A72 cores buffer Normal writes in D-cache,
// hiding early logs and causing MMIO coherency faults across BCM2711 peripherals.
// Here the entire BCM2711 + ARM-Local MMIO window (0xFC000000-0xFFFFFFFF, 64 MiB:
// PCIe, System Timer, Mailbox, PM Watchdog, GPIO, PL011, Mini-UART, EMMC2, GIC-400)
// is remapped as Device-nGnRnE in a single split L2 table for GiB #3 (0 extra tables).
using System.Runtime.InteropServices;
using System.Threading;

namespace ZonderqOS.Rpi4
{
    public static unsafe class Rpi4Uart
    {
        private const ulong BcmMmioWindowStart = 0xFC000000UL;
        private const ulong BcmMmioWindowEnd = 0x100000000UL;
        private const ulong GpioBasePhys = 0xFE200000UL;
        private const ulong GpfSel1Offset = 0x04UL;
        private const ulong Pl011Phys = 0xFE201000UL;      // PL011 UART0 (GPIO 14/15 ALT0)
        private const ulong MiniUartPhys = 0xFE215040UL;   // AUX Mini-UART (GPIO 14/15 ALT5)
        private const ulong Pl011RegDr = 0x00, Pl011RegFr = 0x18;
        private const uint Pl011FrTxFull = 1u << 5;
        private const ulong MiniUartRegIo = 0x00, MiniUartRegLsr = 0x14;
        private const uint MiniUartLsrTxEmpty = 1u << 5;

        private const ulong DescValid = 1UL << 0, DescTable = 1UL << 1, DescAf = 1UL << 10;
        private const ulong DescPxn = 1UL << 53, DescUxn = 1UL << 54;
        private const ulong AddrMask = 0x0000FFFFFFFFF000UL;
        private const ulong Block2M = 0x0000FFFFFFE00000UL, Block1G = 0x0000FFFFC0000000UL;
        private const ulong Bcm2711Vl805DmaLimit = 0xC0000000UL; // 3 GiB inbound PCIe DMA window

        private static ulong s_uartVirt;
        private static bool s_useMiniUart;
        private static bool s_initDone;
        private static bool s_dmaHighWarned;
        private static TablePool s_pool;
        private static int s_poolUsed;
        private const int PoolTables = 8;

        private struct TablePool { public fixed ulong Words[512 * (PoolTables + 1)]; }

        /// <summary>The VL805 xHCI registers: BAR0 as the UEFI firmware assigned it, CPU view.</summary>
        public const ulong XhciPhys = 0x600000000UL;

        /// <summary>Base of the Normal Non-Cacheable alias of physical 0..4 GiB used for DMA.</summary>
        public const ulong DmaAliasBase = 0xFFFF800000000000UL;
        private static bool s_dmaAlias;
        private static ulong s_hhdm;

        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_read_ttbr1_el1"), SuppressGCTransition] private static extern ulong ReadTtbr1();
        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_read_mair_el1"), SuppressGCTransition] private static extern ulong ReadMair();
        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_va_to_pa"), SuppressGCTransition] private static extern ulong VaToPa(ulong va);
        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_tlbi_all"), SuppressGCTransition] private static extern void TlbiAll();
        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_dsb_isb"), SuppressGCTransition] private static extern void DsbIsb();
        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_dc_civac"), SuppressGCTransition] private static extern void DcCivac(ulong va);
        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_rpi4_write_mair"), SuppressGCTransition] private static extern void WriteMair(ulong mair);

        /// <summary>Replaces Cosmos Serial.ComInit. Maps the entire BCM2711 peripheral
        /// window (0xFC000000-0xFFFFFFFF) as Device-nGnRnE and auto-selects PL011 or Mini-UART
        /// from GPIO 14/15 pin muxing (GPFSEL1).</summary>
        public static void Init()
        {
            if (s_initDone) return;
            s_initDone = true;
            ulong hhdm = FindHhdmOffset();
            if (hhdm == 0) return;
            s_hhdm = hhdm;

            bool mmioMapped = MapDeviceRange(BcmMmioWindowStart, BcmMmioWindowEnd - BcmMmioWindowStart, hhdm);
            if (mmioMapped)
            {
                uint gpfsel1 = Volatile.Read(ref *(uint*)(hhdm + GpioBasePhys + GpfSel1Offset));
                uint gpio14Fn = (gpfsel1 >> 12) & 0x7u;
                // ALT5 = 0b010 (Mini-UART TXD1); ALT0 = 0b100 (PL011 TXD0)
                if (gpio14Fn == 2u)
                {
                    s_useMiniUart = true;
                    s_uartVirt = hhdm + MiniUartPhys;
                }
                else
                {
                    s_useMiniUart = false;
                    s_uartVirt = hhdm + Pl011Phys;
                }
            }

            // VL805 xHCI behind the BCM2711 PCIe bridge: above 4 GiB, where
            // Limine's HHDM has no tables and Cosmos' DeviceMapper gives up.
            bool xhci = MapDevice2M(XhciPhys & Block2M, hhdm);
            s_dmaAlias = MapDmaAlias(hhdm, out ulong mair, out int ncIdx);

            Text("[RPI4-BOOT] EL1h stack OK, BCM2711 MMIO 0xFC000000-0xFFFFFFFF ");
            Text(mmioMapped ? "mapped Device-nGnRnE" : "MAP FAILED");
            Text(s_useMiniUart ? " uart=Mini-UART(0xFE215040)\n" : " uart=PL011(0xFE201000)\n");
            Text("[RPI4] MAIR=0x"); Hex(mair); Text(" nc-index="); Hex((ulong)(uint)ncIdx);
            Text(xhci ? " xhci-regs=mapped" : " xhci-regs=FAILED");
            Text(s_dmaAlias ? " dma=non-cacheable-alias\n" : " dma=cacheable(NO ALIAS)\n");
        }

        /// <summary>
        /// Called at the start of DmaBuffer's constructor (patched in): cleans and
        /// invalidates CPU caches before handing the buffer to the non-coherent
        /// BCM2711 PCIe bridge, returns the Normal Non-Cacheable alias, and warns
        /// once if a physical DMA buffer exceeds the VL805 3 GiB inbound DMA window.
        /// </summary>
        public static ulong DmaAlias(ulong address, ulong physical, int length)
        {
            if (length <= 0)
                return address;

            ulong end = address + (ulong)length;
            for (ulong line = address & ~63UL; line < end; line += 64)
                DcCivac(line);
            DsbIsb();

            if (!s_dmaHighWarned && physical + (ulong)length > Bcm2711Vl805DmaLimit)
            {
                s_dmaHighWarned = true;
                Text("[RPI4-DMA-WARN] DMA buffer pa=0x");
                Hex(physical);
                Text(" exceeds 3 GiB BCM2711 VL805 inbound PCIe window!\n");
            }

            if (!s_dmaAlias || physical + (ulong)length > 0x100000000UL)
                return address;

            return DmaAliasBase + physical;
        }

        /// <summary>Replaces Cosmos Serial.ComWrite.</summary>
        public static void Write(byte value)
        {
            if (!s_initDone) Init();
            ulong b = s_uartVirt;
            if (b == 0) return;

            if (s_useMiniUart)
            {
                uint* lsr = (uint*)(b + MiniUartRegLsr);
                for (int spins = 0; (Volatile.Read(ref *lsr) & MiniUartLsrTxEmpty) == 0 && spins < 1000000; spins++) { }
                Volatile.Write(ref *(uint*)(b + MiniUartRegIo), value);
                return;
            }

            uint* fr = (uint*)(b + Pl011RegFr);
            for (int spins = 0; (Volatile.Read(ref *fr) & Pl011FrTxFull) != 0 && spins < 1000000; spins++) { }
            Volatile.Write(ref *(uint*)(b + Pl011RegDr), value);
        }

        private static ulong FindHhdmOffset()
        {
            fixed (ulong* p = s_pool.Words)
            {
                ulong pa = VaToPa((ulong)p);
                if (pa == 0) return 0;
                ulong page = pa & AddrMask;
                if (VaToPa(0xFFFF000000000000UL + page) == page) return 0xFFFF000000000000UL;
                if (VaToPa(0xFF00000000000000UL + page) == page) return 0xFF00000000000000UL;
                return 0;
            }
        }

        private static ulong* NewTable(out ulong pa)
        {
            pa = 0;
            if (s_poolUsed >= PoolTables) return null;
            fixed (ulong* raw = s_pool.Words)
            {
                ulong va = (((ulong)raw + 0xFFFUL) & ~0xFFFUL) + (ulong)s_poolUsed * 4096UL;
                pa = VaToPa(va);
                if (pa == 0) return null;
                s_poolUsed++;
                ulong* t = (ulong*)va;
                for (int i = 0; i < 512; i++) t[i] = 0;
                return t;
            }
        }

        private static int NormalNcMairIndex(ulong mair)
        {
            for (int i = 0; i < 8; i++)
                if ((byte)(mair >> (i * 8)) == 0x44) return i;
            return -1;
        }

        private static bool MapDmaAlias(ulong hhdm, out ulong mair, out int nc)
        {
            mair = ReadMair();
            nc = NormalNcMairIndex(mair);
            if (nc < 0)
            {
                if ((byte)(mair >> 56) != 0x00 || DeviceMairIndex(mair) == 7) return false;
                mair |= 0x44UL << 56;
                WriteMair(mair);
                mair = ReadMair();
                nc = NormalNcMairIndex(mair);
                if (nc < 0) return false;
            }
            ulong* l0 = (ulong*)((ReadTtbr1() & AddrMask) + hhdm);
            int i0 = (int)((DmaAliasBase >> 39) & 0x1FF);
            if ((l0[i0] & DescValid) != 0) return false;
            ulong* l1 = NewTable(out ulong l1pa);
            if (l1 == null) return false;
            const ulong ShInner = 3UL << 8;
            for (int g = 0; g < 4; g++)
                l1[g] = ((ulong)g << 30) | ((ulong)nc << 2) | DescAf | ShInner | DescPxn | DescUxn | DescValid;
            DsbIsb();
            l0[i0] = (l1pa & AddrMask) | DescValid | DescTable;
            DsbIsb();
            TlbiAll();
            return true;
        }

        private static int DeviceMairIndex(ulong mair)
        {
            for (int i = 0; i < 8; i++)
            {
                byte a = (byte)(mair >> (i * 8));
                if (a == 0x00 || a == 0x04) return i;
            }
            return -1;
        }

        private static bool MapDeviceRange(ulong startPhys, ulong sizeBytes, ulong hhdm)
        {
            if (sizeBytes == 0) return true;
            ulong alignedStart = startPhys & Block2M;
            ulong end = startPhys + sizeBytes;
            bool ok = true;
            for (ulong addr = alignedStart; addr < end; addr += 0x200000UL)
            {
                if (!MapDevice2M(addr, hhdm))
                    ok = false;
            }
            return ok;
        }

        private static bool MapDevice2M(ulong phys, ulong hhdm)
        {
            ulong mair = ReadMair();
            int dev = DeviceMairIndex(mair);
            if (dev < 0) return false;

            ulong* l0 = (ulong*)((ReadTtbr1() & AddrMask) + hhdm);
            ulong e0 = l0[(phys >> 39) & 0x1FF];
            if ((e0 & DescValid) == 0 || (e0 & DescTable) == 0) return false;

            ulong* l1 = (ulong*)((e0 & AddrMask) + hhdm);
            int i1 = (int)((phys >> 30) & 0x1FF);
            ulong e1 = l1[i1];

            ulong* l2;
            if ((e1 & DescValid) != 0 && (e1 & DescTable) != 0)
            {
                l2 = (ulong*)((e1 & AddrMask) + hhdm);
            }
            else
            {
                l2 = NewTable(out ulong pa);
                if (l2 == null) return false;
                if ((e1 & DescValid) == 0)
                {
                    for (int i = 0; i < 512; i++) l2[i] = 0;
                }
                else
                {
                    ulong basePa = e1 & Block1G;
                    ulong attrs = (e1 & 0xFFCUL) | (e1 & 0x0070000000000000UL);
                    for (int i = 0; i < 512; i++)
                        l2[i] = (basePa + ((ulong)i << 21)) | attrs | DescValid;
                }
                DsbIsb();
                l1[i1] = (pa & AddrMask) | DescValid | DescTable;
                DsbIsb();
                TlbiAll();
            }

            int i2 = (int)((phys >> 21) & 0x1FF);
            ulong e2 = l2[i2];
            if ((e2 & DescValid) != 0)
            {
                byte cur = (byte)(mair >> ((int)((e2 >> 2) & 7) * 8));
                if (cur == 0x00 || cur == 0x04) return true;
                l2[i2] = 0;                    // break-before-make
                DsbIsb();
                TlbiAll();
            }
            l2[i2] = phys | ((ulong)dev << 2) | DescAf | DescPxn | DescUxn | DescValid;
            DsbIsb();
            TlbiAll();
            return true;
        }

        // ── Interrupt tracing (diagnostic builds only) ──────────────────
        private static uint s_entries, s_irqs, s_spurious;

        public static void TraceEntry(ulong type)
        {
            s_entries++;
            if (s_entries <= 24 || type != 1)
            {
                if (type != 1 && s_entries > 200 && (s_entries % 1000) != 0) return;
                Text("[RPI4-EXC] #"); Hex(s_entries); Text(" type="); Hex(type); Text("\n");
            }
        }

        public static uint TraceIrq(uint intId)
        {
            s_irqs++;
            if (intId >= 1020) s_spurious++;
            if (s_irqs <= 24 || (s_irqs % 1000) == 0)
            {
                Text("[RPI4-IRQ] #"); Hex(s_irqs); Text(" intid="); Hex(intId);
                Text(" spurious="); Hex(s_spurious); Text("\n");
            }
            return intId;
        }

        private static void Text(string s)
        {
            for (int i = 0; i < s.Length; i++) Write((byte)s[i]);
        }

        private static void Hex(ulong v)
        {
            Write((byte)'0'); Write((byte)'x');
            bool started = false;
            for (int shift = 60; shift >= 0; shift -= 4)
            {
                int d = (int)((v >> shift) & 0xF);
                if (d == 0 && !started && shift != 0) continue;
                started = true;
                Write((byte)(d < 10 ? '0' + d : 'A' + d - 10));
            }
        }
    }
}
