using System;
using System.IO;
using Cosmos.Kernel.System.FileSystem;
using Cosmos.Kernel.System.FileSystem.Fat;

using Cosmos.Kernel.System.Storage;
using ZonderqOS.SystemCore;

namespace ZonderqOS
{
    public static class Disk
    {
        private static FatFileSystemType fat;
        private static VfsMount _currentMount;
        private static bool _verifiedPersistentDataRootMounted;
        private static bool _isLiveSession;

        // This is set only after DataVolumePolicy approves exactly one
        // ZONDERQDATA partition and VFS successfully mounts it at "/".
        // Do not infer the writable root from numeric disk indices or
        // from user-editable files such as boot_state.cfg.
        public static bool IsVerifiedPersistentDataRootMounted =>
            _verifiedPersistentDataRootMounted;

        // True when booted from ISO into the ephemeral RAM-backed Live/Installer environment.
        public static bool IsLiveSession => _isLiveSession;

        public static bool Initialize()
        {
            _verifiedPersistentDataRootMounted = false;
            _isLiveSession = false;
            try
            {
                fat = new FatFileSystemType();
                if (!VfsManager.RegisterFileSystem("fat", fat))
                {
                    WriteMessage.WriteError("Could not register FAT filesystem.", "VFS");
                    return false;
                }

                // Cosmos 3.0.95: the partition order can change when a USB disk
                // appears. Never mount numeric source "0" (it was Kali's ESP).
                // Require a unique explicitly labelled data FAT32 partition.
#if ZONDERQ_3094_RAM_ROOT
                // Full GUI can boot safely without ANY partition writes.
                // This memory-only partition is created and FAT32-formatted
                // inside private RAM, never from StorageManager's disk index.
                if (!RamRootVolume.TryCreate(out Partition data))
                {
                    WriteMessage.WriteError("RAM-only root could not be prepared; refusing host-disk fallback.", "VFS");
                    return false;
                }
#else
                bool liveCmdline = ZonderqOS.Storage.LimineBootMediaDetector.IsLiveModeRequestedByCmdline();
                bool opticalLiveMedia = ZonderqOS.Storage.LimineBootMediaDetector.IsOpticalBootMedia;
                Partition data = null;
                string error = null;
                if (liveCmdline || !DataVolumePolicy.TryFindDataPartition(out data, out error))
                {
                    if (!liveCmdline && error != null && error.IndexOf("Multiple FAT32 ZONDERQDATA", StringComparison.Ordinal) >= 0)
                    {
                        WriteMessage.WriteError(error, "VFS");
                        return false;
                    }

                    // Fail closed if an installed non-Live system boots without its ZONDERQDATA volume.
                    // Ephemeral passwordless Live RAM sessions are permitted only when explicitly requested
                    // via kernel cmdline ("live" / "installer") or booted from optical ISO installation media.
                    if (!liveCmdline && !opticalLiveMedia)
                    {
                        WriteMessage.WriteError(
                            (error ?? "No approved ZONDERQDATA volume found.") +
                            " Refusing fail-open Live fallback without explicit live boot mode.",
                            "VFS");
                        return false;
                    }

                    if (!TryMountLiveRamRoot(out var liveMount))
                    {
                        WriteMessage.WriteError(error ?? "Failed to initialize live RAM root.", "VFS");
                        return false;
                    }

                    _currentMount = liveMount;
                    _verifiedPersistentDataRootMounted = false;
                    _isLiveSession = true;
                    WriteMessage.WriteOK("Mounted ephemeral ZonderqOS Live/Installer FAT32 RAM root at '/' (no physical writes).", "VFS");
                    CreateStandardHierarchy();
                    return true;
                }
#endif

#if ZONDERQ_3094_RAM_ROOT
                // Bind this filesystem to the explicit RAM partition object.
                // Unlike an index-based FAT mount, even a concurrent hotplug
                // cannot redirect a write to the laptop's physical disk.
                if (!VfsManager.RegisterFileSystem("ramfat", new FatFileSystemType(data)))
                {
                    WriteMessage.WriteError("Could not register RAM-only FAT.", "VFS");
                    return false;
                }
                if (!VfsManager.TryMount("ramfat", ReadOnlySpan<char>.Empty, MountFlags.None, "/", out var mount))
                {
                    WriteMessage.WriteError("Failed to mount RAM-only root. Host-disk fallback prohibited.", "VFS");
                    return false;
                }
#else
                // FAT's numeric partition source can be renumbered by USB
                // hotplug. Bind the driver to the approved Partition itself
                // and mount it with an EMPTY source. A later rescan cannot
                // turn an ordinary filesystem write into a write to Kali's ESP.
                if (!VfsManager.RegisterFileSystem("rootfat", new FatFileSystemType(data)))
                {
                    WriteMessage.WriteError("Could not register bound persistent root FAT.", "VFS");
                    return false;
                }
                if (!VfsManager.TryMount("rootfat", ReadOnlySpan<char>.Empty, MountFlags.None, "/", out var mount))
                {
                    WriteMessage.WriteError("Failed to mount bound ZONDERQDATA root.", "VFS");
                    return false;
                }
#endif

                _currentMount = mount;
#if !ZONDERQ_3094_RAM_ROOT
                _verifiedPersistentDataRootMounted = true;
#endif
                ZonderqOS.Storage.VolumeMountEngine.EnsureClipboardHooksBound();
#if ZONDERQ_3094_RAM_ROOT
                WriteMessage.WriteOK("Mounted ephemeral ZonderqOS FAT32 RAM root at '/' (no physical writes).", "VFS");
#else
                WriteMessage.WriteOK($"Mounted dedicated ZONDERQDATA at '/' (Source: {mount.Source})", "VFS");
#endif
                CreateStandardHierarchy();
                return true;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Storage init failed closed: {ex.Message}", "VFS");
                return false;
            }
        }

