using System;
using Cosmos.Kernel.Boot.Limine;
using Cosmos.Kernel.Core.Memory;
using ZonderqOS.Platform;

namespace ZonderqOS.Hardware
{
    /// <summary>
    /// Separates the physical memory quantities cleanly across x86-64 and ARM64:
    ///  * Installed physical RAM  - confirmed via BCM2711 OTP board revision on Raspberry Pi 4B,
    ///    or reported as UNKNOWN (0, InstalledBytesConfirmed == false) when SMBIOS/OTP is absent.
    ///  * Usable RAM              - Limine memory map entries of type Usable (split into &lt;4 GiB
    ///    LowMem and &gt;=4 GiB HighMem spans).
    ///  * Firmware-visible RAM    - Usable + BootloaderReclaimable + AcpiReclaimable +
    ///    KernelAndModules (lower bound of installed RAM; excludes firmware-reserved RAM).
    ///  * Kernel heap pool        - PageAllocator.TotalPageCount * PageSize (live values
    ///    for used/free must be read from PageAllocator, not from this class).
    /// </summary>
    public static class PhysicalMemoryDetector
    {
        private const ulong FourGiB = 0x100000000UL;

        private static bool initialized;
        private static ulong cachedUsableBytes;
        private static ulong cachedFirmwareVisibleBytes;
        private static ulong cachedLowMemUsableBytes;
        private static ulong cachedHighMemUsableBytes;
        private static ulong cachedReservedBytes;
        private static ulong cachedHighestPhysicalAddress;
        private static ulong cachedInstalledBytes;
        private static bool cachedInstalledConfirmed;
        private static string cachedInstalledSourceText = "unknown";
        private static ulong cachedVideoCoreMemoryBytes;
        private static bool cachedUefi3GibCapActive;
        private static bool memoryMapAvailable;

        /// <summary>Firmware-visible RAM (lower bound of installed). Kept for API compatibility.</summary>
        public static ulong TotalPhysicalBytes
        {
            get { EnsureDetected(); return cachedFirmwareVisibleBytes; }
        }

        /// <summary>Limine "Usable" regions only.</summary>
        public static ulong UsableBytes
        {
            get { EnsureDetected(); return cachedUsableBytes; }
        }

        /// <summary>Limine "Usable" RAM located below the 4 GiB physical boundary.</summary>
        public static ulong LowMemUsableBytes
        {
            get { EnsureDetected(); return cachedLowMemUsableBytes; }
        }

        /// <summary>Limine "Usable" RAM located at or above the 4 GiB physical boundary.</summary>
        public static ulong HighMemUsableBytes
        {
            get { EnsureDetected(); return cachedHighMemUsableBytes; }
        }

        /// <summary>Firmware-reserved and bad memory bytes reported by Limine.</summary>
        public static ulong ReservedBytes
        {
            get { EnsureDetected(); return cachedReservedBytes; }
        }

        /// <summary>Highest physical end address seen in the Limine memory map.</summary>
        public static ulong HighestPhysicalAddress
        {
            get { EnsureDetected(); return cachedHighestPhysicalAddress; }
        }

        /// <summary>Installed physical RAM confirmed by firmware/OTP; 0 when unknown.</summary>
        public static ulong InstalledBytes
        {
            get { EnsureDetected(); return cachedInstalledBytes; }
        }

        public static bool InstalledBytesConfirmed
        {
            get { EnsureDetected(); return cachedInstalledConfirmed; }
        }

        public static bool MemoryMapAvailable
        {
            get { EnsureDetected(); return memoryMapAvailable; }
        }

        public static string InstalledSourceText
        {
            get { EnsureDetected(); return cachedInstalledSourceText; }
        }

        public static ulong VideoCoreMemoryBytes
        {
            get { EnsureDetected(); return cachedVideoCoreMemoryBytes; }
        }

        public static bool IsUefi3GibCapActive
        {
            get { EnsureDetected(); return cachedUefi3GibCapActive; }
        }

        public static ulong HeapPoolBytes
        {
            get
            {
                try { return PageAllocator.TotalPageCount * PageAllocator.PageSize; }
                catch { return 0; }
            }
        }

        private static void EnsureDetected()
        {
            if (initialized)
                return;
            initialized = true;

            ulong usable = 0;
            ulong visible = 0;
            ulong lowUsable = 0;
            ulong highUsable = 0;
            ulong reserved = 0;
            ulong highestAddr = 0;

            try
            {
                unsafe
                {
                    LimineMemmapResponse* response = Limine.MemoryMap.Response;
                    if (response != null && response->Entries != null && response->EntryCount > 0)
                    {
                        memoryMapAvailable = true;
                        ulong count = response->EntryCount;
                        for (ulong i = 0; i < count; i++)
                        {
                            LimineMemmapEntry* entry = response->Entries[i];
                            if (entry == null)
                                continue;

                            ulong baseAddr = (ulong)entry->Base;
                            ulong length = entry->Length;
                            ulong endAddr = SaturatingAdd(baseAddr, length);
                            if (endAddr > highestAddr)
                                highestAddr = endAddr;

                            LimineMemmapType type = entry->Type;
                            if (type == LimineMemmapType.Usable)
                            {
                                usable = SaturatingAdd(usable, length);
                                if (endAddr <= FourGiB)
                                {
                                    lowUsable = SaturatingAdd(lowUsable, length);
                                }
                                else if (baseAddr >= FourGiB)
                                {
                                    highUsable = SaturatingAdd(highUsable, length);
                                }
                                else
                                {
                                    lowUsable = SaturatingAdd(lowUsable, FourGiB - baseAddr);
                                    highUsable = SaturatingAdd(highUsable, endAddr - FourGiB);
                                }
                            }

                            if (type == LimineMemmapType.Usable ||
                                type == LimineMemmapType.BootloaderReclaimable ||
                                type == LimineMemmapType.AcpiReclaimable ||
                                type == LimineMemmapType.KernelAndModules)
                            {
                                visible = SaturatingAdd(visible, length);
                            }
                            else if (type == LimineMemmapType.Reserved ||
                                     type == LimineMemmapType.BadMemory)
                            {
                                reserved = SaturatingAdd(reserved, length);
                            }
                        }
                    }
                }
            }
            catch
            {
                memoryMapAvailable = false;
                usable = 0;
                visible = 0;
                lowUsable = 0;
                highUsable = 0;
                reserved = 0;
                highestAddr = 0;
            }

            cachedUsableBytes = usable;
            cachedFirmwareVisibleBytes = visible;
            cachedLowMemUsableBytes = lowUsable;
            cachedHighMemUsableBytes = highUsable;
            cachedReservedBytes = reserved;
            cachedHighestPhysicalAddress = highestAddr;

            PlatformMemoryDetails platform = PlatformMemoryProbe.Probe(usable, visible, lowUsable, highUsable);
            cachedInstalledConfirmed = platform.InstalledConfirmed;
            cachedInstalledBytes = platform.InstalledBytes;
            cachedInstalledSourceText = platform.InstalledSourceText ?? "unknown";
            cachedVideoCoreMemoryBytes = platform.VideoCoreMemoryBytes;
            cachedUefi3GibCapActive = platform.IsUefi3GibCapActive;
        }

        private static ulong SaturatingAdd(ulong a, ulong b)
        {
            ulong r = a + b;
            return r < a ? ulong.MaxValue : r;
        }
    }
}
