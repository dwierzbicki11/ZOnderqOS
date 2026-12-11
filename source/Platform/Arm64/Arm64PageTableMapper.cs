using System.Threading;
using Cosmos.Kernel.Boot.Limine;

namespace ZonderqOS.Platform.Arm64
{
    /// <summary>
    /// General-purpose ARM64 TTBR1 HHDM page-table mapper for device MMIO and
    /// Normal Non-Cacheable ranges (both &lt; 4 GiB and &gt;= 4 GiB).
    ///
    /// Replaces reliance on Cosmos 3.0.100's single-spare-L2-table DeviceMapper
    /// without modifying stock Cosmos SDK packages.
    /// </summary>
    public static unsafe class Arm64PageTableMapper
    {
        private const ulong DescValid = 1UL << 0;
        private const ulong DescTable = 1UL << 1;
        private const ulong DescAf = 1UL << 10;
        private const ulong DescShInner = 3UL << 8;
        private const ulong DescPxn = 1UL << 53;
        private const ulong DescUxn = 1UL << 54;
        private const ulong AddrMask = 0x0000FFFFFFFFF000UL;
        private const ulong Block2MMask = 0x0000FFFFFFE00000UL;
        private const ulong Block1GMask = 0x0000FFFFC0000000UL;
        private const ulong Block2MSize = 0x200000UL;

        public const ulong Bcm2711MmioStart = 0xFC000000UL;
        public const ulong Bcm2711MmioSize = 0x04000000UL; // 64 MiB: 0xFC000000..0xFFFFFFFF

        private const int PoolTableCount = 24;
        private struct TablePool
        {
            public fixed ulong Words[512 * (PoolTableCount + 1)];
        }

        private static TablePool s_pool;
        private static int s_poolUsed;
        private static ulong s_hhdmOffset;
        private static bool s_bcmWindowMapped;

        static Arm64PageTableMapper()
        {
            s_pool = default;
        }

        public static int TablesUsed => s_poolUsed;
        public static int TablesCapacity => PoolTableCount;

        public static ulong HhdmOffset
        {
            get
            {
                if (s_hhdmOffset != 0)
                    return s_hhdmOffset;

                if (Limine.HHDM.Response != null && Limine.HHDM.Response->Offset != 0)
                {
                    s_hhdmOffset = Limine.HHDM.Response->Offset;
                    return s_hhdmOffset;
                }

                fixed (ulong* p = s_pool.Words)
                {
                    ulong pa = Arm64NativeRegs.VaToPa((ulong)p);
                    if (pa == 0)
                        return 0;
                    ulong page = pa & AddrMask;
                    if (Arm64NativeRegs.VaToPa(0xFFFF000000000000UL + page) == page)
                    {
                        s_hhdmOffset = 0xFFFF000000000000UL;
                        return s_hhdmOffset;
                    }
                    if (Arm64NativeRegs.VaToPa(0xFF00000000000000UL + page) == page)
                    {
                        s_hhdmOffset = 0xFF00000000000000UL;
                        return s_hhdmOffset;
                    }
                }

                return 0;
            }
        }

