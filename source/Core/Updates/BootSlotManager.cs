using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using ZonderqOS.Security;

namespace ZonderqOS.SystemCore.Updates
{
    public enum SlotHealth
    {
        Empty = 0,
        PendingConfirmation = 1,
        Healthy = 2,
        Failed = 3
    }

    /// <summary>
    /// Implements robust A/B dual-slot kernel boot architecture.
    /// Manages boot slots, kernel staging, atomic switching, boot attempts tracking,
    /// automatic watchdog failover, and Limine bootloader configuration.
    /// </summary>
    public static class BootSlotManager
    {
        public const string SlotA = "A";
        public const string SlotB = "B";

        public const string BootStatePath = "/boot/boot_state.cfg";
        private const string BootStateTempPath = BootStatePath + ".tmp";
        private const string BootStateBackupPath = BootStatePath + ".bak";
        public const string SlotAPath = "/boot/slot_a/ZonderqOS.elf";
        public const string SlotBPath = "/boot/slot_b/ZonderqOS.elf";
        public const string LimineBootConfig = "/boot/limine.conf";
        public const string LimineRootConfig = "/limine.conf";

        public const int MaxBootAttempts = 3;

        public static string ActiveSlot { get; private set; } = SlotA;
        public static string FallbackSlot { get; private set; } = SlotB;
        public static string PendingSlot { get; private set; } = string.Empty;
        public static int BootAttempts { get; private set; } = 0;
        // Enabled only after an independent EFI BootGuard has been installed
        // and armed on the dedicated ZONDERQDATA volume.
        public static bool PrebootGuardEnabled { get; private set; } = false;
        public static bool PrebootFallbackRequested { get; private set; } = false;
        public static bool EmergencyRecoveryNeeded { get; private set; } = false;

        public static SlotHealth SlotAStatus { get; private set; } = SlotHealth.Healthy;
        public static SlotHealth SlotBStatus { get; private set; } = SlotHealth.Empty;

        public static string SlotAVersion { get; private set; } = KernelBuildInfo.KernelVersion;
        public static int SlotABuild { get; private set; } = KernelBuildInfo.KernelBuild;
        public static string SlotBVersion { get; private set; } = string.Empty;
        public static int SlotBBuild { get; private set; } = 0;

        // A writable BOOTGUARD_PREBOOT flag alone does not prove that firmware will
        // execute an independent recovery loader. We additionally verify that an
        // actual PE32+ EFI BootGuard binary is present on disk alongside LIMINE.EFI
        // and has a valid PE32+ EFI header distinct from the downstream Limine loader.
        public static bool HasValidPe32PlusEfiHeader(ReadOnlySpan<byte> data)
        {
            if (data.Length < 128)
                return false;
            if (data[0] != 0x4D || data[1] != 0x5A) // 'M', 'Z'
                return false;

            int lfanew = data[60] | (data[61] << 8) | (data[62] << 16) | (data[63] << 24);
            if (lfanew < 64 || lfanew > data.Length - 24)
                return false;

            // PE\0\0 signature
            if (data[lfanew] != 0x50 || data[lfanew + 1] != 0x45 ||
                data[lfanew + 2] != 0x00 || data[lfanew + 3] != 0x00)
                return false;

            ushort machine = (ushort)(data[lfanew + 4] | (data[lfanew + 5] << 8));
            return machine == 0x8664 || machine == 0xAA64;
        }