        private static bool TryMountLiveRamRoot(out VfsMount mount)
        {
            mount = null;
            if (!RamRootVolume.TryCreate(out Partition ramData))
                return false;

            if (!VfsManager.RegisterFileSystem("ramfat", new FatFileSystemType(ramData)))
                return false;

            return VfsManager.TryMount("ramfat", ReadOnlySpan<char>.Empty, MountFlags.None, "/", out mount);
        }

        private static void CreateStandardHierarchy()
        {
            string[] fhsDirectories = new string[]
            {
                "/bin", "/boot", "/cdrom", "/dev", "/etc", "/home", "/lib", "/lib64",
                "/media", "/mnt", "/opt", "/proc", "/root", "/run", "/sbin", "/srv",
                "/sys", "/tmp", "/usr", "/var", "/lost+found"
            };

            foreach (string dir in fhsDirectories)
            {
                try
                {
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                }
                catch (Exception ex)
                {
                    WriteMessage.WriteError($"Failed to create FHS node {dir}: {ex.Message}", "FS");
                }
            }

            string logPath = @"/var/error_log.txt";
            if (!File.Exists(logPath))
            {
                try
                {
                    File.WriteAllText(logPath, "=== ZonderqOS System Log Initialized ===\n");
                }
                catch { }
            }
        }

        public static void Tree(string path, string indent = "")
        {
            try
            {
                if (!PermissionManager.CanRead(path, SecurityContext.CurrentUser))
                {
                    WriteMessage.WriteError($"Permission denied: Cannot list {path}", "SEC");
                    CommandIO.LastCommandSuccess = false;
                    return;
                }

                string[] files = Directory.GetFiles(path);
                foreach (string file in files)
                {
                    if (PermissionManager.CanRead(file, SecurityContext.CurrentUser))
                        CommandIO.WriteLine($"{indent}--- {Path.GetFileName(file)}");
                }

                string[] directories = Directory.GetDirectories(path);
                foreach (string dir in directories)
                {
                    if (!PermissionManager.CanRead(dir, SecurityContext.CurrentUser))
                        continue;
                    CommandIO.WriteLine($"{indent}+-- {Path.GetFileName(dir)}");
                    Tree(dir, indent + "    ");
                }
                CommandIO.LastCommandSuccess = true;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Error reading structure at {path}: {ex.Message}", "FS");
                CommandIO.LastCommandSuccess = false;
            }
        }

