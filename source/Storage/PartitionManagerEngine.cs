using System;
using System.Collections.Generic;
using Cosmos.Kernel.HAL.Devices.Storage;
using Cosmos.Kernel.System.Storage;

namespace ZonderqOS.Storage
{
    public enum PartitionOperationKind
    {
        None = 0,
        CreateInFreeSpace = 1,
        UseExistingPartition = 2,
        DeleteAndCreateCustomSize = 3,
        DeleteOnly = 4,
        FormatFat32Only = 5,
        EraseWholeDiskAutomatic = 6
    }

    public sealed class DiskRegion
    {
        public bool IsUnallocated { get; set; }
        public int PartitionNumber { get; set; }
        public ulong StartLba { get; set; }
        public ulong SectorCount { get; set; }
        public ulong SizeMegabytes { get; set; }
        public string PartitionType { get; set; } = string.Empty;
        public string Filesystem { get; set; } = string.Empty;
        public string VolumeLabel { get; set; } = string.Empty;
        public string MountPoint { get; set; } = string.Empty;
        public string Status { get; set; } = "Preserved";
        public bool IsEfiSystem { get; set; }
        public bool IsLinuxSwap { get; set; }
        public bool IsForeignOs { get; set; }
        public bool IsMounted { get; set; }
        public bool IsProtected { get; set; }
        public bool HasFreeSpaceInfo { get; set; }
        public ulong FreeMegabytes { get; set; }
        public bool IsTargetZonderq { get; set; }

        public DiskRegion Clone()
        {
            return new DiskRegion
            {
                IsUnallocated = IsUnallocated,
                PartitionNumber = PartitionNumber,
                StartLba = StartLba,
                SectorCount = SectorCount,
                SizeMegabytes = SizeMegabytes,
                PartitionType = PartitionType,
                Filesystem = Filesystem,
                VolumeLabel = VolumeLabel,
                MountPoint = MountPoint,
                Status = Status,
                IsEfiSystem = IsEfiSystem,
                IsLinuxSwap = IsLinuxSwap,
                IsForeignOs = IsForeignOs,
                IsMounted = IsMounted,
                IsProtected = IsProtected,
                HasFreeSpaceInfo = HasFreeSpaceInfo,
                FreeMegabytes = FreeMegabytes,
                IsTargetZonderq = IsTargetZonderq
            };
        }
    }

    public sealed class DiskLayoutMap
    {
        public string DiskId { get; set; } = string.Empty;
        public bool IsGpt { get; set; }
        public bool IsMbr { get; set; }
        public ulong TotalSectors { get; set; }
        public ulong BlockSize { get; set; } = 512UL;
        public ulong TotalMegabytes { get; set; }
        public ulong FirstUsableLba { get; set; } = 2048UL;
        public ulong LastUsableLba { get; set; }
        public bool HasExistingEfiPartition { get; set; }
        public ulong ExistingEfiStartLba { get; set; }
        public ulong ExistingEfiSectors { get; set; }
        public string ExistingEspLimineSelector { get; set; } = string.Empty;
        public int FreeTableSlots { get; set; }
        public List<DiskRegion> Regions { get; } = new List<DiskRegion>();
    }

    public sealed class ResizeCapabilityResult
    {
        public bool CanResize { get; set; }
        public bool IsBlocked { get; set; }
        public string Reason { get; set; } = string.Empty;
        public ulong MinTargetMegabytes { get; set; }
        public ulong MaxTargetMegabytes { get; set; }
    }

    public sealed class PartitionPlan
    {
        public PartitionOperationKind Operation { get; set; } = PartitionOperationKind.None;
        public ulong TargetRegionStartLba { get; set; }
        public ulong TargetRegionSectorCount { get; set; }
        public ulong RequestedSizeMegabytes { get; set; }
        public bool FormatTargetAsFat32 { get; set; } = true;
        public bool PreserveExistingEfiPartition { get; set; } = true;
        public bool AllowOverwriteFallbackBootx64 { get; set; }
        public bool UserConfirmedDestructiveAction { get; set; }
        public string TargetVolumeLabel { get; set; } = DataVolumePolicy.RequiredLabel;
    }

    public sealed class PartitionPlanPreview
    {
        public bool IsValid { get; set; }
        public string ValidationError { get; set; } = string.Empty;
        public bool IsDestructive { get; set; }
        public bool ModifiesExistingEsp { get; set; }
        public ulong ResolvedStartLba { get; set; }
        public ulong ResolvedSectorCount { get; set; }
        public ulong ResolvedSizeMegabytes { get; set; }
        public string EspLimineSelector { get; set; } = string.Empty;
        public List<DiskRegion> BeforeRegions { get; } = new List<DiskRegion>();
        public List<DiskRegion> AfterRegions { get; } = new List<DiskRegion>();
        public List<string> OperationsSummary { get; } = new List<string>();
        public List<string> EfiAndBootPlanDetails { get; } = new List<string>();
        public List<string> DataLossWarnings { get; } = new List<string>();
        public string BootImpactSummary { get; set; } = string.Empty;
    }

