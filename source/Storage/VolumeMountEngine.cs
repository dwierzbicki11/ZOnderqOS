using System;
using System.Collections.Generic;
using System.IO;
using Cosmos.Kernel.HAL.Devices.Storage;
using Cosmos.Kernel.System.FileSystem;
using Cosmos.Kernel.System.FileSystem.Fat;
using Cosmos.Kernel.System.Storage;
using ZonderqOS.GUI;

namespace ZonderqOS.Storage
{
    public sealed class MountedSecondaryVolume
    {
        public Partition Partition { get; set; }
        public IBlockDevice HostDevice { get; set; }
        public string MountPoint { get; set; } = string.Empty;
        public string VfsName { get; set; } = string.Empty;
        public string Filesystem { get; set; } = "FAT32";
        public string VolumeLabel { get; set; } = string.Empty;
        public bool IsReadOnly { get; set; }
        public bool IsUsbStorage { get; set; }
    }

    /// <summary>
    /// Device-bound secondary FAT12/16/32 and USB Mass Storage mount engine.
    /// Always binds FatFileSystemType directly to a verified Partition object
    /// (never mutable numeric index strings) and refuses to mount EFI System
    /// Partitions, active root duplicates, or unsupported filesystems (EXT4/NTFS).
    /// </summary>
    public static class VolumeMountEngine
    {
        private static readonly object Sync = new object();
        private static readonly List<MountedSecondaryVolume> ActiveMounts = new List<MountedSecondaryVolume>(8);
        private static int mountSequence;
        private static bool hooksInitialized;

        public static void EnsureClipboardHooksBound()
        {
            if (hooksInitialized)
                return;
            hooksInitialized = true;

            FileClipboard.ReadOnlyMountChecker = FileStoragePolicy.IsReadOnlyMountPath;
            FileClipboard.WriteScopeEnter = FileStoragePolicy.BeginWriteScope;
            FileClipboard.WriteScopeExit = FileStoragePolicy.EndWriteScope;
            FileClipboard.FreeSpaceBytesResolver = ResolveFreeSpaceBytesForPath;
        }