        private static bool RejectVirtualMutation(string path, string operation)
        {
            if (VirtualFs.IsReadOnlyPath(path))
            {
                WriteMessage.WriteError($"Read-only virtual filesystem: {operation} is not allowed on {path}", "FS");
                SecurityLogger.LogEvent("WARN",
                    $"Rejected {operation} on read-only virtual path {path} by {SecurityContext.CurrentUser}");
                CommandIO.LastCommandSuccess = false;
                return true;
            }

            if (ZonderqOS.Storage.FileStoragePolicy.IsReadOnlyMountPath(path))
            {
                WriteMessage.WriteError($"Read-only storage media: {operation} is not allowed on {path}", "FS");
                SecurityLogger.LogEvent("WARN",
                    $"Rejected {operation} on read-only media {path} by {SecurityContext.CurrentUser}");
                CommandIO.LastCommandSuccess = false;
                return true;
            }

            return false;
        }

        private static bool RejectProtectedSystemMutation(string path, string operation)
        {
            if (!ZonderqOS.Storage.FileStoragePolicy.IsProtectedSystemPath(path, out string reason))
                return false;

            WriteMessage.WriteError($"Protected system path ({operation} blocked): {reason}", "SEC");
            SecurityLogger.LogEvent("WARN",
                $"Rejected {operation} on protected path {path} by {SecurityContext.CurrentUser}");
            CommandIO.LastCommandSuccess = false;
            return true;
        }