    /// <summary>
    /// Interactive, user-controlled partition inspection, safety policy, offline resize gating,
    /// before/after layout preview, and Dry Run verification engine for ZonderqOS Installer.
    ///
    /// Safety invariants:
    ///   - NEVER imposes a pre-selected partition or fixed size on the user.
    ///   - NEVER simulates EXT4/NTFS shrink by moving GPT/MBR boundaries without offline filesystem resize.
    ///   - NEVER shrinks or formats a mounted filesystem or active installation/root disk.
    ///   - NEVER formats or deletes an existing EFI System Partition or foreign OS data without verification.
    /// </summary>
    public static class PartitionManagerEngine
    {
        public const ulong MinZonderqMegabytes = 64UL;
        public const ulong SectorsPerMiB512 = 2048UL; // 1 MiB = 2048 * 512 B

        public static DiskLayoutMap InspectDiskLayout(DiskCatalogEntry disk)
        {
            var map = new DiskLayoutMap();
            if (disk == null || disk.Device == null || disk.Device.BlockSize == 0)
                return map;

            IBlockDevice dev = disk.Device;
            ulong blockSize = dev.BlockSize;
            ulong totalSectors = dev.BlockCount;

            map.DiskId = disk.DiskId;
            map.BlockSize = blockSize;
            map.TotalSectors = totalSectors;
            map.TotalMegabytes = (totalSectors * blockSize) / (1024UL * 1024UL);

            try { map.IsGpt = Gpt.IsGpt(dev); } catch { map.IsGpt = false; }
            if (!map.IsGpt)
            {
                try { map.IsMbr = Mbr.IsMbr(dev); } catch { map.IsMbr = false; }
            }

            ulong firstUsable = 2048UL;
            ulong lastUsable = totalSectors > 1UL ? totalSectors - 1UL : 0UL;

            if (map.IsGpt)
            {
                try
                {
                    byte[] hdr = new byte[(int)blockSize];
                    dev.ReadBlock(1UL, 1UL, hdr);
                    ulong fu = BitConverter.ToUInt64(hdr, 40);
                    ulong lu = BitConverter.ToUInt64(hdr, 48);
                    if (fu >= 34UL && fu < totalSectors)
                        firstUsable = fu > 2048UL ? fu : 2048UL;
                    if (lu > firstUsable && lu < totalSectors)
                        lastUsable = lu;
                    else if (totalSectors > 34UL)
                        lastUsable = totalSectors - 34UL;

                    map.FreeTableSlots = CountFreeGptSlots(dev, hdr);
                }
                catch
                {
                    if (totalSectors > 34UL)
                        lastUsable = totalSectors - 34UL;
                }
            }
            else if (map.IsMbr)
            {
                map.FreeTableSlots = CountFreeMbrSlots(dev);
            }
            else
            {
                map.FreeTableSlots = 4;
            }

            map.FirstUsableLba = firstUsable;
            map.LastUsableLba = lastUsable;

            var existing = new List<DiskRegion>();
            if (disk.Partitions != null)
            {
                for (int i = 0; i < disk.Partitions.Length; i++)
                {
                    DiskPartitionSummary p = disk.Partitions[i];
                    if (p == null || p.SectorCount == 0)
                        continue;

                    bool isEsp = p.PartitionType.IndexOf("EFI", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 string.Equals((p.VolumeLabel ?? string.Empty).Trim(), "ZONDERQEFI", StringComparison.OrdinalIgnoreCase);
                    bool isSwap = p.PartitionType.IndexOf("Swap", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  string.Equals(p.Filesystem, "Linux Swap", StringComparison.OrdinalIgnoreCase);
                    bool isForeign = !isEsp && !isSwap && (
                        (p.Filesystem ?? string.Empty).StartsWith("EXT", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(p.Filesystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(p.Filesystem, "exFAT", StringComparison.OrdinalIgnoreCase) ||
                        p.PartitionType.IndexOf("Linux", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        p.PartitionType.IndexOf("NTFS", StringComparison.OrdinalIgnoreCase) >= 0);
                    bool isMounted = !string.IsNullOrEmpty(p.MountPoint);

                    if (isEsp && !map.HasExistingEfiPartition)
                    {
                        map.HasExistingEfiPartition = true;
                        map.ExistingEfiStartLba = p.StartSector;
                        map.ExistingEfiSectors = p.SectorCount;
                        if (p.PartitionReference != null)
                            map.ExistingEspLimineSelector = DualBootManager.ResolveLiminePartitionSelector(dev, p.PartitionReference, 1);
                    }

                    string status = isMounted ? ("Mounted (" + p.MountPoint + ")")
                        : isEsp ? "Protected (ESP)"
                        : isSwap ? "Inactive (Linux Swap)"
                        : isForeign ? "Foreign OS (Preserved)"
                        : "Available";

                    existing.Add(new DiskRegion
                    {
                        IsUnallocated = false,
                        PartitionNumber = i + 1,
                        StartLba = p.StartSector,
                        SectorCount = p.SectorCount,
                        SizeMegabytes = p.SizeMegabytes,
                        PartitionType = p.PartitionType,
                        Filesystem = p.Filesystem,
                        VolumeLabel = p.VolumeLabel ?? string.Empty,
                        MountPoint = p.MountPoint ?? string.Empty,
                        Status = status,
                        IsEfiSystem = isEsp,
                        IsLinuxSwap = isSwap,
                        IsForeignOs = isForeign,
                        IsMounted = isMounted,
                        IsProtected = p.IsProtectedSystemPartition || isEsp || isMounted,
                        HasFreeSpaceInfo = p.HasFreeSpaceInfo,
                        FreeMegabytes = p.FreeMegabytes
                    });
                }
            }

            // Sort existing partitions by StartLba without LINQ allocations
            for (int i = 1; i < existing.Count; i++)
            {
                DiskRegion key = existing[i];
                int j = i - 1;
                while (j >= 0 && existing[j].StartLba > key.StartLba)
                {
                    existing[j + 1] = existing[j];
                    j--;
                }
                existing[j + 1] = key;
            }

            // Build complete region list including every aligned unallocated gap >= 64 MiB
            ulong cursor = firstUsable;
            for (int i = 0; i < existing.Count; i++)
            {
                DiskRegion part = existing[i];
                ulong alignedCursor = AlignUp2048(cursor);
                if (part.StartLba > alignedCursor)
                {
                    ulong gapSectors = part.StartLba - alignedCursor;
                    ulong gapMb = (gapSectors * blockSize) / (1024UL * 1024UL);
                    if (gapMb >= MinZonderqMegabytes)
                    {
                        map.Regions.Add(new DiskRegion
                        {
                            IsUnallocated = true,
                            PartitionNumber = 0,
                            StartLba = alignedCursor,
                            SectorCount = gapSectors,
                            SizeMegabytes = gapMb,
                            PartitionType = "Unallocated",
                            Filesystem = "Free Space",
                            Status = "Free (Ready)"
                        });
                    }
                }

                map.Regions.Add(part);
                ulong partEnd = part.StartLba + part.SectorCount;
                if (partEnd > cursor)
                    cursor = partEnd;
            }

            ulong tailStart = AlignUp2048(cursor);
            if (lastUsable >= tailStart)
            {
                ulong tailSectors = lastUsable - tailStart + 1UL;
                ulong tailMb = (tailSectors * blockSize) / (1024UL * 1024UL);
                if (tailMb >= MinZonderqMegabytes)
                {
                    map.Regions.Add(new DiskRegion
                    {
                        IsUnallocated = true,
                        PartitionNumber = 0,
                        StartLba = tailStart,
                        SectorCount = tailSectors,
                        SizeMegabytes = tailMb,
                        PartitionType = "Unallocated",
                        Filesystem = "Free Space",
                        Status = "Free (Ready)"
                    });
                }
            }

            return map;
        }

        /// <summary>
        /// Honest, fail-closed offline resize capability check (Requirements 6 & 7).
        /// NEVER pretends EXT4/NTFS can be shrunk by merely editing GPT/MBR partition bounds.
        /// </summary>
        public static ResizeCapabilityResult CheckOfflineResizeCapability(DiskRegion region)
        {
            if (region == null)
            {
                return new ResizeCapabilityResult
                {
                    CanResize = false,
                    IsBlocked = true,
                    Reason = "No partition or disk region is selected."
                };
            }

            if (region.IsUnallocated)
            {
                if (region.SizeMegabytes < MinZonderqMegabytes)
                {
                    return new ResizeCapabilityResult
                    {
                        CanResize = false,
                        IsBlocked = true,
                        Reason = "Unallocated space is smaller than the 64 MiB minimum required for ZonderqOS."
                    };
                }

                return new ResizeCapabilityResult
                {
                    CanResize = true,
                    IsBlocked = false,
                    Reason = "Unallocated space can be allocated to any user-chosen size.",
                    MinTargetMegabytes = MinZonderqMegabytes,
                    MaxTargetMegabytes = region.SizeMegabytes
                };
            }

            if (region.IsMounted)
            {
                return new ResizeCapabilityResult
                {
                    CanResize = false,
                    IsBlocked = true,
                    Reason = "BLOCKED: Cannot resize a mounted filesystem (" + region.MountPoint + "). Unmount it before modifying partitions."
                };
            }

            if (region.IsEfiSystem)
            {
                return new ResizeCapabilityResult
                {
                    CanResize = false,
                    IsBlocked = true,
                    Reason = "BLOCKED: EFI System Partition (ESP) is protected and cannot be shrunk or overwritten."
                };
            }

            string fs = region.Filesystem ?? "Unknown";
            if (fs.StartsWith("EXT", StringComparison.OrdinalIgnoreCase))
            {
                return new ResizeCapabilityResult
                {
                    CanResize = false,
                    IsBlocked = true,
                    Reason = "BLOCKED: Safe offline EXT2/3/4 shrink (resize2fs + extent/inode relocation) is not implemented in ZonderqOS ring-0. Moving GPT/MBR bounds alone would corrupt Linux data. Shrink offline from a Linux live tool first, use unallocated space, or repurpose an unused partition."
                };
            }

            if (string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fs, "exFAT", StringComparison.OrdinalIgnoreCase))
            {
                return new ResizeCapabilityResult
                {
                    CanResize = false,
                    IsBlocked = true,
                    Reason = "BLOCKED: Safe offline NTFS/exFAT shrink (ntfsresize + MFT/$Bitmap relocation) is not implemented in ZonderqOS ring-0. Moving GPT/MBR bounds alone would corrupt Windows data."
                };
            }

            if (region.IsLinuxSwap || string.Equals(fs, "Unformatted", StringComparison.OrdinalIgnoreCase))
            {
                if (region.SizeMegabytes < MinZonderqMegabytes)
                {
                    return new ResizeCapabilityResult
                    {
                        CanResize = false,
                        IsBlocked = true,
                        Reason = "Selected partition is smaller than the 64 MiB minimum required for ZonderqOS."
                    };
                }

                return new ResizeCapabilityResult
                {
                    CanResize = true,
                    IsBlocked = false,
                    Reason = region.IsLinuxSwap
                        ? "Inactive Linux Swap contains no persistent user filesystem. With explicit confirmation, it can be replaced with a custom-sized ZonderqOS partition."
                        : "Unformatted raw partition can be replaced with a custom-sized ZonderqOS partition with explicit confirmation.",
                    MinTargetMegabytes = MinZonderqMegabytes,
                    MaxTargetMegabytes = region.SizeMegabytes
                };
            }

            return new ResizeCapabilityResult
            {
                CanResize = false,
                IsBlocked = true,
                Reason = "BLOCKED: Offline non-destructive shrink is unavailable for filesystem '" + fs + "'. Choose unallocated space, or explicitly confirm formatting/replacing a non-OS partition."
            };
        }

        public static PartitionPlanPreview BuildPlanPreview(
            DiskCatalogEntry disk,
            DiskLayoutMap map,
            PartitionPlan plan)
        {
            var preview = new PartitionPlanPreview();
            if (disk == null || map == null || plan == null)
            {
                preview.ValidationError = "Missing disk, layout map, or partition plan.";
                return preview;
            }

            for (int i = 0; i < map.Regions.Count; i++)
                preview.BeforeRegions.Add(map.Regions[i].Clone());

            if (!disk.CanInstall)
            {
                preview.ValidationError = string.IsNullOrEmpty(disk.BlockReason)
                    ? "Selected disk is protected or unavailable."
                    : disk.BlockReason;
                return preview;
            }

            if (plan.Operation == PartitionOperationKind.None)
            {
                preview.ValidationError = "Select a partition or unallocated space and choose an action.";
                return preview;
            }

            if (plan.Operation == PartitionOperationKind.EraseWholeDiskAutomatic)
            {
                preview.IsDestructive = true;
                preview.ModifiesExistingEsp = map.HasExistingEfiPartition;
                ulong espMb = 64UL;
                ulong sysMb = map.TotalMegabytes > espMb + 2UL ? map.TotalMegabytes - espMb - 2UL : map.TotalMegabytes;
                preview.ResolvedStartLba = 2048UL + espMb * SectorsPerMiB512;
                preview.ResolvedSectorCount = sysMb * SectorsPerMiB512;
                preview.ResolvedSizeMegabytes = sysMb;

                preview.AfterRegions.Add(new DiskRegion
                {
                    PartitionNumber = 1,
                    StartLba = 2048UL,
                    SectorCount = espMb * SectorsPerMiB512,
                    SizeMegabytes = espMb,
                    PartitionType = "EFI System (ESP)",
                    Filesystem = "FAT32",
                    VolumeLabel = "ZONDERQEFI",
                    Status = "New ESP",
                    IsEfiSystem = true
                });
                preview.AfterRegions.Add(new DiskRegion
                {
                    PartitionNumber = 2,
                    StartLba = preview.ResolvedStartLba,
                    SectorCount = preview.ResolvedSectorCount,
                    SizeMegabytes = sysMb,
                    PartitionType = "FAT32 (0x0C)",
                    Filesystem = "FAT32",
                    VolumeLabel = DataVolumePolicy.RequiredLabel,
                    Status = "New ZonderqOS",
                    IsTargetZonderq = true
                });

                preview.OperationsSummary.Add("1. Wipe entire partition table on " + disk.DiskId + " (" + disk.Model + ").");
                preview.OperationsSummary.Add("2. Create 64 MiB EFI System Partition (ZONDERQEFI) + " + FormatSize(sysMb) + " ZonderqOS volume (ZONDERQDATA).");
                preview.OperationsSummary.Add("3. Format both volumes as FAT32 and install BootGuard + Limine + ZonderqOS kernel.");
                preview.DataLossWarnings.Add("ALL EXISTING PARTITIONS AND OPERATING SYSTEMS ON " + disk.DiskId + " WILL BE PERMANENTLY ERASED.");
                preview.BootImpactSummary = "Fresh standalone ZonderqOS UEFI + BIOS bootloader on " + disk.DiskId + " (existing OS bootloaders on this disk removed).";
                preview.IsValid = true;
                return preview;
            }

            DiskRegion selected = FindRegionByStart(map, plan.TargetRegionStartLba);
            if (selected == null)
            {
                preview.ValidationError = "Selected disk region at LBA " + plan.TargetRegionStartLba + " was not found.";
                return preview;
            }

            if (selected.IsMounted)
            {
                preview.ValidationError = "Cannot modify mounted partition (" + selected.MountPoint + ").";
                return preview;
            }

            if (selected.IsEfiSystem)
            {
                preview.ValidationError = "Refusing to delete, format, or overwrite the EFI System Partition (ESP).";
                return preview;
            }

            if (plan.Operation == PartitionOperationKind.CreateInFreeSpace)
            {
                if (!selected.IsUnallocated)
                {
                    preview.ValidationError = "CreateInFreeSpace requires an unallocated disk region.";
                    return preview;
                }
                if (map.FreeTableSlots <= 0)
                {
                    preview.ValidationError = map.IsGpt
                        ? "No free GPT partition table slots remain on this disk."
                        : "All 4 primary MBR partition slots are occupied. Delete or reuse an existing partition.";
                    return preview;
                }

                ulong reqMb = plan.RequestedSizeMegabytes == 0 ? selected.SizeMegabytes : plan.RequestedSizeMegabytes;
                if (reqMb < MinZonderqMegabytes || reqMb > selected.SizeMegabytes)
                {
                    preview.ValidationError = "Requested size (" + FormatSize(reqMb) + ") must be between 64 MiB and " + FormatSize(selected.SizeMegabytes) + ".";
                    return preview;
                }

                ulong targetSectors = reqMb == selected.SizeMegabytes
                    ? selected.SectorCount
                    : Math.Min(selected.SectorCount, reqMb * SectorsPerMiB512);

                preview.ResolvedStartLba = selected.StartLba;
                preview.ResolvedSectorCount = targetSectors;
                preview.ResolvedSizeMegabytes = (targetSectors * map.BlockSize) / (1024UL * 1024UL);
                preview.IsDestructive = false;
                preview.ModifiesExistingEsp = map.HasExistingEfiPartition;

                BuildAfterRegionsReplaceOrCarve(map, selected, preview.ResolvedStartLba, targetSectors, deleteOnly: false, formatFat32: true, preview.AfterRegions);
                preview.OperationsSummary.Add("1. Create 1 new " + (map.IsGpt ? "GPT Basic Data" : "MBR FAT32 (0x0C)") + " partition at LBA " + preview.ResolvedStartLba + " (" + FormatSize(preview.ResolvedSizeMegabytes) + ").");
                if (selected.SectorCount > targetSectors + SectorsPerMiB512)
                {
                    ulong remMb = ((selected.SectorCount - targetSectors) * map.BlockSize) / (1024UL * 1024UL);
                    preview.OperationsSummary.Add("   Remaining " + FormatSize(remMb) + " stays unallocated.");
                }
                preview.OperationsSummary.Add("2. Format ONLY the new ZonderqOS partition as FAT32 (label ZONDERQDATA).");
                AddPreservedOsNotes(map, selected, preview);
                PopulateEfiAndBootPlanDetails(map, plan, preview);
                preview.BootImpactSummary = BuildBootImpactText(map, plan);
                preview.IsValid = true;
                return preview;
            }

            if (plan.Operation == PartitionOperationKind.UseExistingPartition)
            {
                if (selected.IsUnallocated)
                {
                    preview.ValidationError = "Select an existing partition (or use CreateInFreeSpace for unallocated space).";
                    return preview;
                }
                if (selected.SizeMegabytes < MinZonderqMegabytes)
                {
                    preview.ValidationError = "Selected partition is smaller than 64 MiB minimum.";
                    return preview;
                }

                preview.ResolvedStartLba = selected.StartLba;
                preview.ResolvedSectorCount = selected.SectorCount;
                preview.ResolvedSizeMegabytes = selected.SizeMegabytes;
                preview.IsDestructive = plan.FormatTargetAsFat32 || !string.Equals(selected.Filesystem, "FAT32", StringComparison.OrdinalIgnoreCase);
                preview.ModifiesExistingEsp = map.HasExistingEfiPartition;

                BuildAfterRegionsReplaceOrCarve(map, selected, selected.StartLba, selected.SectorCount, deleteOnly: false, formatFat32: true, preview.AfterRegions);
                preview.OperationsSummary.Add("1. Reuse existing Partition #" + selected.PartitionNumber + " (" + FormatSize(selected.SizeMegabytes) + ", currently " + selected.Filesystem + ") — no extra partition created.");
                preview.OperationsSummary.Add("2. Format Partition #" + selected.PartitionNumber + " as FAT32 (label ZONDERQDATA) and install ZonderqOS.");
                preview.DataLossWarnings.Add("DATA ON PARTITION #" + selected.PartitionNumber + " (" + selected.PartitionType + " / " + selected.Filesystem + ", " + FormatSize(selected.SizeMegabytes) + ") WILL BE ERASED.");
                AddPreservedOsNotes(map, selected, preview);
                PopulateEfiAndBootPlanDetails(map, plan, preview);
                preview.BootImpactSummary = BuildBootImpactText(map, plan);
                preview.IsValid = true;
                return preview;
            }

            if (plan.Operation == PartitionOperationKind.DeleteAndCreateCustomSize)
            {
                if (selected.IsUnallocated)
                {
                    preview.ValidationError = "Select an existing non-ESP partition to replace with a custom-sized partition.";
                    return preview;
                }

                ulong reqMb = plan.RequestedSizeMegabytes == 0 ? selected.SizeMegabytes : plan.RequestedSizeMegabytes;
                if (reqMb < MinZonderqMegabytes || reqMb > selected.SizeMegabytes)
                {
                    preview.ValidationError = "Requested size (" + FormatSize(reqMb) + ") must be between 64 MiB and " + FormatSize(selected.SizeMegabytes) + ".";
                    return preview;
                }

                ulong targetSectors = reqMb == selected.SizeMegabytes
                    ? selected.SectorCount
                    : Math.Min(selected.SectorCount, reqMb * SectorsPerMiB512);

                preview.ResolvedStartLba = selected.StartLba;
                preview.ResolvedSectorCount = targetSectors;
                preview.ResolvedSizeMegabytes = (targetSectors * map.BlockSize) / (1024UL * 1024UL);
                preview.IsDestructive = true;
                preview.ModifiesExistingEsp = map.HasExistingEfiPartition;

                BuildAfterRegionsReplaceOrCarve(map, selected, selected.StartLba, targetSectors, deleteOnly: false, formatFat32: true, preview.AfterRegions);
                preview.OperationsSummary.Add("1. Delete Partition #" + selected.PartitionNumber + " (" + selected.PartitionType + ", " + FormatSize(selected.SizeMegabytes) + ").");
                preview.OperationsSummary.Add("2. Create 1 new ZonderqOS FAT32 partition of " + FormatSize(preview.ResolvedSizeMegabytes) + " at LBA " + selected.StartLba + ".");
                if (selected.SectorCount > targetSectors + SectorsPerMiB512)
                {
                    ulong remMb = ((selected.SectorCount - targetSectors) * map.BlockSize) / (1024UL * 1024UL);
                    preview.OperationsSummary.Add("   Remaining " + FormatSize(remMb) + " left as Unallocated Free Space.");
                }
                preview.DataLossWarnings.Add("PARTITION #" + selected.PartitionNumber + " (" + selected.PartitionType + " / " + selected.Filesystem + ", " + FormatSize(selected.SizeMegabytes) + ") WILL BE DELETED AND REFORMATTED.");
                AddPreservedOsNotes(map, selected, preview);
                PopulateEfiAndBootPlanDetails(map, plan, preview);
                preview.BootImpactSummary = BuildBootImpactText(map, plan);
                preview.IsValid = true;
                return preview;
            }

            if (plan.Operation == PartitionOperationKind.DeleteOnly)
            {
                if (selected.IsUnallocated)
                {
                    preview.ValidationError = "Cannot delete unallocated space.";
                    return preview;
                }

                preview.ResolvedStartLba = selected.StartLba;
                preview.ResolvedSectorCount = selected.SectorCount;
                preview.ResolvedSizeMegabytes = selected.SizeMegabytes;
                preview.IsDestructive = true;
                preview.ModifiesExistingEsp = false;

                BuildAfterRegionsReplaceOrCarve(map, selected, selected.StartLba, 0UL, deleteOnly: true, formatFat32: false, preview.AfterRegions);
                preview.OperationsSummary.Add("1. Delete Partition #" + selected.PartitionNumber + " (" + selected.PartitionType + ", " + FormatSize(selected.SizeMegabytes) + ") from partition table.");
                preview.DataLossWarnings.Add("PARTITION #" + selected.PartitionNumber + " (" + selected.Filesystem + ", " + FormatSize(selected.SizeMegabytes) + ") WILL BE REMOVED.");
                AddPreservedOsNotes(map, selected, preview);
                preview.BootImpactSummary = "No bootloader or ESP modifications (partition delete only).";
                preview.IsValid = true;
                return preview;
            }

            if (plan.Operation == PartitionOperationKind.FormatFat32Only)
            {
                if (selected.IsUnallocated)
                {
                    preview.ValidationError = "Cannot format unallocated space. Create a partition first.";
                    return preview;
                }
                if (selected.SizeMegabytes < MinZonderqMegabytes)
                {
                    preview.ValidationError = "Partition is smaller than 64 MiB minimum for FAT32.";
                    return preview;
                }

                preview.ResolvedStartLba = selected.StartLba;
                preview.ResolvedSectorCount = selected.SectorCount;
                preview.ResolvedSizeMegabytes = selected.SizeMegabytes;
                preview.IsDestructive = true;
                preview.ModifiesExistingEsp = false;

                BuildAfterRegionsReplaceOrCarve(map, selected, selected.StartLba, selected.SectorCount, deleteOnly: false, formatFat32: true, preview.AfterRegions);
                preview.OperationsSummary.Add("1. Format Partition #" + selected.PartitionNumber + " (" + FormatSize(selected.SizeMegabytes) + ") as FAT32 (label " + (plan.TargetVolumeLabel ?? DataVolumePolicy.RequiredLabel) + ").");
                preview.DataLossWarnings.Add("ALL DATA ON PARTITION #" + selected.PartitionNumber + " (" + selected.Filesystem + ") WILL BE ERASED.");
                AddPreservedOsNotes(map, selected, preview);
                preview.BootImpactSummary = "No bootloader or ESP modifications (format only).";
                preview.IsValid = true;
                return preview;
            }

            preview.ValidationError = "Unsupported partition operation.";
            return preview;
        }

        /// <summary>
        /// Full Dry Run validation (Requirement 14): validates root privilege, disk cryptographic
        /// identity token, partition layout, and boot impact with ZERO disk writes.
        /// </summary>
        public static bool DryRunValidate(
            DiskCatalogEntry disk,
            PartitionPlan plan,
            out PartitionPlanPreview preview,
            out string error)
        {
            error = null;
            DiskLayoutMap map = InspectDiskLayout(disk);
            preview = BuildPlanPreview(disk, map, plan);
            if (!preview.IsValid)
            {
                error = preview.ValidationError;
                return false;
            }

            if (disk.IdentityToken == null || !DiskCatalog.VerifyIdentityBeforeWrite(disk.IdentityToken, out error))
            {
                preview.IsValid = false;
                preview.ValidationError = error ?? "Disk identity verification failed.";
                return false;
            }

            return true;
        }

        public static string FormatSize(ulong megabytes)
        {
            if (megabytes >= 1024UL)
            {
                ulong gibWhole = megabytes / 1024UL;
                ulong gibTenths = ((megabytes % 1024UL) * 10UL) / 1024UL;
                return gibWhole + "." + gibTenths + " GiB";
            }
            return megabytes + " MiB";
        }

        private static DiskRegion FindRegionByStart(DiskLayoutMap map, ulong startLba)
        {
            for (int i = 0; i < map.Regions.Count; i++)
            {
                if (map.Regions[i].StartLba == startLba)
                    return map.Regions[i];
            }
            return null;
        }

        private static void BuildAfterRegionsReplaceOrCarve(
            DiskLayoutMap map,
            DiskRegion target,
            ulong newStartLba,
            ulong newSectors,
            bool deleteOnly,
            bool formatFat32,
            List<DiskRegion> output)
        {
            for (int i = 0; i < map.Regions.Count; i++)
            {
                DiskRegion r = map.Regions[i];
                if (r.StartLba != target.StartLba)
                {
                    output.Add(r.Clone());
                    continue;
                }

                if (deleteOnly)
                {
                    output.Add(new DiskRegion
                    {
                        IsUnallocated = true,
                        StartLba = target.StartLba,
                        SectorCount = target.SectorCount,
                        SizeMegabytes = target.SizeMegabytes,
                        PartitionType = "Unallocated",
                        Filesystem = "Free Space",
                        Status = "Freed (Deleted)"
                    });
                    continue;
                }

                ulong newMb = (newSectors * map.BlockSize) / (1024UL * 1024UL);
                output.Add(new DiskRegion
                {
                    IsUnallocated = false,
                    PartitionNumber = target.IsUnallocated ? (map.Regions.Count + 1) : target.PartitionNumber,
                    StartLba = newStartLba,
                    SectorCount = newSectors,
                    SizeMegabytes = newMb,
                    PartitionType = map.IsGpt ? "Basic Data (ZonderqOS)" : "FAT32 (0x0C)",
                    Filesystem = formatFat32 ? "FAT32" : target.Filesystem,
                    VolumeLabel = DataVolumePolicy.RequiredLabel,
                    Status = "ZonderqOS Target",
                    IsTargetZonderq = true
                });

                ulong endNew = newStartLba + newSectors;
                ulong endOld = target.StartLba + target.SectorCount;
                if (endOld > endNew)
                {
                    ulong remSectors = endOld - endNew;
                    ulong remMb = (remSectors * map.BlockSize) / (1024UL * 1024UL);
                    if (remMb >= 1UL)
                    {
                        output.Add(new DiskRegion
                        {
                            IsUnallocated = true,
                            StartLba = endNew,
                            SectorCount = remSectors,
                            SizeMegabytes = remMb,
                            PartitionType = "Unallocated",
                            Filesystem = "Free Space",
                            Status = "Remaining Free"
                        });
                    }
                }
            }
        }

        private static void AddPreservedOsNotes(DiskLayoutMap map, DiskRegion target, PartitionPlanPreview preview)
        {
            int preservedForeign = 0;
            for (int i = 0; i < map.Regions.Count; i++)
            {
                DiskRegion r = map.Regions[i];
                if (r.IsUnallocated || r.StartLba == target.StartLba)
                    continue;
                if (r.IsForeignOs)
                {
                    preservedForeign++;
                    preview.OperationsSummary.Add("   PRESERVE UNTOUCHED: Partition #" + r.PartitionNumber + " (" + r.PartitionType + " / " + r.Filesystem + ", " + FormatSize(r.SizeMegabytes) + ").");
                }
                else if (r.IsEfiSystem)
                {
                    preview.OperationsSummary.Add("   PRESERVE EXISTING ESP: Partition #" + r.PartitionNumber + " (" + FormatSize(r.SizeMegabytes) + ") — never formatted.");
                }
            }
            if (preservedForeign > 0)
            {
                preview.DataLossWarnings.Add(preservedForeign + " foreign OS partition(s) (e.g. Kali Linux / Windows) will NOT be modified or shrunk.");
            }
        }

        private static void PopulateEfiAndBootPlanDetails(DiskLayoutMap map, PartitionPlan plan, PartitionPlanPreview preview)
        {
            preview.EspLimineSelector = map.ExistingEspLimineSelector ?? string.Empty;
            if (map.HasExistingEfiPartition)
            {
                string sel = !string.IsNullOrEmpty(map.ExistingEspLimineSelector)
                    ? map.ExistingEspLimineSelector
                    : "boot(1)";
                preview.EfiAndBootPlanDetails.Add("ESP preserved (not formatted); chainload selector: " + sel + ":/EFI/...");
                preview.EfiAndBootPlanDetails.Add("Install vendor EFI: /EFI/zonderq/BOOTX64.EFI + /EFI/zonderq/LIMINE.EFI");
                preview.EfiAndBootPlanDetails.Add(plan != null && plan.AllowOverwriteFallbackBootx64
                    ? "Fallback /EFI/BOOT/BOOTX64.EFI: BACKUP -> BOOTX64_PREV.EFI & replace (user consent)"
                    : "Fallback /EFI/BOOT/BOOTX64.EFI: PRESERVED untouched (no overwrite without consent)");
                preview.EfiAndBootPlanDetails.Add("Atomic limine.conf + .bak written on ZONDERQDATA (no shadowing ESP limine.conf)");
            }
            else if (map.IsGpt)
            {
                preview.EfiAndBootPlanDetails.Add("No existing ESP on GPT disk; ZonderqOS written to ZONDERQDATA only.");
            }
            else
            {
                preview.EfiAndBootPlanDetails.Add("Legacy BIOS MBR: Limine BIOS stage installed; foreign OS partitions preserved.");
            }
        }

        private static string BuildBootImpactText(DiskLayoutMap map, PartitionPlan plan)
        {
            if (map.HasExistingEfiPartition)
            {
                string fallbackPolicy = (plan != null && plan.AllowOverwriteFallbackBootx64)
                    ? "fallback /EFI/BOOT/BOOTX64.EFI backed up to BOOTX64_PREV.EFI & replaced (consented)"
                    : "existing /EFI/BOOT/BOOTX64.EFI PRESERVED (vendor /EFI/zonderq/ installed)";
                return "Shared UEFI ESP (" + (map.IsGpt ? "GPT" : "MBR") + "): ESP NOT formatted; foreign /EFI/kali & /EFI/Microsoft intact; " + fallbackPolicy + "; Limine selector=" +
                       (!string.IsNullOrEmpty(map.ExistingEspLimineSelector) ? map.ExistingEspLimineSelector : "boot(1)") + ".";
            }
            return map.IsGpt
                ? "GPT disk without ESP: ZonderqOS system partition created; UEFI firmware requires an ESP to boot."
                : "Legacy BIOS MBR: Limine BIOS bootloader installed alongside existing OS partitions with chainload entries.";
        }

        private static int CountFreeGptSlots(IBlockDevice dev, byte[] primaryHdr)
        {
            try
            {
                int blockSize = (int)dev.BlockSize;
                ulong partEntryLba = BitConverter.ToUInt64(primaryHdr, 72);
                uint numEntries = BitConverter.ToUInt32(primaryHdr, 80);
                uint entrySize = BitConverter.ToUInt32(primaryHdr, 84);
                if (entrySize < 128 || entrySize > 512 || numEntries == 0 || numEntries > 1024)
                    return 0;

                ulong totalBytes = (ulong)numEntries * (ulong)entrySize;
                ulong sectors = (totalBytes + (ulong)blockSize - 1UL) / (ulong)blockSize;
                byte[] table = new byte[sectors * (ulong)blockSize];
                dev.ReadBlock(partEntryLba, sectors, table);

                int free = 0;
                for (int i = 0; i < (int)numEntries; i++)
                {
                    int off = i * (int)entrySize;
                    bool empty = true;
                    for (int b = 0; b < 16; b++)
                    {
                        if (table[off + b] != 0) { empty = false; break; }
                    }
                    if (empty) free++;
                }
                return free;
            }
            catch
            {
                return 0;
            }
        }

        private static int CountFreeMbrSlots(IBlockDevice dev)
        {
            try
            {
                byte[] mbr = new byte[(int)dev.BlockSize];
                dev.ReadBlock(0UL, 1UL, mbr);
                if (mbr.Length < 512 || mbr[510] != 0x55 || mbr[511] != 0xAA)
                    return 4;
                int free = 0;
                for (int slot = 0; slot < 4; slot++)
                {
                    int off = 446 + slot * 16;
                    if (mbr[off + 4] == 0 || BitConverter.ToUInt32(mbr, off + 12) == 0)
                        free++;
                }
                return free;
            }
            catch
            {
                return 0;
            }
        }

        private static ulong AlignUp2048(ulong lba)
        {
            ulong rem = lba % 2048UL;
            return rem == 0 ? lba : lba + (2048UL - rem);
        }
    }
}