        public static bool TryGetActiveMountPoint(Partition partition, out string mountPoint)
        {
            mountPoint = null;
            if (partition == null)
                return false;

            lock (Sync)
            {
                for (int i = 0; i < ActiveMounts.Count; i++)
                {
                    if (object.ReferenceEquals(ActiveMounts[i].Partition, partition))
                    {
                        if (IsMountPointRegisteredInVfs(ActiveMounts[i].MountPoint))
                        {
                            mountPoint = ActiveMounts[i].MountPoint;
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        public static bool TryGetMountByPath(string mountPoint, out MountedSecondaryVolume info)
        {
            info = null;
            string norm = FileStoragePolicy.NormalizePath(mountPoint);
            if (string.IsNullOrEmpty(norm))
                return false;

            lock (Sync)
            {
                for (int i = 0; i < ActiveMounts.Count; i++)
                {
                    if (string.Equals(ActiveMounts[i].MountPoint, norm, StringComparison.OrdinalIgnoreCase))
                    {
                        info = ActiveMounts[i];
                        return true;
                    }
                }
            }

            return false;
        }

        public static bool IsVolumeMountedReadOnly(string mountPoint)
        {
            if (TryGetMountByPath(mountPoint, out MountedSecondaryVolume info))
                return info.IsReadOnly;
            return FileStoragePolicy.IsReadOnlyMountPath(mountPoint);
        }

        public static bool TryMountPartition(
            int partitionIndex,
            string requestedMountPoint,
            bool forceReadOnly,
            out string mountPoint,
            out string error)
        {
            EnsureClipboardHooksBound();
            mountPoint = null;
            error = null;

            lock (Sync)
            {
                try
                {
                    var partitions = StorageManager.Partitions;
                    if (partitions == null || partitionIndex < 0 || partitionIndex >= partitions.Count)
                    {
                        error = "Invalid partition index: " + partitionIndex;
                        return false;
                    }

                    Partition part = partitions[partitionIndex];
                    if (part == null || part.Host == null)
                    {
                        error = "Partition or backing storage device is unavailable.";
                        return false;
                    }

                    // Never double-mount the active system root or RAM root.
                    if (RamRootVolume.IsRamPartition(part) ||
                        DataVolumePolicy.IsSelectedDataPartition(part))
                    {
                        error = "Active system root is already mounted at '/'.";
                        return false;
                    }

                    // If already mounted, return existing mount point cleanly.
                    if (TryGetActiveMountPoint(part, out string existingMount))
                    {
                        mountPoint = existingMount;
                        return true;
                    }

                    // Verify physical readability before attempting mount.
                    if (!VerifyPartitionReadable(part))
                    {
                        error = "Storage device is disconnected or unreadable (I/O error).";
                        return false;
                    }

                    // Inspect disk and partition metadata (read-only).
                    DiskCatalogEntry diskInfo = DiskCatalog.InspectDevice(part.Host, -1, 0);
                    bool isEsp = false;
                    string fs = FilesystemSignatureProbe.ProbePartitionFilesystem(part, out string label);
                    if (diskInfo != null && diskInfo.Partitions != null)
                    {
                        for (int i = 0; i < diskInfo.Partitions.Length; i++)
                        {
                            var ps = diskInfo.Partitions[i];
                            if (ps != null && ps.StartSector == part.StartSector)
                            {
                                if (ps.PartitionType.IndexOf("EFI", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    string.Equals((ps.VolumeLabel ?? string.Empty).Trim(), "ZONDERQEFI", StringComparison.OrdinalIgnoreCase))
                                {
                                    isEsp = true;
                                }
                                break;
                            }
                        }
                    }

                    if (isEsp)
                    {
                        error = "Blocked: EFI System Partition (ESP) is protected from interactive mounting.";
                        return false;
                    }

                    if (!string.Equals(fs, "FAT32", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(fs, "FAT16", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(fs, "FAT12", StringComparison.OrdinalIgnoreCase))
                    {
                        error = "Unsupported filesystem '" + fs + "': stock Cosmos " + ZonderqOS.SystemCore.KernelBuildInfo.CosmosSdkVersion + " VFS only mounts FAT12/16/32 (EXT4/NTFS remain read-only protected).";
                        return false;
                    }

                    bool isReadOnly = forceReadOnly || (diskInfo != null && diskInfo.IsReadOnly);
#pragma warning disable COSMOS0003
                    if (part.Host is IRemovableMedia removable && removable.IsReadOnly)
                        isReadOnly = true;
#pragma warning restore COSMOS0003
                    if (LimineBootMediaDetector.IsBootOrInstallationMedia(part.Host))
                        isReadOnly = true;

                    bool isUsb = diskInfo != null &&
                        diskInfo.InterfaceType.IndexOf("USB", StringComparison.OrdinalIgnoreCase) >= 0;

                    string targetMount;
                    if (!string.IsNullOrWhiteSpace(requestedMountPoint))
                    {
                        if (!FileStoragePolicy.ValidateAndNormalizePath("/", requestedMountPoint, out targetMount, out string pathErr))
                        {
                            error = "Invalid mount point: " + pathErr;
                            return false;
                        }
                        if (targetMount == "/" || FileStoragePolicy.IsProtectedSystemPath(targetMount, out _))
                        {
                            error = "Cannot mount onto protected system directory '" + targetMount + "'.";
                            return false;
                        }
                        if (IsMountPointRegisteredInVfs(targetMount))
                        {
                            error = "Mount point '" + targetMount + "' is already in use.";
                            return false;
                        }
                    }
                    else
                    {
                        targetMount = AllocateMountPoint(isUsb ? "/mnt/usb" : "/mnt/vol");
                        if (string.IsNullOrEmpty(targetMount))
                        {
                            error = "No free mount point slot available under /mnt.";
                            return false;
                        }
                    }

                    if (!Directory.Exists("/mnt"))
                        Directory.CreateDirectory("/mnt");
                    if (!Directory.Exists(targetMount))
                        Directory.CreateDirectory(targetMount);

                    mountSequence++;
                    string vfsName = "zvolfat_" + mountSequence;
                    var fatDriver = new FatFileSystemType(part);
                    if (!VfsManager.RegisterFileSystem(vfsName, fatDriver))
                    {
                        error = "Could not register device-bound FAT driver '" + vfsName + "'.";
                        return false;
                    }

                    MountFlags flags = isReadOnly ? MountFlags.ReadOnly : MountFlags.None;
                    if (!VfsManager.TryMount(vfsName, ReadOnlySpan<char>.Empty, flags, targetMount, out _))
                    {
                        error = "VFS rejected mounting " + fs + " volume at " + targetMount + ".";
                        return false;
                    }

                    if (isReadOnly)
                        FileStoragePolicy.RegisterReadOnlyMount(targetMount);

                    ActiveMounts.Add(new MountedSecondaryVolume
                    {
                        Partition = part,
                        HostDevice = part.Host,
                        MountPoint = targetMount,
                        VfsName = vfsName,
                        Filesystem = fs,
                        VolumeLabel = label ?? string.Empty,
                        IsReadOnly = isReadOnly,
                        IsUsbStorage = isUsb
                    });

                    mountPoint = targetMount;
                    try
                    {
                        NotificationService.Post(
                            NotificationKind.Storage,
                            "STORAGE",
                            (isUsb ? "USB volume mounted" : "Volume mounted") + (isReadOnly ? " (Read-Only)" : ""),
                            targetMount + (string.IsNullOrEmpty(label) ? "" : (" [" + label + "]")));
                    }
                    catch { }

                    return true;
                }
                catch (Exception ex)
                {
                    error = "Mount failed: " + ex.Message;
                    return false;
                }
            }
        }

        public static bool TryUnmountByPath(string mountPoint, out string error)
        {
            error = null;
            string norm = FileStoragePolicy.NormalizePath(mountPoint);
            if (string.IsNullOrEmpty(norm) || norm == "/")
            {
                error = "Active system root '/' cannot be unmounted.";
                return false;
            }

            if (FileStoragePolicy.HasActiveWritesOnMount(norm))
            {
                error = "Cannot unmount '" + norm + "': file write operation is in progress. Wait or cancel first.";
                return false;
            }

            lock (Sync)
            {
                try
                {
                    if (IsMountPointRegisteredInVfs(norm) && !VfsManager.TryUnmount(norm))
                    {
                        error = "VFS unmount failed: volume '" + norm + "' may still be in use.";
                        return false;
                    }

                    RemoveTrackingLocked(norm);
                    FileStoragePolicy.UnregisterReadOnlyMount(norm);
                    try
                    {
                        NotificationService.Post(
                            NotificationKind.Storage,
                            "STORAGE",
                            "Safe to remove volume",
                            "Unmounted " + norm);
                    }
                    catch { }

                    return true;
                }
                catch (Exception ex)
                {
                    error = "Unmount error: " + ex.Message;
                    return false;
                }
            }
        }

        public static void NotifyUnmounted(string mountPoint)
        {
            string norm = FileStoragePolicy.NormalizePath(mountPoint);
            if (string.IsNullOrEmpty(norm))
                return;

            lock (Sync)
            {
                RemoveTrackingLocked(norm);
                FileStoragePolicy.UnregisterReadOnlyMount(norm);
            }
        }

        /// <summary>
        /// Evicts mounts whose backing storage device disappeared or became unreadable
        /// and rescans partitions on non-active devices (e.g. reconnected USB flash drives).
        /// </summary>
        public static void RescanStorageAndPruneDetached(
            out int deviceCount,
            out int partitionCount,
            out int detachedCount)
        {
            deviceCount = 0;
            partitionCount = 0;
            detachedCount = 0;

            lock (Sync)
            {
                // 1. Prune mounts whose physical device disappeared or failed sector 0 read.
                for (int i = ActiveMounts.Count - 1; i >= 0; i--)
                {
                    var m = ActiveMounts[i];
                    if (!IsDeviceStillPresent(m.HostDevice) || !VerifyPartitionReadable(m.Partition))
                    {
                        try { VfsManager.TryUnmount(m.MountPoint); } catch { }
                        FileStoragePolicy.UnregisterReadOnlyMount(m.MountPoint);
                        ActiveMounts.RemoveAt(i);
                        detachedCount++;
                        try
                        {
                            NotificationService.Post(
                                NotificationKind.Warning,
                                "STORAGE",
                                "Storage disconnected",
                                "Detached volume " + m.MountPoint + " safely cleared.");
                        }
                        catch { }
                    }
                }

                // 2. Rescan partition tables on non-active physical disks (safe read-only probe).
                try
                {
                    deviceCount = StorageManager.DeviceCount;
                    for (int i = 0; i < deviceCount; i++)
                    {
                        IBlockDevice dev = StorageManager.GetDevice(i);
                        if (dev == null || RamRootVolume.IsRamDevice(dev))
                            continue;
                        if (DiskCatalog.IsDeviceHostingActiveRoot(dev) || DiskCatalog.HasAnyMountedPartition(dev))
                            continue;

                        try { StorageManager.RescanPartitions(dev); } catch { }
                    }
                    partitionCount = StorageManager.Partitions != null ? StorageManager.Partitions.Count : 0;
                }
                catch { }
            }
        }

        public static long ResolveFreeSpaceBytesForPath(string destinationPath)
        {
            try
            {
                string norm = FileStoragePolicy.NormalizePath(destinationPath);
                Partition targetPart = null;

                lock (Sync)
                {
                    for (int i = 0; i < ActiveMounts.Count; i++)
                    {
                        var m = ActiveMounts[i];
                        if (string.Equals(norm, m.MountPoint, StringComparison.OrdinalIgnoreCase) ||
                            norm.StartsWith(m.MountPoint + "/", StringComparison.OrdinalIgnoreCase))
                        {
                            targetPart = m.Partition;
                            break;
                        }
                    }
                }

                if (targetPart == null)
                {
                    var parts = StorageManager.Partitions;
                    if (parts != null)
                    {
                        for (int i = 0; i < parts.Count; i++)
                        {
                            if (DataVolumePolicy.IsSelectedDataPartition(parts[i]))
                            {
                                targetPart = parts[i];
                                break;
                            }
                        }
                    }
                }

                if (targetPart != null)
                {
                    FilesystemSignatureProbe.ProbePartitionFilesystem(
                        targetPart, out _, out bool hasFreeInfo, out ulong freeMb);
                    if (hasFreeInfo)
                        return (long)Math.Min(freeMb, (ulong)(long.MaxValue / (1024UL * 1024UL))) * 1024L * 1024L;
                }
            }
            catch { }

            // Unknown/unresolvable free space -> return -1 so caller falls back to streaming I/O error detection.
            return -1L;
        }

        private static bool VerifyPartitionReadable(Partition part)
        {
            if (part == null || part.BlockCount == 0 || part.BlockSize < 512 || part.BlockSize > 4096)
                return false;

            try
            {
                byte[] sector0 = new byte[(int)part.BlockSize];
                part.ReadBlock(0UL, 1UL, sector0);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsDeviceStillPresent(IBlockDevice device)
        {
            if (device == null)
                return false;
            try
            {
                int count = StorageManager.DeviceCount;
                for (int i = 0; i < count; i++)
                {
                    if (object.ReferenceEquals(StorageManager.GetDevice(i), device))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static string AllocateMountPoint(string prefix)
        {
            for (int i = 0; i < 8; i++)
            {
                string candidate = prefix + i;
                if (!IsMountPointRegisteredInVfs(candidate) && !File.Exists(candidate))
                    return candidate;
            }
            return null;
        }

        private static bool IsMountPointRegisteredInVfs(string mountPoint)
        {
            try
            {
                foreach (VfsMount m in VfsManager.Mounts)
                {
                    if (string.Equals(m.MountPoint, mountPoint, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static void RemoveTrackingLocked(string mountPoint)
        {
            for (int i = ActiveMounts.Count - 1; i >= 0; i--)
            {
                if (string.Equals(ActiveMounts[i].MountPoint, mountPoint, StringComparison.OrdinalIgnoreCase))
                    ActiveMounts.RemoveAt(i);
            }
        }
    }
}