        private static bool HasVerifiedIndependentPrebootRecovery()
        {
            if (!PrebootGuardEnabled)
                return false;

            try
            {
                string[] guardCandidates =
                {
#if ZONDERQ_ARCH_ARM64
                    "/EFI/BOOT/BOOTAA64.EFI",
                    "/EFI/zonderq/BOOTAA64.EFI",
#endif
                    "/EFI/BOOT/BOOTX64.EFI",
                    "/EFI/zonderq/BOOTX64.EFI",
                    "/boot/bootguard.efi"
                };

                string[] limineCandidates =
                {
                    "/EFI/BOOT/LIMINE.EFI",
                    "/EFI/zonderq/LIMINE.EFI"
                };

                byte[] guardHeader = null;
                long guardLength = 0;
                for (int i = 0; i < guardCandidates.Length; i++)
                {
                    if (File.Exists(guardCandidates[i]))
                    {
                        var fi = new FileInfo(guardCandidates[i]);
                        if (fi.Length >= 512 && fi.Length <= 4 * 1024 * 1024)
                        {
                            guardLength = fi.Length;
                            guardHeader = ReadFirstBytes(guardCandidates[i], 512);
                            if (guardHeader != null && HasValidPe32PlusEfiHeader(guardHeader))
                                break;
                            guardHeader = null;
                        }
                    }
                }

                if (guardHeader == null)
                    return false;

                for (int i = 0; i < limineCandidates.Length; i++)
                {
                    if (File.Exists(limineCandidates[i]))
                    {
                        var lfi = new FileInfo(limineCandidates[i]);
                        if (lfi.Length >= 512)
                        {
                            byte[] limineHeader = ReadFirstBytes(limineCandidates[i], 512);
                            if (limineHeader != null && HasValidPe32PlusEfiHeader(limineHeader))
                            {
                                // BootGuard and downstream Limine must both be valid PE32+ EFI binaries.
                                return guardLength > 0;
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        private static byte[] ReadFirstBytes(string path, int maxCount)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read))
                {
                    int toRead = (int)Math.Min(maxCount, fs.Length);
                    if (toRead < 128)
                        return null;
                    byte[] buf = new byte[toRead];
                    int offset = 0;
                    while (offset < toRead)
                    {
                        int n = fs.Read(buf, offset, toRead - offset);
                        if (n <= 0)
                            break;
                        offset += n;
                    }
                    return offset >= 128 ? buf : null;
                }
            }
            catch
            {
                return null;
            }
        }

        private static bool isInitialized = false;

        /// <summary>
        /// Path of the kernel file the bootloader actually loaded (Limine
        /// executable-file response), e.g. "/boot/slot_b/ZonderqOS.elf".
        /// Set by Kernel.cs before <see cref="Initialize"/>; host tests set it directly.
        /// boot_state.cfg says which slot SHOULD run; only this path says which one DID.
        /// </summary>
        public static string BootedKernelPath { get; set; } = string.Empty;

        /// <summary>"A" or "B" when the kernel was loaded from a slot, otherwise empty (ISO/recovery).</summary>
        public static string BootedSlot => SlotFromKernelPath(BootedKernelPath);

        internal static string SlotFromKernelPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;
            string p = path.Replace('\\', '/');
            if (p.IndexOf("/boot/slot_a/", StringComparison.OrdinalIgnoreCase) >= 0)
                return SlotA;
            if (p.IndexOf("/boot/slot_b/", StringComparison.OrdinalIgnoreCase) >= 0)
                return SlotB;
            return string.Empty;
        }

        public static void Initialize()
        {
            if (isInitialized)
                return;

            try
            {
                if (!Directory.Exists("/boot"))
                    Directory.CreateDirectory("/boot");
                if (!Directory.Exists("/boot/slot_a"))
                    Directory.CreateDirectory("/boot/slot_a");
                if (!Directory.Exists("/boot/slot_b"))
                    Directory.CreateDirectory("/boot/slot_b");

                if (!File.Exists(BootStatePath) && File.Exists(BootStateBackupPath))
                {
                    try { File.Move(BootStateBackupPath, BootStatePath); }
                    catch { }
                }
                if (File.Exists(BootStateTempPath))
                {
                    try { File.Delete(BootStateTempPath); }
                    catch { }
                }

                if (!File.Exists(BootStatePath))
                {
                    CreateInitialBootState();
                }
                else
                {
                    LoadBootState();
                }

                // Recover limine.conf / dualboot_entries.cfg if a previous write crashed mid-flight.
                RecoverBootConfigsAfterCrash();

                // Installs made before the single-entry menu list one Limine entry per
                // slot; rewrite them once so the boot menu shows just "ZonderqOS".
                MigrateLimineMenu();

                // Check pending confirmation and watchdog boot attempts
                CheckWatchdogFailover();

                // Reflect the slot that was really loaded; fall back to the
                // configured slot only when booted from ISO/recovery media.
                string runningSlot = BootedSlot;
                if (string.IsNullOrEmpty(runningSlot))
                    runningSlot = ActiveSlot;
                KernelBuildInfo.RunningSlot = runningSlot;
                KernelBuildInfo.RunningSlotPath = runningSlot == SlotB ? SlotBPath : SlotAPath;

                // EFI BootGuard selects the probation slot by rewriting
                // ${ZQ_SLOT} in limine.conf for this one boot. Put the safe
                // (fallback) default back so a boot without BootGuard can
                // never land on an unconfirmed kernel.
                if (PrebootGuardEnabled && !string.IsNullOrEmpty(PendingSlot))
                {
                    try { SyncLimineConfig(); }
                    catch (Exception syncEx)
                    {
                        SystemLogger.Log(SystemLogLevel.Warning, "BOOTSLOT",
                            "Could not restore safe Limine default: " + syncEx.Message);
                    }
                }

                isInitialized = true;
            }
            catch (Exception ex)
            {
                EmergencyRecoveryNeeded = true;
                SystemLogger.Log(SystemLogLevel.Error, "BOOTSLOT",
                    "BootSlotManager initialization error: " + ex.Message);
            }
        }

        private static void CreateInitialBootState()
        {
            ActiveSlot = SlotA;
            FallbackSlot = SlotB;
            PendingSlot = string.Empty;
            BootAttempts = 0;
            PrebootGuardEnabled = false;
            PrebootFallbackRequested = false;
            SlotAStatus = SlotHealth.Healthy;
            SlotBStatus = SlotHealth.Empty;
            SlotAVersion = KernelBuildInfo.KernelVersion;
            SlotABuild = KernelBuildInfo.KernelBuild;

            SaveBootState();
            SyncLimineConfig();
        }

        public static void LoadBootState()
        {
            try
            {
                if (!File.Exists(BootStatePath))
                    return;

                string[] lines = File.ReadAllLines(BootStatePath);
                for (int i = 0; i < lines.Length; i++)
                {
                    string l = lines[i].Trim();
                    if (l.Length == 0 || l.StartsWith("#")) continue;

                    int eq = l.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = l.Substring(0, eq).Trim().ToUpperInvariant();
                    string val = l.Substring(eq + 1).Trim();

                    switch (key)
                    {
                        case "ACTIVE_SLOT":
                            ActiveSlot = val.ToUpperInvariant() == SlotB ? SlotB : SlotA;
                            break;
                        case "FALLBACK_SLOT":
                            FallbackSlot = val.ToUpperInvariant() == SlotA ? SlotA : SlotB;
                            break;
                        case "PENDING_SLOT":
                            PendingSlot = val.ToUpperInvariant();
                            break;
                        case "BOOT_ATTEMPTS":
                            int.TryParse(val, out int att);
                            BootAttempts = att;
                            break;
                        case "BOOTGUARD_PREBOOT":
                            // This only records the requested configuration.
                            // It is not evidence of preboot recovery.
                            PrebootGuardEnabled = val == "1";
                            break;
                        case "BOOTGUARD_FALLBACK":
                            PrebootFallbackRequested = val == "1";
                            break;
                        case "SLOT_A_STATUS":
                            SlotAStatus = ParseHealth(val);
                            break;
                        case "SLOT_B_STATUS":
                            SlotBStatus = ParseHealth(val);
                            break;
                        case "SLOT_A_VERSION":
                            SlotAVersion = val;
                            break;
                        case "SLOT_A_BUILD":
                            int.TryParse(val, out int ab);
                            SlotABuild = ab;
                            break;
                        case "SLOT_B_VERSION":
                            SlotBVersion = val;
                            break;
                        case "SLOT_B_BUILD":
                            int.TryParse(val, out int bb);
                            SlotBBuild = bb;
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                EmergencyRecoveryNeeded = true;
                SystemLogger.Log(SystemLogLevel.Error, "BOOTSLOT", "LoadBootState error: " + ex.Message);
                throw;
            }
        }

        public static void SaveBootState()
        {
            try
            {
                if (!Directory.Exists("/boot"))
                    Directory.CreateDirectory("/boot");

                var sb = new System.Text.StringBuilder();
                sb.AppendLine("# ZonderqOS A/B Bootloader State Configuration");
                sb.AppendLine("ACTIVE_SLOT=" + ActiveSlot);
                sb.AppendLine("FALLBACK_SLOT=" + FallbackSlot);
                sb.AppendLine("PENDING_SLOT=" + PendingSlot);
                sb.AppendLine("BOOT_ATTEMPTS=" + BootAttempts);
                sb.AppendLine("BOOTGUARD_PREBOOT=" + (PrebootGuardEnabled ? "1" : "0"));
                sb.AppendLine("BOOTGUARD_FALLBACK=" + (PrebootFallbackRequested ? "1" : "0"));
                sb.AppendLine("MAX_BOOT_ATTEMPTS=" + MaxBootAttempts);
                sb.AppendLine("SLOT_A_STATUS=" + SlotAStatus);
                sb.AppendLine("SLOT_A_VERSION=" + SlotAVersion);
                sb.AppendLine("SLOT_A_BUILD=" + SlotABuild);
                sb.AppendLine("SLOT_B_STATUS=" + SlotBStatus);
                sb.AppendLine("SLOT_B_VERSION=" + SlotBVersion);
                sb.AppendLine("SLOT_B_BUILD=" + SlotBBuild);
                sb.AppendLine("LAST_MODIFIED=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

                byte[] payload = Encoding.UTF8.GetBytes(sb.ToString());
                if (File.Exists(BootStateTempPath))
                    File.Delete(BootStateTempPath);

                using (var fs = new FileStream(BootStateTempPath, FileMode.Create, FileAccess.Write))
                {
                    fs.Write(payload, 0, payload.Length);
                    fs.Flush();
                }

                if (File.Exists(BootStateBackupPath))
                    File.Delete(BootStateBackupPath);

                if (File.Exists(BootStatePath))
                    File.Move(BootStatePath, BootStateBackupPath);

                try
                {
                    File.Move(BootStateTempPath, BootStatePath);
                }
                catch
                {
                    // Fallback for FAT32/VFS implementations where File.Move fails across target entries.
                    try
                    {
                        if (File.Exists(BootStatePath))
                            File.Delete(BootStatePath);
                        File.Copy(BootStateTempPath, BootStatePath, true);
                        File.Delete(BootStateTempPath);
                    }
                    catch
                    {
                        if (!File.Exists(BootStatePath) && File.Exists(BootStateBackupPath))
                        {
                            try { File.Move(BootStateBackupPath, BootStatePath); }
                            catch { }
                        }
                        throw;
                    }
                }

                if (File.Exists(BootStateBackupPath))
                {
                    try { File.Delete(BootStateBackupPath); }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                try
                {
                    if (File.Exists(BootStateTempPath))
                        File.Delete(BootStateTempPath);
                }
                catch { }
                SystemLogger.Log(SystemLogLevel.Error, "BOOTSLOT", "SaveBootState error: " + ex.Message);
                throw;
            }
        }

        private static SlotHealth ParseHealth(string val)
        {
            string s = val.ToUpperInvariant();
            if (s.Contains("HEALTHY")) return SlotHealth.Healthy;
            if (s.Contains("PENDING")) return SlotHealth.PendingConfirmation;
            if (s.Contains("FAILED")) return SlotHealth.Failed;
            return SlotHealth.Empty;
        }

        private static void CheckWatchdogFailover()
        {
            if (!string.IsNullOrEmpty(PendingSlot))
            {
                // With EFI BootGuard the counter is incremented BEFORE Limine
                // attempts to load the ELF. Do not increment it again here.
                // Without BootGuard, retain the legacy in-kernel counter for
                // diagnostic purposes, but disallow new slot activations.
                if (PrebootGuardEnabled)
                {
                    // Attempt #3 must still be allowed to boot and confirm.
                    // Only the EFI preboot selector may set this flag after
                    // *three unsuccessful* boots and select the fallback.
                    if (!PrebootFallbackRequested)
                        return;
                }
                else
                    BootAttempts++;
                SystemLogger.Log(SystemLogLevel.Warning, "BOOTSLOT",
                    $"Boot attempt for slot {PendingSlot}: {BootAttempts}/{MaxBootAttempts}");

                // A malformed pending ELF is rejected immediately by EFI.
                // In that case BOOTGUARD_FALLBACK=1 can be durable even when
                // the attempt counter is still 0. Never run fallback with
                // newer incompatible /system files in that scenario.
                if (BootAttempts >= MaxBootAttempts ||
                    (PrebootGuardEnabled && PrebootFallbackRequested))
                {
                    // Pre-kernel fallback selected the previous ELF. Restore
                    // the matching shared system payload BEFORE services/GUI
                    // are initialized, otherwise the old kernel could execute
                    // new incompatible files and corrupt shared user data.
                    if (PrebootGuardEnabled && PrebootFallbackRequested &&
                        !UpdateManager.RestoreSharedFilesAfterBootFailure(FallbackSlot,
                            out string rollbackError))
                    {
                        EmergencyRecoveryNeeded = true;
                        SystemLogger.Log(SystemLogLevel.Error, "BOOTSLOT",
                            "CRITICAL: shared payload rollback failed: " + rollbackError);
                        return;
                    }
                    // Automatic failover to fallback slot!
                    SystemLogger.Log(SystemLogLevel.Error, "BOOTSLOT",
                        $"EMERGENCY ROLLBACK: Slot {PendingSlot} did not become healthy after {BootAttempts} attempts. Switching to fallback slot {FallbackSlot}!");

                    if (PendingSlot == SlotA)
                        SlotAStatus = SlotHealth.Failed;
                    else if (PendingSlot == SlotB)
                        SlotBStatus = SlotHealth.Failed;

                    string failedSlot = ActiveSlot;
                    ActiveSlot = FallbackSlot;
                    FallbackSlot = failedSlot;
                    PendingSlot = string.Empty;
                    BootAttempts = 0;
                    PrebootFallbackRequested = false;

                    SyncLimineConfig();
                    SaveBootState();
                    return;
                }

                SaveBootState();
            }
        }

        /// <summary>
        /// Confirms that the currently running slot has successfully booted
        /// and reached a healthy interactive state.
        /// </summary>
        public static void ConfirmSlotHealth()
        {
            Initialize();

            if (!string.IsNullOrEmpty(PendingSlot) && PendingSlot == ActiveSlot)
            {
                string booted = BootedSlot;
                if (booted != PendingSlot)
                {
                    // The bootloader did not load the pending kernel (e.g. it
                    // ignored the slot selection, or this is a recovery boot).
                    // Confirming now would mark an image healthy that never ran.
                    KernelBuildInfo.IsHealthyAndConfirmed = false;
                    SystemLogger.Log(SystemLogLevel.Warning, "BOOTSLOT",
                        "Slot " + PendingSlot + " awaits confirmation but the running kernel was loaded from " +
                        (string.IsNullOrEmpty(booted) ? "outside the A/B slots" : "slot " + booted) +
                        "; not confirming.");
                    return;
                }

                if (ActiveSlot == SlotA)
                    SlotAStatus = SlotHealth.Healthy;
                else
                    SlotBStatus = SlotHealth.Healthy;

                PendingSlot = string.Empty;
                BootAttempts = 0;
                PrebootFallbackRequested = false;
                KernelBuildInfo.IsHealthyAndConfirmed = true;

                SaveBootState();
                // The confirmed slot becomes the plain Limine default.
                try { SyncLimineConfig(); }
                catch (Exception syncEx)
                {
                    SystemLogger.Log(SystemLogLevel.Warning, "BOOTSLOT",
                        "Could not update Limine default after confirmation: " + syncEx.Message);
                }
                SystemLogger.Log(SystemLogLevel.Info, "BOOTSLOT", $"Slot {ActiveSlot} successfully marked healthy (HEALTHY).");
            }
            else
            {
                KernelBuildInfo.IsHealthyAndConfirmed = true;
            }
        }

        public static string GetInactiveSlot()
        {
            return ActiveSlot == SlotA ? SlotB : SlotA;
        }

        public static string GetSlotKernelPath(string slot)
        {
            return slot == SlotB ? SlotBPath : SlotAPath;
        }

        // Streamed SHA-256 over a small 8 KiB buffer using BouncyCastle's managed
        // Sha256Digest so large kernels/payloads never allocate multi-megabyte byte[].
        internal static string ComputeFileSha256(string filePath)
        {
            var digest = new Sha256Digest();
            byte[] buffer = new byte[8192];
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read))
            {
                int read;
                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    digest.BlockUpdate(buffer, 0, read);
                }
            }

            byte[] hash = new byte[digest.GetDigestSize()];
            digest.DoFinal(hash, 0);

            const string digits = "0123456789ABCDEF";
            char[] chars = new char[hash.Length * 2];
            for (int i = 0; i < hash.Length; i++)
            {
                chars[i * 2] = digits[hash[i] >> 4];
                chars[i * 2 + 1] = digits[hash[i] & 0x0F];
            }
            return new string(chars);
        }

        private static bool HasValidElfHeaderCore(byte[] header, ulong totalLength, int expectedMachine)
        {
            if (header == null || header.Length < 64 || totalLength < 64 ||
                header[0] != 0x7f || header[1] != (byte)'E' ||
                header[2] != (byte)'L' || header[3] != (byte)'F' ||
                header[4] != 2 || header[5] != 1 || header[6] != 1)
                return false;
            int type = header[16] | (header[17] << 8);
            int machine = header[18] | (header[19] << 8);
            if ((type != 2 && type != 3) || machine != expectedMachine)
                return false;
            // Program header offset (ELF64 LE), reject out-of-file offsets.
            ulong offset = 0;
            for (int i = 0; i < 8; i++)
                offset |= ((ulong)header[32 + i]) << (8 * i);
            int headerSize = header[54] | (header[55] << 8);
            int headerCount = header[56] | (header[57] << 8);
            if (headerCount == 0 || headerSize < 56 || offset < 64)
                return false;
            return offset <= totalLength &&
                (ulong)headerCount <= (totalLength - offset) / (ulong)headerSize;
        }

        // Structural ELF64 check for the target build architecture. This is not
        // cryptographic proof or complete ELF validation; it prevents replacing a
        // valid slot with an obviously invalid/truncated image even when its hash matches.
        internal static bool HasValidElfHeader(byte[] header, ulong totalLength)
        {
#if ZONDERQ_ARCH_ARM64
            const int expectedMachine = 183;
#else
            const int expectedMachine = 62;
#endif
            return HasValidElfHeaderCore(header, totalLength, expectedMachine);
        }

        internal static bool HasValidElfHeaderFile(string kernelPath)
        {
            if (string.IsNullOrEmpty(kernelPath) || !File.Exists(kernelPath))
                return false;

            try
            {
                byte[] header = new byte[64];
                ulong totalLength;
                using (var fs = new FileStream(kernelPath, FileMode.Open, FileAccess.Read))
                {
                    if (fs.Length < 64)
                        return false;
                    totalLength = (ulong)fs.Length;
                    int totalRead = 0;
                    while (totalRead < 64)
                    {
                        int read = fs.Read(header, totalRead, 64 - totalRead);
                        if (read <= 0)
                            return false;
                        totalRead += read;
                    }
                }
                return HasValidElfHeader(header, totalLength);
            }
            catch
            {
                return false;
            }
        }

        // Wrapper preserved for existing x86_64 header unit tests.
        internal static bool HasValidX64ElfHeader(byte[] image)
        {
            if (image == null)
                return false;
            return HasValidElfHeaderCore(image, (ulong)image.Length, 62);
        }

        internal static Func<string, long> FreeSpaceBytesProvider { get; set; }

        internal static bool HasSufficientFreeDiskSpace(string directoryPath, long requiredBytes, out long availableBytes)
        {
            availableBytes = -1;
            if (requiredBytes <= 0)
                return true;
            try
            {
                if (FreeSpaceBytesProvider != null)
                {
                    long avail = FreeSpaceBytesProvider(directoryPath ?? "/");
                    if (avail >= 0)
                    {
                        availableBytes = avail;
                        return avail >= requiredBytes;
                    }
                }

                // Cosmos 3.0.100 AOT does not plug System.IO.DriveInfo (SystemNative_GetSpaceInfoForMountPoint).
                // Perform a bounded 4 KiB write/flush/delete probe to fail fast on read-only or completely full volumes.
                if (!string.IsNullOrEmpty(directoryPath) && Directory.Exists(directoryPath))
                {
                    string probe = Path.Combine(directoryPath, ".space_probe.tmp");
                    try
                    {
                        byte[] sample = new byte[4096];
                        using (var fs = new FileStream(probe, FileMode.Create, FileAccess.Write))
                        {
                            fs.Write(sample, 0, sample.Length);
                            fs.Flush();
                        }
                        if (new FileInfo(probe).Length != sample.Length)
                        {
                            availableBytes = 0;
                            return false;
                        }
                    }
                    finally
                    {
                        if (File.Exists(probe))
                            File.Delete(probe);
                    }
                }
            }
            catch (Exception ex)
            {
                availableBytes = 0;
                SystemLogger.Log(SystemLogLevel.Error, "BOOTSLOT",
                    "Disk space / write probe failed in " + directoryPath + ": " + ex.Message);
                return false;
            }
            return true;
        }

        /// <summary>
        /// Stages a new kernel into the inactive slot and verifies its SHA-256 hash directly on disk.
        /// </summary>
        public static bool StageKernelToInactiveSlot(string sourceKernelPath, string expectedSha256,
            string version, int build, Action<int, string> progress, out string error)
        {
            Initialize();
            error = string.Empty;
            string stagingSlot = GetInactiveSlot();
            if (!string.IsNullOrEmpty(BootedSlot) && BootedSlot == stagingSlot)
            {
                error = "Refusing to overwrite slot " + stagingSlot +
                        ": it holds the running kernel (boot state disagrees with the bootloader). Run 'zupdate slots'.";
                return false;
            }
            if (string.IsNullOrEmpty(sourceKernelPath) || !File.Exists(sourceKernelPath))
            {
                error = "Kernel source file is missing.";
                return false;
            }
            if (string.IsNullOrEmpty(expectedSha256) || expectedSha256.Length != 64)
            {
                error = "Kernel SHA-256 is missing or invalid; installation denied.";
                return false;
            }
            for (int i = 0; i < expectedSha256.Length; i++)
            {
                char ch = expectedSha256[i];
                if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') ||
                      (ch >= 'A' && ch <= 'F')))
                {
                    error = "Invalid kernel SHA-256 format.";
                    return false;
                }
            }

            // An unconfirmed boot must retain its fallback image. Never stage
            // another update while A/B recovery is still pending.
            if (!string.IsNullOrEmpty(PendingSlot))
            {
                error = "Cannot overwrite the fallback slot before boot confirmation: " + PendingSlot;
                return false;
            }

            string targetSlot = GetInactiveSlot();
            string targetPath = GetSlotKernelPath(targetSlot);
            string tempPath = targetPath + ".part";
            string backupPath = targetPath + ".previous";
            string targetDir = Path.GetDirectoryName(targetPath);
            bool movedOldKernel = false;
            bool promotedNewKernel = false;
            string previousTargetVersion = targetSlot == SlotA ? SlotAVersion : SlotBVersion;
            int previousTargetBuild = targetSlot == SlotA ? SlotABuild : SlotBBuild;
            SlotHealth previousTargetStatus = targetSlot == SlotA ? SlotAStatus : SlotBStatus;
            bool slotMetaMutated = false;
            try
            {
                if (!Directory.Exists(targetDir))
                    Directory.CreateDirectory(targetDir);
                // Previous interrupted attempts must not be treated as valid.
                if (File.Exists(tempPath)) File.Delete(tempPath);
                if (File.Exists(backupPath))
                    throw new IOException("Stale .previous backup remains; slot diagnostics required.");
                long totalBytes = new FileInfo(sourceKernelPath).Length;
                if (totalBytes < 64)
                    throw new IOException("Kernel image is too short.");
                if (!HasValidElfHeaderFile(sourceKernelPath))
                    throw new IOException("Source kernel image is not a valid ELF64 file for this architecture.");
                if (!HasSufficientFreeDiskSpace(targetDir, totalBytes + 256L * 1024L, out long availBytes))
                    throw new IOException("Insufficient free disk space for staging kernel (need " +
                        ((totalBytes + 256L * 1024L) / 1024L) + " KiB, available " + (availBytes / 1024L) + " KiB).");
                long copiedBytes = 0;
                NativeScratchBuffer<byte> copyBuffer = default;
                copyBuffer.Allocate(64 * 1024);
                try
                {
                    Span<byte> buffer = copyBuffer.AsSpan();
                    using (FileStream src = new FileStream(sourceKernelPath, FileMode.Open, FileAccess.Read))
                    using (FileStream dst = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write))
                    {
                        int read;
                        while ((read = src.Read(buffer)) > 0)
                        {
                            dst.Write(buffer.Slice(0, read));
                            copiedBytes += read;
                            int pct = 20 + (int)(copiedBytes * 40 / Math.Max(1, totalBytes));
                            progress?.Invoke(pct, "Writing image to inactive slot " + targetSlot);
                        }
                        dst.Flush();
                    }
                }
                finally
                {
                    copyBuffer.Dispose();
                }
                if (copiedBytes != totalBytes)
                    throw new IOException("File size changed during copying.");

                if (!HasValidElfHeaderFile(tempPath))
                    throw new IOException("Image is not a valid ELF64 file with a program header table.");
                string actualHash = ComputeFileSha256(tempPath);
                if (!Crypto.FixedTimeEquals(actualHash.ToLowerInvariant(), expectedSha256.ToLowerInvariant()))
                    throw new IOException("Temporary kernel image SHA-256 verification failed.");

                // Preserve the former inactive image until the replacement has
                // passed readback. Never touch the running/fallback slot.
                if (File.Exists(targetPath))
                {
                    File.Move(targetPath, backupPath);
                    movedOldKernel = true;
                }
                File.Move(tempPath, targetPath);
                promotedNewKernel = true;

                string readback = ComputeFileSha256(targetPath);
                if (!Crypto.FixedTimeEquals(readback.ToLowerInvariant(), expectedSha256.ToLowerInvariant()))
                    throw new IOException("SHA-256 verification error after copying to slot.");

                // Metadata must be written before changing in-memory status.
                File.WriteAllText(Path.Combine(targetDir, "kernel.sha256"), readback + "\n");
                File.WriteAllText(Path.Combine(targetDir, "version.info"),
                    "VERSION=" + version + "\nBUILD=" + build + "\n");
                if (targetSlot == SlotA)
                {
                    SlotAVersion = version;
                    SlotABuild = build;
                    SlotAStatus = SlotHealth.PendingConfirmation;
                }
                else
                {
                    SlotBVersion = version;
                    SlotBBuild = build;
                    SlotBStatus = SlotHealth.PendingConfirmation;
                }
                slotMetaMutated = true;
                SaveBootState();
                // Once the staged slot is committed, a backup cleanup failure
                // must NOT undo the successful new image while leaving its
                // persisted metadata committed.
                if (movedOldKernel)
                {
                    try { File.Delete(backupPath); }
                    catch (Exception cleanupEx)
                    {
                        SystemLogger.Log(SystemLogLevel.Warning, "BOOTSLOT",
                            "Old inactive kernel backup retained: " + cleanupEx.Message);
                    }
                }
                progress?.Invoke(70, "Kernel verified in inactive slot " + targetSlot);
                return true;
            }
            catch (Exception ex)
            {
                error = "Secure slot staging failed for " + targetSlot + ": " + ex.Message;
                if (slotMetaMutated)
                {
                    if (targetSlot == SlotA)
                    {
                        SlotAVersion = previousTargetVersion;
                        SlotABuild = previousTargetBuild;
                        SlotAStatus = previousTargetStatus;
                    }
                    else
                    {
                        SlotBVersion = previousTargetVersion;
                        SlotBBuild = previousTargetBuild;
                        SlotBStatus = previousTargetStatus;
                    }
                }
                try
                {
                    if (promotedNewKernel && File.Exists(targetPath)) File.Delete(targetPath);
                    if (movedOldKernel && File.Exists(backupPath)) File.Move(backupPath, targetPath);
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (Exception restoreEx)
                {
                    error += " RESTORE FAILED: " + restoreEx.Message;
                }
                SystemLogger.Log(SystemLogLevel.Error, "BOOTSLOT", error);
                return false;
            }
        }

