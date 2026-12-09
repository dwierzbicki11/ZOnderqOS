// Raspberry Pi 4 early serial console for the Cosmos ARM64 kernel.
//
// Why: stock Cosmos writes the PL011 through its raw physical address, i.e.
// through Limine's identity map, which is Normal (cacheable) memory. QEMU
// ignores cacheability, real Cortex-A72 cores do not: the bytes stay in the
// data cache and never reach the UART. Here the 2 MiB block that holds the
// Pi 4 UART (phys 0xFE200000) is remapped as Device memory in the HHDM
// (TTBR1) tables - the same technique Cosmos' DeviceMapper uses for the GIC -
// and the UART is accessed at HHDM + phys.
//
// The 4th GiB (0xC0000000-0xFFFFFFFF) is split with a private L2 table, so
// Cosmos' single spare L2 table stays available; DeviceMapper later finds a
// table descriptor there and only flips the GIC 2 MiB entry to Device.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace ZonderqOS.Rpi4
{
    public static unsafe class Rpi4Uart
    {
        private const ulong UartPhys = 0xFE201000UL;      // PL011 UART0 (GPIO 14/15)
        private const ulong RegDr = 0x00, RegFr = 0x18;
        private const uint FrTxFull = 1u << 5, FrBusy = 1u << 3;

        private const ulong DescValid = 1UL << 0, DescTable = 1UL << 1, DescAf = 1UL << 10;
        private const ulong DescPxn = 1UL << 53, DescUxn = 1UL << 54;
        private const ulong AddrMask = 0x0000FFFFFFFFF000UL;
        private const ulong Block2M = 0x0000FFFFFFE00000UL, Block1G = 0x0000FFFFC0000000UL;

        private static ulong s_uartVirt;       // 0 until the Device mapping is in place
        private static bool s_initDone;
        private static L2Storage s_l2;         // 8 KiB in the kernel image, aligned at run time

        private struct L2Storage { public fixed ulong Words[1024]; }

        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_read_ttbr1_el1"), SuppressGCTransition] private static extern ulong ReadTtbr1();
        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_read_mair_el1"), SuppressGCTransition] private static extern ulong ReadMair();
        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_va_to_pa"), SuppressGCTransition] private static extern ulong VaToPa(ulong va);
        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_tlbi_all"), SuppressGCTransition] private static extern void TlbiAll();
        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_dsb_isb"), SuppressGCTransition] private static extern void DsbIsb();

        /// <summary>Replaces Cosmos Serial.ComInit. The UEFI firmware already
        /// configured the UART (115200 8N1, 48 MHz clock), so only map it.</summary>
        public static void Init()
        {
            if (s_initDone) return;
            s_initDone = true;
            ulong hhdm = FindHhdmOffset();
            if (hhdm == 0) return;
            if (MapDevice2M(UartPhys & Block2M, hhdm))
                s_uartVirt = hhdm + UartPhys;
        }

        /// <summary>Replaces Cosmos Serial.ComWrite.</summary>
        public static void Write(byte value)
        {
            if (!s_initDone) Init();
            ulong b = s_uartVirt;
            if (b == 0) return;
            uint* fr = (uint*)(b + RegFr);
            for (int spins = 0; (Volatile.Read(ref *fr) & FrTxFull) != 0 && spins < 1000000; spins++) { }
            Volatile.Write(ref *(uint*)(b + RegDr), value);
        }

        // Limine places the HHDM at 0xFFFF000000000000 (4-level) or
        // 0xFF00000000000000 (5-level). Confirm with an address translation
        // of a page we know: our own L2 storage.
        private static ulong FindHhdmOffset()
        {
            fixed (ulong* p = s_l2.Words)
            {
                ulong pa = VaToPa((ulong)p);
                if (pa == 0) return 0;
                ulong page = pa & AddrMask;
                if (VaToPa(0xFFFF000000000000UL + page) == page) return 0xFFFF000000000000UL;
                if (VaToPa(0xFF00000000000000UL + page) == page) return 0xFF00000000000000UL;
                return 0;
            }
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
                fixed (ulong* raw = s_l2.Words)
                {
                    ulong va = ((ulong)raw + 0xFFFUL) & ~0xFFFUL;
                    ulong pa = VaToPa(va);
                    if (pa == 0) return false;
                    l2 = (ulong*)va;
                    if ((e1 & DescValid) == 0)
                    {
                        // GiB not in the HHDM at all: start from an empty table.
                        for (int i = 0; i < 512; i++) l2[i] = 0;
                    }
                    else
                    {
                        // Split the 1 GiB block into 512 x 2 MiB blocks, same attributes.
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
        // Hooked into ARM64InterruptController.Dispatch by the patch tool.
        private static uint s_entries, s_irqs, s_spurious;

        /// <summary>Called at Dispatch entry with the vector type (0 sync, 1 IRQ, 2 FIQ, 3 SError).</summary>
        public static void TraceEntry(ulong type)
        {
            s_entries++;
            if (s_entries <= 24 || type != 1)
            {
                if (type != 1 && s_entries > 200 && (s_entries % 1000) != 0) return;
                Text("[RPI4-EXC] #"); Hex(s_entries); Text(" type="); Hex(type); Text("\n");
            }
        }

        /// <summary>Inserted after GIC.AcknowledgeInterrupt(); returns the INTID unchanged.</summary>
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