        /// <summary>
        /// Maps the entire BCM2711 + ARM-Local MMIO window (0xFC000000..0xFFFFFFFF)
        /// as Device-nGnRnE so Cortex-A72 D-cache never buffers peripheral accesses.
        /// </summary>
        public static bool EnsureBcm2711PeripheralWindowMapped()
        {
            if (s_bcmWindowMapped)
                return true;

            ulong virt = MapDeviceRange(Bcm2711MmioStart, Bcm2711MmioSize);
            if (virt != 0)
            {
                s_bcmWindowMapped = true;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Maps [physAddr, physAddr + sizeBytes) as Device-nGnRnE in TTBR1 HHDM
        /// and returns the virtual address (HhdmOffset + physAddr), or 0 on failure.
        /// </summary>
        public static ulong MapDeviceRange(ulong physAddr, ulong sizeBytes)
        {
            return MapRangeWithPolicy(physAddr, sizeBytes, isDevice: true);
        }

        /// <summary>
        /// Maps [physAddr, physAddr + sizeBytes) as Normal Non-Cacheable (MAIR 0x44)
        /// in TTBR1 HHDM and returns the virtual address, or 0 on failure.
        /// </summary>
        public static ulong MapNonCacheableRange(ulong physAddr, ulong sizeBytes)
        {
            return MapRangeWithPolicy(physAddr, sizeBytes, isDevice: false);
        }

        /// <summary>
        /// Inspects the active TTBR1_EL1 translation tables for a virtual address and
        /// returns the effective MAIR_EL1 attribute byte and raw leaf descriptor.
        /// </summary>
        public static bool TryInspectVirtualAddressAttribute(ulong va, out byte mairAttr, out ulong leafDescriptor)
        {
            mairAttr = 0;
            leafDescriptor = 0;

            ulong hhdm = HhdmOffset;
            if (hhdm == 0 || (va >> 63) == 0)
                return false;

            ulong ttbr1 = Arm64NativeRegs.ReadTtbr1El1() & AddrMask;
            if (ttbr1 == 0)
                return false;

            ulong mair = Arm64NativeRegs.ReadMairEl1();
            ulong* l0 = (ulong*)(ttbr1 + hhdm);
            ulong e0 = Volatile.Read(ref l0[(va >> 39) & 0x1FF]);
            if ((e0 & DescValid) == 0 || (e0 & DescTable) == 0)
                return false;

            ulong* l1 = (ulong*)((e0 & AddrMask) + hhdm);
            ulong e1 = Volatile.Read(ref l1[(va >> 30) & 0x1FF]);
            if ((e1 & DescValid) == 0)
                return false;
            if ((e1 & DescTable) == 0)
            {
                leafDescriptor = e1;
                mairAttr = (byte)(mair >> ((int)((e1 >> 2) & 7) * 8));
                return true;
            }

            ulong* l2 = (ulong*)((e1 & AddrMask) + hhdm);
            ulong e2 = Volatile.Read(ref l2[(va >> 21) & 0x1FF]);
            if ((e2 & DescValid) == 0)
                return false;
            if ((e2 & DescTable) == 0)
            {
                leafDescriptor = e2;
                mairAttr = (byte)(mair >> ((int)((e2 >> 2) & 7) * 8));
                return true;
            }

            ulong* l3 = (ulong*)((e2 & AddrMask) + hhdm);
            ulong e3 = Volatile.Read(ref l3[(va >> 12) & 0x1FF]);
            if ((e3 & DescValid) == 0)
                return false;

            leafDescriptor = e3;
            mairAttr = (byte)(mair >> ((int)((e3 >> 2) & 7) * 8));
            return true;
        }

        public static string DescribeMairAttribute(byte attr)
        {
            if (attr == 0x00) return "Device-nGnRnE (0x00)";
            if (attr == 0x04) return "Device-nGnRE (0x04)";
            if (attr == 0x08) return "Device-nGRE (0x08)";
            if (attr == 0x0C) return "Device-GRE (0x0C)";
            if (attr == 0x44) return "Normal Non-Cacheable (0x44)";
            if (attr == 0xBB) return "Normal Write-Through / Framebuffer (0xBB)";
            if (attr == 0xFF) return "Normal Write-Back Cacheable (0xFF)";
            return "MAIR=0x" + attr.ToString("X2");
        }

        private static ulong MapRangeWithPolicy(ulong physAddr, ulong sizeBytes, bool isDevice)
        {
            ulong hhdm = HhdmOffset;
            if (hhdm == 0)
                return 0;

            if (sizeBytes == 0)
                sizeBytes = 1;

            int attrIdx = isDevice ? EnsureDeviceMairIndex() : EnsureNormalNcMairIndex();
            if (attrIdx < 0)
                return 0;

            ulong startBlock = physAddr & Block2MMask;
            ulong endAddr = physAddr + sizeBytes;
            if (endAddr < physAddr)
                return 0;

            for (ulong block = startBlock; block < endAddr; block += Block2MSize)
            {
                if (!MapBlock2M(hhdm, block, attrIdx, isDevice))
                    return 0;
            }

            return hhdm + physAddr;
        }

        private static bool MapBlock2M(ulong hhdm, ulong physBlock2M, int attrIdx, bool isDevice)
        {
            ulong ttbr1 = Arm64NativeRegs.ReadTtbr1El1() & AddrMask;
            if (ttbr1 == 0)
                return false;

            ulong va = hhdm + physBlock2M;
            ulong* l0 = (ulong*)(ttbr1 + hhdm);
            int i0 = (int)((va >> 39) & 0x1FF);
            ulong e0 = Volatile.Read(ref l0[i0]);

            ulong* l1;
            if ((e0 & DescValid) != 0 && (e0 & DescTable) != 0)
            {
                l1 = (ulong*)((e0 & AddrMask) + hhdm);
            }
            else if ((e0 & DescValid) == 0)
            {
                l1 = AllocateZeroTable(out ulong l1pa);
                if (l1 == null)
                    return false;
                Arm64NativeRegs.DsbIsb();
                Volatile.Write(ref l0[i0], (l1pa & AddrMask) | DescValid | DescTable);
                Arm64NativeRegs.DsbIsb();
                Arm64NativeRegs.TlbiAll();
            }
            else
            {
                return false;
            }

            int i1 = (int)((va >> 30) & 0x1FF);
            ulong e1 = Volatile.Read(ref l1[i1]);

            ulong* l2;
            if ((e1 & DescValid) != 0 && (e1 & DescTable) != 0)
            {
                l2 = (ulong*)((e1 & AddrMask) + hhdm);
            }
            else
            {
                l2 = AllocateZeroTable(out ulong l2pa);
                if (l2 == null)
                    return false;

                if ((e1 & DescValid) != 0)
                {
                    // Split an existing 1 GiB block into 512 x 2 MiB blocks with identical attributes.
                    ulong basePa = e1 & Block1GMask;
                    ulong preservedAttrs = (e1 & 0xFFCUL) | (e1 & 0x0070000000000000UL);
                    for (int k = 0; k < 512; k++)
                        l2[k] = (basePa + ((ulong)k << 21)) | preservedAttrs | DescValid;
                }

                Arm64NativeRegs.DsbIsb();
                Volatile.Write(ref l1[i1], (l2pa & AddrMask) | DescValid | DescTable);
                Arm64NativeRegs.DsbIsb();
                Arm64NativeRegs.TlbiAll();
            }

            int i2 = (int)((va >> 21) & 0x1FF);
            ulong e2 = Volatile.Read(ref l2[i2]);
            ulong mair = Arm64NativeRegs.ReadMairEl1();
            if ((e2 & DescValid) != 0)
            {
                if ((e2 & DescTable) != 0)
                {
                    // Already split down to L3 4 KiB pages; do not clobber L3 table descriptor.
                    return true;
                }

                byte curAttr = (byte)(mair >> ((int)((e2 >> 2) & 7) * 8));
                if (isDevice && (curAttr == 0x00 || curAttr == 0x04))
                    return true;
                if (!isDevice && curAttr == 0x44)
                    return true;

                // ARMv8 Break-Before-Make when changing memory type on an active entry.
                Volatile.Write(ref l2[i2], 0UL);
                Arm64NativeRegs.DsbIsb();
                Arm64NativeRegs.TlbiAll();
            }

            ulong newDesc = physBlock2M | ((ulong)attrIdx << 2) | DescAf | DescPxn | DescUxn | DescValid;
            if (!isDevice)
                newDesc |= DescShInner;

            Volatile.Write(ref l2[i2], newDesc);
            Arm64NativeRegs.DsbIsb();
            Arm64NativeRegs.TlbiAll();
            return true;
        }

        private static ulong* AllocateZeroTable(out ulong physAddr)
        {
            physAddr = 0;
            if (s_poolUsed >= PoolTableCount)
                return null;

            fixed (ulong* raw = s_pool.Words)
            {
                ulong alignedBase = ((ulong)raw + 0xFFFUL) & ~0xFFFUL;
                ulong tableVa = alignedBase + (ulong)s_poolUsed * 4096UL;
                ulong pa = Arm64NativeRegs.VaToPa(tableVa);
                if (pa == 0)
                    return null;

                s_poolUsed++;
                ulong* ptr = (ulong*)tableVa;
                for (int i = 0; i < 512; i++)
                    ptr[i] = 0UL;

                physAddr = pa & AddrMask;
                return ptr;
            }
        }

        private static int EnsureDeviceMairIndex()
        {
            ulong mair = Arm64NativeRegs.ReadMairEl1();
            for (int i = 0; i < 8; i++)
            {
                byte a = (byte)(mair >> (i * 8));
                if (a == 0x00 || a == 0x04)
                    return i;
            }
            return -1;
        }

        private static int EnsureNormalNcMairIndex()
        {
            ulong mair = Arm64NativeRegs.ReadMairEl1();
            for (int i = 0; i < 8; i++)
            {
                if ((byte)(mair >> (i * 8)) == 0x44)
                    return i;
            }

            // Program slot 7 if unused (0x00) and not the primary device slot.
            int devIdx = EnsureDeviceMairIndex();
            if ((byte)(mair >> 56) == 0x00 && devIdx != 7)
            {
                ulong updated = mair | (0x44UL << 56);
                Arm64NativeRegs.WriteMairEl1(updated);
                ulong reread = Arm64NativeRegs.ReadMairEl1();
                if ((byte)(reread >> 56) == 0x44)
                    return 7;
            }

            return -1;
        }
    }
}