        /// <summary>
        /// Switches active boot slot to the newly installed slot and updates Limine bootloader configuration.
        /// </summary>
        public static bool ActivateSlot(string targetSlot, out string error)
        {
            Initialize();
            error = string.Empty;

            if (targetSlot != SlotA && targetSlot != SlotB)
            {
                error = "Invalid target slot: " + targetSlot;
                return false;
            }
            if (targetSlot == ActiveSlot || !string.IsNullOrEmpty(PendingSlot))
            {
                error = "Cannot reactivate the current slot or replace an unconfirmed update.";
                return false;
            }
            if (!PrebootGuardEnabled || !HasVerifiedIndependentPrebootRecovery())
            {
                error = "Independent EFI BootGuard was not verified in the boot chain. A flag in boot_state.cfg alone cannot authorize slot activation.";
                return false;
            }

            // Keep a snapshot of the in-memory state. If writing Limine or
            // boot_state fails, restore values and attempt best-effort disk
            // recovery; report a recovery failure rather than hiding it.
            string previousActive = ActiveSlot;
            string previousFallback = FallbackSlot;
            string previousPending = PendingSlot;
            int previousAttempts = BootAttempts;
            SlotHealth previousAStatus = SlotAStatus;
            SlotHealth previousBStatus = SlotBStatus;
            bool previousPrebootFallback = PrebootFallbackRequested;
            bool stateWasMutated = false;
            try
            {
                string kernelPath = GetSlotKernelPath(targetSlot);
                if (!File.Exists(kernelPath))
                {
                    error = $"Cannot activate slot {targetSlot}: kernel file {kernelPath} is missing!";
                    return false;
                }
                // Activation must not proceed with a malformed, unverified slot.
                string hashPath = Path.Combine(Path.GetDirectoryName(kernelPath), "kernel.sha256");
                if (!File.Exists(hashPath))
                {
                    error = "Target slot SHA-256 is missing.";
                    return false;
                }
                string expectedHash = File.ReadAllText(hashPath).Trim();
                if (expectedHash.Length != 64 ||
                    !HasValidElfHeaderFile(kernelPath) ||
                    !Crypto.FixedTimeEquals(ComputeFileSha256(kernelPath).ToLowerInvariant(), expectedHash.ToLowerInvariant()))
                {
                    error = "Invalid target slot ELF image or SHA-256 checksum.";
                    return false;
                }

                FallbackSlot = ActiveSlot;
                ActiveSlot = targetSlot;
                PendingSlot = targetSlot;
                BootAttempts = 0;
                PrebootFallbackRequested = false;

                if (targetSlot == SlotA)
                    SlotAStatus = SlotHealth.PendingConfirmation;
                else
                    SlotBStatus = SlotHealth.PendingConfirmation;

                stateWasMutated = true;
                SyncLimineConfig();
                SaveBootState();

                SystemLogger.Log(SystemLogLevel.Info, "BOOTSLOT",
                    $"Activated slot {targetSlot}. Limine boot slot updated. Restart required.");
                return true;
            }
            catch (Exception ex)
            {
                error = "Slot activation error: " + ex.Message;
                if (stateWasMutated)
                {
                    ActiveSlot = previousActive;
                    FallbackSlot = previousFallback;
                    PendingSlot = previousPending;
                    BootAttempts = previousAttempts;
                    SlotAStatus = previousAStatus;
                    SlotBStatus = previousBStatus;
                    PrebootFallbackRequested = previousPrebootFallback;
                    try
                    {
                        SyncLimineConfig();
                        SaveBootState();
                    }
                    catch (Exception recoveryEx)
                    {
                        error += " WARNING: FAILED TO RESTORE BOOT CONFIGURATION: " +
                            recoveryEx.Message;
                    }
                }
                SystemLogger.Log(SystemLogLevel.Error, "BOOTSLOT", error);
                return false;
            }
        }