        public static void CreateFile(string path, string content)
        {
            CommandIO.LastCommandSuccess = false;
            if (VirtualFs.IsVirtualPath(path))
            {
                if (VirtualFs.TryWrite(path, content, false, out string virtualError))
                {
                    CommandIO.LastCommandSuccess = true;
                    return;
                }

                string message = string.IsNullOrEmpty(virtualError)
                    ? "virtual filesystem does not support writing this path"
                    : virtualError;
                WriteMessage.WriteError($"Write rejected for {path}: {message}", "FS");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            if (RejectVirtualMutation(path, "write"))
                return;

            if (!PermissionManager.CanCreate(path, SecurityContext.CurrentUser))
            {
                WriteMessage.WriteError($"Permission denied: Cannot write {path}", "SEC");
                SecurityLogger.LogEvent("WARN", $"Unauthorized write attempt on {path} by {SecurityContext.CurrentUser}");
                return;
            }

            try
            {
                bool existed = File.Exists(path);
                File.WriteAllText(path, content);
                if (!existed)
                    PermissionManager.SetPermission(path, SecurityContext.CurrentUser, 644);
                WriteMessage.WriteOK($"File saved: {path}", "FS");
                CommandIO.LastCommandSuccess = true;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Write error: {ex.Message}", "FS");
            }
        }

        public static void AppendFile(string path, string content)
        {
            CommandIO.LastCommandSuccess = false;
            if (VirtualFs.IsVirtualPath(path))
            {
                if (VirtualFs.TryWrite(path, content + "\n", true, out string virtualError))
                {
                    CommandIO.LastCommandSuccess = true;
                    return;
                }

                string message = string.IsNullOrEmpty(virtualError)
                    ? "virtual filesystem does not support appending this path"
                    : virtualError;
                WriteMessage.WriteError($"Append rejected for {path}: {message}", "FS");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            if (RejectVirtualMutation(path, "write"))
                return;

            if (!PermissionManager.CanCreate(path, SecurityContext.CurrentUser))
            {
                WriteMessage.WriteError($"Permission denied: Cannot modify {path}", "SEC");
                SecurityLogger.LogEvent("WARN", $"Unauthorized append attempt on {path} by {SecurityContext.CurrentUser}");
                return;
            }

            try
            {
                bool existed = File.Exists(path);
                File.AppendAllText(path, content + "\n");
                if (!existed)
                    PermissionManager.SetPermission(path, SecurityContext.CurrentUser, 644);
                WriteMessage.WriteOK($"Appended to file: {path}", "FS");
                CommandIO.LastCommandSuccess = true;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Append error: {ex.Message}", "FS");
            }
        }

        public static void CopyFile(string sourcePath, string destinationPath)
        {
            CommandIO.LastCommandSuccess = false;
            if (VirtualFs.IsReadOnlyPath(sourcePath))
            {
                WriteMessage.WriteError($"Virtual filesystem entries cannot be copied through the physical FAT backend: {sourcePath}", "FS");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            if (RejectVirtualMutation(destinationPath, "copy destination"))
                return;

            if (!File.Exists(sourcePath))
            {
                WriteMessage.WriteError($"Copy source does not exist: {sourcePath}", "FS");
                return;
            }

            if (!PermissionManager.CanRead(sourcePath, SecurityContext.CurrentUser) ||
                !PermissionManager.CanCreate(destinationPath, SecurityContext.CurrentUser))
            {
                WriteMessage.WriteError($"Permission denied: Cannot copy {sourcePath} to {destinationPath}", "SEC");
                SecurityLogger.LogEvent("WARN", $"Unauthorized copy attempt by {SecurityContext.CurrentUser}: {sourcePath} -> {destinationPath}");
                return;
            }

            try
            {
                bool destinationExisted = File.Exists(destinationPath);
                File.Copy(sourcePath, destinationPath, true);
                if (!destinationExisted)
                    PermissionManager.SetPermission(destinationPath, SecurityContext.CurrentUser, 644);
                WriteMessage.WriteOK($"Copied file from {sourcePath} to {destinationPath}", "FS");
                CommandIO.LastCommandSuccess = true;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Copy error: {ex.Message}", "FS");
            }
        }

        public static void MoveFile(string sourcePath, string destinationPath)
        {
            CommandIO.LastCommandSuccess = false;
            if (RejectVirtualMutation(sourcePath, "move source") ||
                RejectVirtualMutation(destinationPath, "move destination") ||
                RejectProtectedSystemMutation(sourcePath, "move"))
                return;

            if (!File.Exists(sourcePath))
            {
                WriteMessage.WriteError($"Move source does not exist: {sourcePath}", "FS");
                return;
            }

            if (!PermissionManager.CanWrite(sourcePath, SecurityContext.CurrentUser) ||
                !PermissionManager.CanCreate(destinationPath, SecurityContext.CurrentUser))
            {
                WriteMessage.WriteError($"Permission denied: Cannot move {sourcePath} to {destinationPath}", "SEC");
                SecurityLogger.LogEvent("WARN", $"Unauthorized move attempt by {SecurityContext.CurrentUser}: {sourcePath} -> {destinationPath}");
                return;
            }

            try
            {
                bool destinationExisted = File.Exists(destinationPath);
                if (destinationExisted)
                    File.Delete(destinationPath);
                File.Move(sourcePath, destinationPath);
                PermissionManager.MovePermissionsUnder(sourcePath, destinationPath);
                if (!destinationExisted && !PermissionManager.HasExplicitPermission(destinationPath))
                    PermissionManager.SetPermission(destinationPath, SecurityContext.CurrentUser, 644);
                WriteMessage.WriteOK($"Moved file from {sourcePath} to {destinationPath}", "FS");
                CommandIO.LastCommandSuccess = true;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Move error: {ex.Message}", "FS");
            }
        }

        public static string ReadFile(string path)
        {
            if (!PermissionManager.CanRead(path, SecurityContext.CurrentUser))
            {
                WriteMessage.WriteError($"Permission denied: Cannot read {path}", "SEC");
                SecurityLogger.LogEvent("WARN", $"Unauthorized read attempt on {path} by {SecurityContext.CurrentUser}");
                return string.Empty;
            }

            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Error reading file {path}: {ex.Message}", "FS");
                return string.Empty;
            }
        }

        public static void DeleteFile(string path)
        {
            if (RunFs.IsRunPath(path) || TmpFs.IsTmpPath(path))
            {
                if (VirtualFs.TryDeleteFile(path, out string virtualError))
                {
                    CommandIO.LastCommandSuccess = true;
                    return;
                }

                WriteMessage.WriteError($"Delete failed for {path}: {virtualError}", "FS");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            if (RejectVirtualMutation(path, "delete") ||
                RejectProtectedSystemMutation(path, "delete"))
                return;

            if (File.Exists(path) && !PermissionManager.CanWrite(path, SecurityContext.CurrentUser))
            {
                WriteMessage.WriteError($"Permission denied: Cannot delete {path}", "SEC");
                SecurityLogger.LogEvent("WARN", $"Unauthorized delete attempt on {path} by {SecurityContext.CurrentUser}");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            try
            {
                File.Delete(path);
                PermissionManager.RemovePermission(path);
                WriteMessage.WriteOK($"File deleted: {path}", "FS");
                CommandIO.LastCommandSuccess = true;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Deletion error: {ex.Message}", "FS");
                CommandIO.LastCommandSuccess = false;
            }
        }

        public static void CreateDir(string path)
        {
            if (RunFs.IsRunPath(path) || TmpFs.IsTmpPath(path))
            {
                if (VirtualFs.TryCreateDirectory(path, out string virtualError))
                {
                    CommandIO.LastCommandSuccess = true;
                    return;
                }

                WriteMessage.WriteError($"mkdir failed for {path}: {virtualError}", "FS");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            if (RejectVirtualMutation(path, "mkdir"))
                return;

            if (!PermissionManager.CanCreate(path, SecurityContext.CurrentUser))
            {
                WriteMessage.WriteError($"Permission denied: Cannot create directory {path}", "SEC");
                SecurityLogger.LogEvent("WARN", $"Unauthorized mkdir attempt on {path} by {SecurityContext.CurrentUser}");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            try
            {
                bool existed = Directory.Exists(path);
                Directory.CreateDirectory(path);
                if (!existed)
                    PermissionManager.SetPermission(path, SecurityContext.CurrentUser, 755);
                WriteMessage.WriteOK($"Directory created: {path}", "FS");
                CommandIO.LastCommandSuccess = true;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Error creating directory: {ex.Message}", "FS");
                CommandIO.LastCommandSuccess = false;
            }
        }

        public static void DeleteDir(string path, bool recursive = true)
        {
            if (RunFs.IsRunPath(path) || TmpFs.IsTmpPath(path))
            {
                if (VirtualFs.TryDeleteDirectory(path, recursive, out string virtualError))
                {
                    CommandIO.LastCommandSuccess = true;
                    return;
                }

                WriteMessage.WriteError($"rmdir failed for {path}: {virtualError}", "FS");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            if (RejectVirtualMutation(path, "rmdir") ||
                RejectProtectedSystemMutation(path, "rmdir"))
                return;

            bool canRemove = recursive
                ? PermissionManager.CanDeleteRecursive(path, SecurityContext.CurrentUser)
                : PermissionManager.CanWrite(path, SecurityContext.CurrentUser);
            if (Directory.Exists(path) && !canRemove)
            {
                WriteMessage.WriteError($"Permission denied: Cannot delete directory {path}", "SEC");
                SecurityLogger.LogEvent("WARN", $"Unauthorized directory delete attempt on {path} by {SecurityContext.CurrentUser}");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            try
            {
                Directory.Delete(path, recursive);
                if (recursive)
                    PermissionManager.RemovePermissionsUnder(path);
                else
                    PermissionManager.RemovePermission(path);
                WriteMessage.WriteOK($"Directory deleted: {path}", "FS");
                CommandIO.LastCommandSuccess = true;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Error deleting directory: {ex.Message}", "FS");
                CommandIO.LastCommandSuccess = false;
            }
        }

        private static string FormatBytes(ulong bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double size = bytes;
            int unitIndex = 0;
            while (size >= 1024 && unitIndex < units.Length - 1)
            {
                size /= 1024;
                unitIndex++;
            }
            return $"{size:0.##} {units[unitIndex]}";
        }

        public static void GetSpace()
        {
            try
            {
                var partitions = StorageManager.Partitions;
                if (partitions == null || partitions.Count == 0)
                {
                    CommandIO.WriteLine("No partitions found.");
                    CommandIO.LastCommandSuccess = true;
                    return;
                }

                CommandIO.WriteLine("=== Storage Space (All Partitions) ===");
                for (int i = 0; i < partitions.Count; i++)
                {
                    var partition = partitions[i];
                    ulong totalBytes = (ulong)partition.BlockCount * (ulong)partition.BlockSize;
                    ulong usedBytes = 0;
                    try
                    {
                        string targetPath = (i == 0) ? "/" : "/mnt";
                        long calculated = CalculateDirectorySize(targetPath, 0);
                        usedBytes = calculated > 0 ? (ulong)calculated : 0;
                    }
                    catch { }

                    if (usedBytes > totalBytes) usedBytes = totalBytes;
                    ulong freeBytes = totalBytes - usedBytes;
                    double usagePercentage = totalBytes > 0 ? ((double)usedBytes / totalBytes) * 100 : 0;
                    if (usagePercentage > 100) usagePercentage = 100;

                    CommandIO.WriteLine($"Partition [{i}]: {FormatBytes(freeBytes)} / {FormatBytes(totalBytes)}  [Used: {FormatBytes(usedBytes)} - {usagePercentage:0.#}%]");
                }
                CommandIO.LastCommandSuccess = true;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Error retrieving space: {ex.Message}", "FS");
                CommandIO.LastCommandSuccess = false;
            }
        }

        public static void FormatPartition(string targetId = "0")
        {
            // No implicit or interactive disk formatting in the 3.0.95
            // bare-metal build. Provision data on the host, not in-kernel.
            WriteMessage.WriteError("format is disabled for bare-metal data safety (Cosmos 3.0.95).", "FS");
            CommandIO.LastCommandSuccess = false;
        }

        public static void PartitionDisk(int diskId)
        {
            WriteMessage.WriteError("mkpart is disabled for bare-metal data safety (Cosmos 3.0.95).", "FS");
            CommandIO.LastCommandSuccess = false;
        }

        public static void ListDisks()
        {
            try
            {
                int deviceCount = Cosmos.Kernel.System.Storage.StorageManager.DeviceCount;
                CommandIO.WriteLine($"--- Physical Block Devices: {deviceCount} ---");
                for (int i = 0; i < deviceCount; i++)
                {
                    var device = Cosmos.Kernel.System.Storage.StorageManager.GetDevice(i);
                    ulong sizeMB = (ulong)((device.BlockCount * device.BlockSize) / (1024 * 1024));
                    CommandIO.WriteLine($"Drive [{i}]: Capacity: {sizeMB} MB (Block Size: {device.BlockSize} B)");
                }

                var partitions = Cosmos.Kernel.System.Storage.StorageManager.Partitions;
                CommandIO.WriteLine($"--- Logical Partitions: {partitions.Count} ---");
                if (partitions.Count == 0)
                {
                    CommandIO.WriteLine("  └─ No initialized partitions found.");
                }
                else
                {
                    for (int p = 0; p < partitions.Count; p++)
                    {
                        var part = partitions[p];
                        ulong partSizeMB = (ulong)((part.BlockCount * part.BlockSize) / (1024 * 1024));
                        CommandIO.WriteLine($"  ├─ Partition [{p}]: {partSizeMB} MB (Mapped via VFS)");
                    }
                }
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Hardware analysis error: {ex.Message}", "HW");
            }
        }

        public static void MountPartition(string partitionId, string mountPoint)
        {
            if (!int.TryParse(partitionId, out int idx) || idx <= 0)
            {
                // Preserve Cosmos 3.0.95 safety policy for index-0 / unverified raw mounts.
                WriteMessage.WriteError("Manual mounts disabled in Cosmos 3.0.95 pending stable device-bound secondary mounts.", "VFS");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            if (ZonderqOS.Storage.VolumeMountEngine.TryMountPartition(
                idx, mountPoint, false, out string resolvedMount, out string err))
            {
                WriteMessage.WriteOK($"Mounted partition [{idx}] at {resolvedMount}", "VFS");
                CommandIO.LastCommandSuccess = true;
            }
            else
            {
                WriteMessage.WriteError(err ?? $"Could not mount partition [{idx}].", "VFS");
                CommandIO.LastCommandSuccess = false;
            }
        }

        public static void UnmountPartition(string mountPoint)
        {
            if (mountPoint == "/")
            {
                WriteMessage.WriteError("Cannot unmount the active data root.", "VFS");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            if (ZonderqOS.Storage.VolumeMountEngine.TryUnmountByPath(mountPoint, out string err))
            {
                WriteMessage.WriteOK($"Unmounted {mountPoint} (safe to remove)", "VFS");
                CommandIO.LastCommandSuccess = true;
            }
            else
            {
                WriteMessage.WriteError(err ?? $"Cannot unmount {mountPoint}", "VFS");
                CommandIO.LastCommandSuccess = false;
            }
        }

        public static void FileStat(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    if (!PermissionManager.CanRead(path, SecurityContext.CurrentUser))
                    {
                        WriteMessage.WriteError($"Permission denied: Cannot stat {path}", "SEC");
                        SecurityLogger.LogEvent("WARN", $"Unauthorized stat attempt on {path} by {SecurityContext.CurrentUser}");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }

                    var fileInfo = new FileInfo(path);
                    CommandIO.WriteLine($"--- File Statistics: {fileInfo.Name} ---");
                    CommandIO.WriteLine($"Absolute Path: {fileInfo.FullName}");
                    CommandIO.WriteLine($"Size:          {fileInfo.Length} bytes");
                    CommandIO.WriteLine($"Attributes:    {fileInfo.Attributes}");
                    CommandIO.WriteLine($"Last Write:    {fileInfo.LastWriteTime}");
                    CommandIO.LastCommandSuccess = true;
                }
                else
                {
                    WriteMessage.WriteError($"File '{path}' does not exist.", "FS");
                    CommandIO.LastCommandSuccess = false;
                }
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Stat error: {ex.Message}", "FS");
                CommandIO.LastCommandSuccess = false;
            }
        }

        public static void HexDump(int diskId, ulong sector)
        {
            CommandIO.LastCommandSuccess = false;
            if (!SecurityContext.IsAuthenticated || SecurityContext.CurrentUid != 0)
            {
                WriteMessage.WriteError("Access denied. Root privileges required for raw disk hexdump.", "SEC");
                SecurityLogger.LogEvent("WARN", "Unauthorized Disk.HexDump attempt by " + (SecurityContext.CurrentUser ?? "?"));
                return;
            }

            try
            {
                int deviceCount = Cosmos.Kernel.System.Storage.StorageManager.DeviceCount;
                if (diskId < 0 || diskId >= deviceCount)
                {
                    WriteMessage.WriteError($"Disk [{diskId}] does not exist.", "HW");
                    return;
                }

                var device = Cosmos.Kernel.System.Storage.StorageManager.GetDevice(diskId);
                if (sector >= device.BlockCount)
                {
                    WriteMessage.WriteError($"Sector [{sector}] is outside disk [{diskId}].", "HW");
                    return;
                }

                byte[] buffer = new byte[device.BlockSize];
                device.ReadBlock(sector, 1, buffer);
                CommandIO.WriteLine($"--- HexDump: Disk [{diskId}] | Sector: {sector} | Size: {device.BlockSize} B ---");

                for (int i = 0; i < buffer.Length; i += 16)
                {
                    string hexPart = $"{i:X4}  ";
                    for (int j = 0; j < 16; j++)
                    {
                        hexPart += i + j < buffer.Length ? $"{buffer[i + j]:X2} " : "   ";
                        if (j == 7) hexPart += " ";
                    }

                    hexPart += " |";
                    for (int j = 0; j < 16; j++)
                    {
                        if (i + j < buffer.Length)
                        {
                            byte b = buffer[i + j];
                            hexPart += b >= 32 && b <= 126 ? (char)b : '.';
                        }
                    }
                    hexPart += "|";
                    CommandIO.WriteLine(hexPart);
                }
                CommandIO.LastCommandSuccess = true;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError($"Hexdump error: {ex.Message}", "HW");
            }
        }

        private static long CalculateDirectorySize(string path, int depth)
        {
            if (depth > 64) return 0;

            long size = 0;
            try
            {
                string[] files = Directory.GetFiles(path);
                foreach (string file in files)
                {
                    long fileSize = new FileInfo(file).Length;
                    if (fileSize > 0 && size <= long.MaxValue - fileSize)
                        size += fileSize;
                }

                string[] directories = Directory.GetDirectories(path);
                foreach (string dir in directories)
                {
                    long childSize = CalculateDirectorySize(dir, depth + 1);
                    if (childSize > 0 && size <= long.MaxValue - childSize)
                        size += childSize;
                }
            }
            catch { }
            return size;
        }
    }
}