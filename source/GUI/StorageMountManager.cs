using System;
using System.Collections.Generic;
using System.IO;

using Cosmos.Kernel.System.Storage;
using Cosmos.Kernel.System.FileSystem;

namespace ZonderqOS.GUI
{
    public static class StorageMountManager
    {
        // This cache is only a fast fallback. The VFS mount table remains the source of truth.
        private static readonly Dictionary<int, string> mountedPartitions = new Dictionary<int, string>();

        public static bool IsMounted(int partitionIndex)
        {
            return !string.IsNullOrEmpty(GetMountPoint(partitionIndex));
        }

        public static string GetMountPoint(int partitionIndex)
        {
            if (partitionIndex < 0)
                return null;

            string actualMountPoint = FindMountPointInVfs(partitionIndex);
            if (!string.IsNullOrEmpty(actualMountPoint))
            {
                mountedPartitions[partitionIndex] = actualMountPoint;
                return actualMountPoint;
            }

            mountedPartitions.Remove(partitionIndex);
            return null;
        }

        public static bool TryMount(int partitionIndex, out string mountPoint, out string error)
        {
            mountPoint = null;
            if (partitionIndex <= 0)
            {
                // Keep Cosmos 3.0.95 index-0 safety contract intact; active root is already mounted at /.
                error = "Manual mounts disabled in Cosmos 3.0.95; the approved data root is already mounted.";
                NotifyFailure("Mounting blocked", error);
                return false;
            }

            if (global::ZonderqOS.Storage.VolumeMountEngine.TryMountPartition(
                partitionIndex, null, false, out mountPoint, out error))
            {
                mountedPartitions[partitionIndex] = mountPoint;
                return true;
            }

            NotifyFailure("Mounting blocked", error ?? "Volume mount failed");
            return false;
        }

        public static bool TryUnmount(int partitionIndex, out string error)
        {
            error = null;

            try
            {
                string mountPoint = GetMountPoint(partitionIndex);
                if (mountPoint == "/")
                {
                    error = "Active system root cannot be unmounted";
                    NotifyFailure("Unmounting blocked", error);
                    return false;
                }
                if (string.IsNullOrEmpty(mountPoint))
                {
                    mountedPartitions.Remove(partitionIndex);
                    return true;
                }

                if (global::ZonderqOS.Storage.FileStoragePolicy.HasActiveWritesOnMount(mountPoint))
                {
                    error = "Cannot unmount: file write operation is in progress on " + mountPoint;
                    NotifyFailure("Unmounting blocked", error);
                    return false;
                }

                if (!VfsManager.TryUnmount(mountPoint))
                {
                    error = "Unmount failed: volume may still be in use";
                    NotifyFailure("Unmounting failed", error);
                    return false;
                }

                global::ZonderqOS.Storage.VolumeMountEngine.NotifyUnmounted(mountPoint);
                mountedPartitions.Remove(partitionIndex);
                global::ZonderqOS.NotificationService.Post(
                    global::ZonderqOS.NotificationKind.Storage,
                    "STORAGE",
                    "Volume unmounted (safe to remove)",
                    mountPoint);
                return true;
            }
            catch (Exception ex)
            {
                error = "Unmount exception: " + ex.Message;
                NotifyFailure("Failed to unmount volume", error);
                return false;
            }
        }

        private static void NotifyFailure(string title, string message)
        {
            global::ZonderqOS.NotificationService.Post(
                global::ZonderqOS.NotificationKind.Warning,
                "STORAGE",
                title,
                message);
        }

        private static string FindMountPointInVfs(int partitionIndex)
        {
            try
            {
                var partitions = StorageManager.Partitions;
                if (partitionIndex < 0 || partitionIndex >= partitions.Count)
                    return null;

                Partition selected = partitions[partitionIndex];
                if (global::ZonderqOS.Storage.VolumeMountEngine.TryGetActiveMountPoint(selected, out string secondaryMount))
                    return secondaryMount;

                foreach (VfsMount mount in VfsManager.Mounts)
                {
                    if (object.ReferenceEquals(mount.Partition, selected))
                        return mount.MountPoint;

                    // A bound FAT driver uses the empty source, deliberately
                    // avoiding a mutable numeric index. The root's verified
                    // partition is still shown as mounted at "/" in the GUI.
                    if (mount.MountPoint == "/" &&
                        (mount.Name == "rootfat" || mount.Name == "ramfat") &&
                        global::ZonderqOS.DataVolumePolicy.IsSelectedDataPartition(selected))
                        return "/";
                }
            }
            catch
            {
                // Keep GUI functional if the backing device is withdrawn.
            }

            return null;
        }

        private static string FindFreeMountPoint(string baseMountPoint)
        {
            for (int suffix = 0; suffix < 32; suffix++)
            {
                string candidate = suffix == 0 ? baseMountPoint : baseMountPoint + "_" + (suffix + 1);

                if (IsMountPointInUse(candidate))
                    continue;

                if (File.Exists(candidate))
                    continue;

                if (!Directory.Exists(candidate))
                    return candidate;

                // Older GUI builds created the mount directory before TryMount. Remove only
                // an empty stale directory; never delete user data to make room for a mount.
                try
                {
                    string[] files = Directory.GetFiles(candidate);
                    string[] directories = Directory.GetDirectories(candidate);
                    if (files.Length == 0 && directories.Length == 0)
                    {
                        Directory.Delete(candidate);
                        return candidate;
                    }
                }
                catch
                {
                }
            }

            return null;
        }

        private static bool IsMountPointInUse(string mountPoint)
        {
            try
            {
                foreach (VfsMount mount in VfsManager.Mounts)
                {
                    if (mount.MountPoint == mountPoint)
                        return true;
                }
            }
            catch
            {
            }

            return false;
        }
    }
}