        /// <summary>
        /// Performs manual rollback to the previous fallback slot.
        /// </summary>
        public static bool ManualRollback(out string error)
        {
            Initialize();
            error = string.Empty;

            string previousActive = ActiveSlot;
            string previousFallback = FallbackSlot;
            string previousPending = PendingSlot;
            int previousAttempts = BootAttempts;
            SlotHealth previousAStatus = SlotAStatus;
            SlotHealth previousBStatus = SlotBStatus;
            bool previousPrebootFallback = PrebootFallbackRequested;
            bool stateWasMutated = false;

            try
            {
                string previousSlot = FallbackSlot;
                if (previousSlot != SlotA && previousSlot != SlotB)
                {
                    error = $"Invalid rollback slot: '{previousSlot}'.";
                    return false;
                }
                if (previousSlot == ActiveSlot)
                {
                    error = "No separate fallback slot: FallbackSlot equals ActiveSlot.";
                    return false;
                }

                string kernelPath = GetSlotKernelPath(previousSlot);
                if (!File.Exists(kernelPath))
                {
                    error = $"Kernel file for fallback slot {previousSlot} is missing ({kernelPath})!";
                    return false;
                }

                if (!HasValidElfHeaderFile(kernelPath))
                {
                    error = $"Kernel image in rollback slot {previousSlot} has an invalid ELF header.";
                    return false;
                }

                string hashPath = Path.Combine(Path.GetDirectoryName(kernelPath), "kernel.sha256");
                if (File.Exists(hashPath))
                {
                    string expectedHash = File.ReadAllText(hashPath).Trim();
                    if (expectedHash.Length != 64 ||
                        !Crypto.FixedTimeEquals(ComputeFileSha256(kernelPath).ToLowerInvariant(), expectedHash.ToLowerInvariant()))
                    {
                        error = $"Kernel image SHA-256 verification failed in recovery slot {previousSlot}.";
                        return false;
                    }
                }

                string failedSlot = ActiveSlot;
                ActiveSlot = previousSlot;
                FallbackSlot = failedSlot;
                if (failedSlot == SlotA)
                    SlotAStatus = SlotHealth.Failed;
                else if (failedSlot == SlotB)
                    SlotBStatus = SlotHealth.Failed;
                if (previousSlot == SlotA && SlotAStatus == SlotHealth.Failed)
                    SlotAStatus = SlotHealth.Healthy;
                else if (previousSlot == SlotB && SlotBStatus == SlotHealth.Failed)
                    SlotBStatus = SlotHealth.Healthy;

                PendingSlot = string.Empty;
                BootAttempts = 0;
                PrebootFallbackRequested = false;
                stateWasMutated = true;

                SyncLimineConfig();
                SaveBootState();

                SystemLogger.Log(SystemLogLevel.Warning, "BOOTSLOT", $"Manual rollback to slot {previousSlot}.");
                return true;
            }
            catch (Exception ex)
            {
                error = "Manual rollback error: " + ex.Message;
                if (stateWasMutated)
                {
                    ActiveSlot = previousActive;
                    FallbackSlot = previousFallback;
                    PendingSlot = previousPending;
                    BootAttempts = previousAttempts;
                    SlotAStatus = previousAStatus;
                    SlotBStatus = previousBStatus;
                    PrebootFallbackRequested = previousPrebootFallback;
                    try
                    {
                        SyncLimineConfig();
                        SaveBootState();
                    }
                    catch (Exception recoveryEx)
                    {
                        error += " WARNING: FAILED TO RESTORE BOOT CONFIGURATION: " +
                            recoveryEx.Message;
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// Writes the Limine menu (see LimineConfigText): one ZonderqOS entry whose
        /// ${ZQ_SLOT} macro names the active slot, or the fallback slot during a
        /// BootGuard probation (BootGuard flips it for that one boot).
        /// </summary>
        public static void SyncLimineConfig()
        {
            try
            {
                // During probation the firmware fallback MUST remain the
                // default, even if BootGuard or an EFI variable is lost.
                // BootGuard requests the pending slot via one-shot UEFI variable.
                string safeSlot = (PrebootGuardEnabled && !string.IsNullOrEmpty(PendingSlot))
                    ? FallbackSlot : ActiveSlot;

                string otherSlot = safeSlot == SlotB ? SlotA : SlotB;
                SlotHealth otherHealth = otherSlot == SlotB ? SlotBStatus : SlotAStatus;
                string previous = otherHealth == SlotHealth.Healthy ? otherSlot : null;
                string dualSection = FormatPersistedDualBootSection("/boot/dualboot_entries.cfg");
                string config = LimineConfigText.Build(safeSlot, previous, dualSection);

                if (!Directory.Exists("/boot"))
                    Directory.CreateDirectory("/boot");
                if (!Directory.Exists("/boot/limine"))
                    Directory.CreateDirectory("/boot/limine");

                var targets = new List<string>(3) { "/boot/limine/limine.conf", LimineBootConfig, LimineRootConfig };

                WriteFilesAtomicallyWithRollback(targets, config);
            }
            catch (Exception ex)
            {
                SystemLogger.Log(SystemLogLevel.Error, "BOOTSLOT", "SyncLimineConfig error: " + ex.Message);
                throw;
            }
        }

        private static void MigrateLimineMenu()
        {
            try
            {
                string path = "/boot/limine/limine.conf";
                if (!File.Exists(path))
                    return;
                string text = File.ReadAllText(path);
                if (LimineConfigText.IsCurrentFormat(text) ||
                    text.IndexOf("/ZonderqOS Slot A", StringComparison.Ordinal) < 0)
                    return;
                SyncLimineConfig();
                SystemLogger.Log(SystemLogLevel.Info, "BOOTSLOT",
                    "Limine menu migrated to a single ZonderqOS entry (slot chosen automatically).");
            }
            catch (Exception ex)
            {
                SystemLogger.Log(SystemLogLevel.Warning, "BOOTSLOT", "Limine menu migration failed: " + ex.Message);
            }
        }

        public static bool RecoverBootConfigsAfterCrash()
        {
            bool recovered = false;
            try
            {
                string[] tmpFiles =
                {
                    "/boot/limine/limine.conf.tmp",
                    LimineBootConfig + ".tmp",
                    LimineRootConfig + ".tmp",
                    "/boot/dualboot_entries.cfg.tmp"
                };
                for (int i = 0; i < tmpFiles.Length; i++)
                {
                    if (File.Exists(tmpFiles[i]))
                    {
                        try
                        {
                            File.Delete(tmpFiles[i]);
                            recovered = true;
                        }
                        catch (Exception ex)
                        {
                            SystemLogger.Log(SystemLogLevel.Warning, "BOOTSLOT",
                                "Failed to clean stale temp config " + tmpFiles[i] + ": " + ex.Message);
                        }
                    }
                }

                const string dualCfg = "/boot/dualboot_entries.cfg";
                const string dualBak = dualCfg + ".bak";
                bool dualMissingOrEmpty = !File.Exists(dualCfg) || new FileInfo(dualCfg).Length == 0;
                if (dualMissingOrEmpty && File.Exists(dualBak) && new FileInfo(dualBak).Length > 0)
                {
                    File.Copy(dualBak, dualCfg, true);
                    recovered = true;
                    SystemLogger.Log(SystemLogLevel.Warning, "BOOTSLOT",
                        "Recovered /boot/dualboot_entries.cfg from .bak after interrupted write.");
                }

                string[] liminePaths = { "/boot/limine/limine.conf", LimineBootConfig, LimineRootConfig };
                bool needsRepair = false;
                for (int i = 0; i < liminePaths.Length; i++)
                {
                    if (!File.Exists(liminePaths[i]))
                    {
                        needsRepair = true;
                        break;
                    }
                    string text = File.ReadAllText(liminePaths[i]);
                    if (string.IsNullOrWhiteSpace(text) ||
                        text.IndexOf("protocol:", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        needsRepair = true;
                        break;
                    }
                }

                if (needsRepair)
                {
                    if (RestoreLimineConfigFromBackup())
                    {
                        recovered = true;
                        SystemLogger.Log(SystemLogLevel.Warning, "BOOTSLOT",
                            "Restored limine.conf copies from .bak after interrupted write.");
                    }
                    else
                    {
                        SyncLimineConfig();
                        recovered = true;
                        SystemLogger.Log(SystemLogLevel.Warning, "BOOTSLOT",
                            "Regenerated missing/corrupted limine.conf copies from BootSlotManager state.");
                    }
                }
            }
            catch (Exception ex)
            {
                SystemLogger.Log(SystemLogLevel.Error, "BOOTSLOT",
                    "Boot config crash recovery warning: " + ex.Message);
            }
            return recovered;
        }

        public static bool RestoreLimineConfigFromBackup()
        {
            string[] candidates = { "/boot/limine/limine.conf", LimineBootConfig, LimineRootConfig };
            string bestBackupContent = null;
            for (int i = 0; i < candidates.Length; i++)
            {
                string bak = candidates[i] + ".bak";
                if (File.Exists(bak))
                {
                    string content = File.ReadAllText(bak);
                    if (!string.IsNullOrWhiteSpace(content) &&
                        content.IndexOf("protocol:", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        bestBackupContent = content;
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(bestBackupContent))
                return false;

            if (!Directory.Exists("/boot"))
                Directory.CreateDirectory("/boot");
            if (!Directory.Exists("/boot/limine"))
                Directory.CreateDirectory("/boot/limine");

            for (int i = 0; i < candidates.Length; i++)
                File.WriteAllText(candidates[i], bestBackupContent);
            return true;
        }

        private static void WriteFilesAtomicallyWithRollback(List<string> paths, string content)
        {
            byte[] payload = Encoding.UTF8.GetBytes(content);
            var backedUp = new List<string>(paths.Count);
            try
            {
                // Stage 1: Write and verify .tmp files for all targets first.
                for (int i = 0; i < paths.Count; i++)
                {
                    string tmp = paths[i] + ".tmp";
                    if (File.Exists(tmp))
                        File.Delete(tmp);
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                    {
                        fs.Write(payload, 0, payload.Length);
                        fs.Flush();
                    }
                    if (new FileInfo(tmp).Length != payload.Length)
                        throw new IOException("Staged limine.conf size mismatch: " + tmp);
                }

                // Stage 2: Back up existing valid configs to .bak and commit staged .tmp files.
                for (int i = 0; i < paths.Count; i++)
                {
                    string dst = paths[i];
                    string tmp = dst + ".tmp";
                    string bak = dst + ".bak";
                    if (File.Exists(dst))
                    {
                        File.Copy(dst, bak, true);
                        backedUp.Add(dst);
                    }
                    try
                    {
                        if (File.Exists(dst))
                            File.Delete(dst);
                        File.Move(tmp, dst);
                    }
                    catch
                    {
                        File.Copy(tmp, dst, true);
                        if (File.Exists(tmp))
                            File.Delete(tmp);
                    }
                }
            }
            catch
            {
                for (int i = 0; i < paths.Count; i++)
                {
                    try
                    {
                        string tmp = paths[i] + ".tmp";
                        if (File.Exists(tmp))
                            File.Delete(tmp);
                    }
                    catch { }
                }
                for (int i = 0; i < backedUp.Count; i++)
                {
                    try
                    {
                        string dst = backedUp[i];
                        string bak = dst + ".bak";
                        if (File.Exists(bak))
                            File.Copy(bak, dst, true);
                    }
                    catch { }
                }
                throw;
            }
        }

        private static bool HasExplicitNonEmptyLimineSelector(string pathOrUri)
        {
            if (string.IsNullOrWhiteSpace(pathOrUri))
                return false;
            string s = pathOrUri.Trim();
            int marker = s.IndexOf("):/", StringComparison.Ordinal);
            if (marker <= 0)
                return false;
            int openParen = s.IndexOf('(');
            if (openParen <= 0 || openParen >= marker - 1)
                return false;
            string scheme = s.Substring(0, openParen).Trim();
            string arg = s.Substring(openParen + 1, marker - openParen - 1).Trim();
            if (arg.Length == 0)
                return false;
            return string.Equals(scheme, "guid", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(scheme, "uuid", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(scheme, "boot", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(scheme, "hdd", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(scheme, "fslabel", StringComparison.OrdinalIgnoreCase);
        }

        private static string ExtractRelativeLimineEfiPath(string pathOrUri)
        {
            string s = (pathOrUri ?? string.Empty).Trim();
            int marker = s.IndexOf("):/", StringComparison.Ordinal);
            if (marker >= 0)
                s = s.Substring(marker + 2);
            else
            {
                int colonSlash = s.IndexOf(":/", StringComparison.Ordinal);
                if (colonSlash >= 0)
                    s = s.Substring(colonSlash + 1);
            }
            if (!s.StartsWith("/"))
                s = "/" + s;
            return s;
        }

        // Self-contained parser compatible with DualBootManager.LoadSavedEntries("/boot/dualboot_entries.cfg")
        private static string FormatPersistedDualBootSection(string dualBootCfgPath)
        {
            try
            {
                string effectivePath = dualBootCfgPath;
                if (string.IsNullOrEmpty(effectivePath) || !File.Exists(effectivePath))
                {
                    string bakPath = effectivePath + ".bak";
                    if (!string.IsNullOrEmpty(effectivePath) && File.Exists(bakPath))
                        effectivePath = bakPath;
                    else
                        return string.Empty;
                }

                string[] lines = File.ReadAllLines(effectivePath);
                var sb = new StringBuilder();
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0 || line[0] == '#')
                        continue;

                    string[] parts = line.Split('|');
                    if (parts.Length < 3)
                        continue;

                    string protocol = parts[0].Trim();
                    string title = parts[1].Trim().TrimStart('/');
                    string pathOrDrive = parts[2].Trim();
                    int partIdx = 0;
                    if (parts.Length >= 4)
                        int.TryParse(parts[3].Trim(), out partIdx);
                    string comment = parts.Length >= 5 ? parts[4].Trim() : string.Empty;
                    string espPartUuid = parts.Length >= 6 ? parts[5].Trim() : string.Empty;

                    if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(pathOrDrive))
                        continue;

                    if (sb.Length > 0)
                        sb.Append('\n');

                    sb.Append('/').Append(title).Append('\n');
                    if (!string.IsNullOrEmpty(comment))
                        sb.Append("    comment: ").Append(comment).Append('\n');

                    if (string.Equals(protocol, "bios", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(protocol, "bios_chainload", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.Append("    protocol: bios\n");
                        sb.Append("    drive: ").Append(pathOrDrive).Append('\n');
                        if (partIdx > 0)
                            sb.Append("    partition: ").Append(partIdx).Append('\n');
                    }
                    else
                    {
                        string efiPath = pathOrDrive;
                        if (!HasExplicitNonEmptyLimineSelector(efiPath))
                        {
                            string relPath = ExtractRelativeLimineEfiPath(efiPath);
                            if (!string.IsNullOrEmpty(espPartUuid))
                                efiPath = "guid(" + espPartUuid.ToLowerInvariant() + "):" + relPath;
                            else
                                efiPath = "boot(" + (partIdx > 0 ? partIdx : 1) + "):" + relPath;
                        }
                        sb.Append("    protocol: efi\n");
                        sb.Append("    path: ").Append(efiPath).Append('\n');
                        sb.Append("    image_path: ").Append(efiPath).Append('\n');
                    }
                }
                return sb.ToString();
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
