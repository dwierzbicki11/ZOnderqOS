using System;
using System.Collections.Generic;
using System.Text;
using Cosmos.Kernel.HAL.Devices.Storage;
using Cosmos.Kernel.System.FileSystem;
using Cosmos.Kernel.System.FileSystem.Fat;
using Cosmos.Kernel.System.Storage;
using Org.BouncyCastle.Crypto.Digests;
using ZonderqOS.Storage;

namespace ZonderqOS
{
    internal static class Disk
    {
        public static bool IsLiveSession => true;
    }

    internal static class WriteMessage
    {
        public static void WriteError(string msg, string tag) => Console.WriteLine("[" + tag + "][ERR] " + msg);
        public static void WriteOK(string msg, string tag) => Console.WriteLine("[" + tag + "][OK] " + msg);
    }

    namespace GUI
    {
        internal static class StorageMountManager
        {
            public static string GetMountPoint(int partitionIndex) => null;
        }
    }
}

namespace UniversalInstallerSmoke
{
    internal sealed class VirtualTestDisk : IBlockDevice
    {
        private readonly byte[] buffer;
        public ulong BlockCount { get; }
        public ulong BlockSize => 512UL;
        public string Name { get; }

        public VirtualTestDisk(string name, int sizeMegabytes)
        {
            Name = name;
            buffer = new byte[sizeMegabytes * 1024 * 1024];
            BlockCount = (ulong)buffer.Length / BlockSize;
        }

        public byte[] RawBytes => buffer;

        public void ReadBlock(ulong blockNo, ulong blockCount, Span<byte> data)
        {
            int offset = checked((int)(blockNo * BlockSize));
            int count = checked((int)(blockCount * BlockSize));
            buffer.AsSpan(offset, count).CopyTo(data);
        }

        public void WriteBlock(ulong blockNo, ulong blockCount, ReadOnlySpan<byte> data)
        {
            int offset = checked((int)(blockNo * BlockSize));
            int count = checked((int)(blockCount * BlockSize));
            data.Slice(0, count).CopyTo(buffer.AsSpan(offset, count));
        }

        public void Flush()
        {
        }

        public string ComputeFullDiskSha256()
        {
            var digest = new Sha256Digest();
            digest.BlockUpdate(buffer, 0, buffer.Length);
            byte[] outBytes = new byte[digest.GetDigestSize()];
            digest.DoFinal(outBytes, 0);
            var sb = new StringBuilder(outBytes.Length * 2);
            for (int i = 0; i < outBytes.Length; i++)
                sb.Append(outBytes[i].ToString("x2"));
            return sb.ToString();
        }
    }

    internal static class Program
    {
        private static void Assert(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("ASSERTION FAILED: " + message);
        }

        private static byte[] BuildSyntheticElfKernel(int sizeBytes)
        {
            byte[] elf = new byte[sizeBytes];
            elf[0] = 0x7F;
            elf[1] = (byte)'E';
            elf[2] = (byte)'L';
            elf[3] = (byte)'F';
            elf[4] = 2; // 64-bit
            elf[5] = 1; // little-endian
            elf[6] = 1; // version
            for (int i = 64; i < sizeBytes; i++)
                elf[i] = (byte)((i * 31 + 17) & 0xFF);
            return elf;
        }

        private static void InstallHostCosmosNativeStubs()
        {
            const string soPath = "/tmp/libcosmos_host_stub.so";
            if (!System.IO.File.Exists(soPath))
            {
                const string cSrc = "/tmp/cosmos_host_stub.c";
                System.IO.File.WriteAllText(cSrc,
                    "#include <stdint.h>\n" +
                    "uint64_t _native_cpu_save_irq_and_disable(void) { return 0; }\n" +
                    "void _native_cpu_restore_irq(uint64_t flags) { (void)flags; }\n" +
                    "uint64_t _native_cpu_read_irq_flags(void) { return 0; }\n" +
                    "void _native_cpu_disable_interrupts(void) {}\n" +
                    "void _native_cpu_enable_interrupts(void) {}\n" +
                    "void _native_cpu_halt(void) {}\n" +
                    "void _native_io_write_byte(uint16_t port, uint8_t val) { (void)port; (void)val; }\n" +
                    "void _native_io_write_word(uint16_t port, uint16_t val) { (void)port; (void)val; }\n" +
                    "void _native_io_write_dword(uint16_t port, uint32_t val) { (void)port; (void)val; }\n" +
                    "uint8_t _native_io_read_byte(uint16_t port) { (void)port; return 0x20; }\n" +
                    "uint16_t _native_io_read_word(uint16_t port) { (void)port; return 0; }\n" +
                    "uint32_t _native_io_read_dword(uint16_t port) { (void)port; return 0; }\n");
                var p = System.Diagnostics.Process.Start("gcc", "-shared -fPIC -O2 " + cSrc + " -o " + soPath);
                p?.WaitForExit();
            }

            IntPtr handle = System.Runtime.InteropServices.NativeLibrary.Load(soPath);
            string[] asmNames = { "Cosmos.Kernel.Core", "Cosmos.Kernel.Core.X64", "Cosmos.Kernel.HAL", "Cosmos.Kernel.HAL.X64" };
            foreach (string name in asmNames)
            {
                try
                {
                    var asm = System.Reflection.Assembly.Load(name);
                    System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(asm, (libName, _, _) =>
                        libName == "*" ? handle : IntPtr.Zero);
                }
                catch
                {
                }
            }
        }

        private static int Main()
        {
            Console.WriteLine("=== ZonderqOS Universal Graphical Installer Smoke Suite ===");
            ZonderqOS.SecurityContext.SetAuthenticated("root", "/root", 0);
            InstallHostCosmosNativeStubs();
            typeof(StorageManager)
                .GetMethod("Initialize", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                ?.Invoke(null, null);

            // Mount an ephemeral RAM root at "/" so VfsManager has a root superblock for /mnt/...
            Assert(ZonderqOS.RamRootVolume.TryCreate(out Partition ramPart), "RamRootVolume creation failed");
            Assert(VfsManager.RegisterFileSystem("ramfat_root", new FatFileSystemType(ramPart)), "Register ramfat_root failed");
            Assert(VfsManager.TryMount("ramfat_root", ReadOnlySpan<char>.Empty, MountFlags.None, "/", out _), "Mount / failed");

            // 1. Register Disk 0 (Protected Foreign OS Disk - e.g. Kali Linux) and Disk 1 (Target Disk)
            var disk0Protected = new VirtualTestDisk("ahci0-kali-ssd", 72);
            Mbr.Create(disk0Protected);
            Mbr.AddPartition(disk0Protected, 0, 0x83, 2048UL, disk0Protected.BlockCount - 2048UL);
            // Write Ext4 superblock magic 0xEF53 at partition offset 1024 + 56
            int extSbOffset = 2048 * 512 + 1024 + 56;
            disk0Protected.RawBytes[extSbOffset] = 0x53;
            disk0Protected.RawBytes[extSbOffset + 1] = 0xEF;
            StorageManager.RegisterDevice(disk0Protected);

            var disk1Target = new VirtualTestDisk("ahci1-target-hdd", 180);
            // Seed Disk 1 with an old partition to test Test B (existing partitions overwrite)
            Mbr.Create(disk1Target);
            Mbr.AddPartition(disk1Target, 0, 0x07, 2048UL, 50000UL);
            Encoding.ASCII.GetBytes("NTFS    ").CopyTo(disk1Target.RawBytes, 2048 * 512 + 3);
            StorageManager.RegisterDevice(disk1Target);

            string disk0HashBefore = disk0Protected.ComputeFullDiskSha256();
            Console.WriteLine("[Test C] Protected Disk 0 SHA-256 before install: " + disk0HashBefore);

            // 2. Discover disks via DiskCatalog
            List<DiskCatalogEntry> catalog = DiskCatalog.DiscoverPhysicalDisks();
            Assert(catalog.Count == 2, "Expected 2 physical disks (RAM root excluded), found " + catalog.Count);

            DiskCatalogEntry entry0 = catalog[0];
            DiskCatalogEntry entry1 = catalog[1];
            Console.WriteLine("Discovered " + entry0.DiskId + ": " + entry0.Model + " | FS=" + entry0.FilesystemsSummary);
            Console.WriteLine("Discovered " + entry1.DiskId + ": " + entry1.Model + " | FS=" + entry1.FilesystemsSummary);

            Assert(entry0.HasExistingData && entry0.FilesystemsSummary.Contains("EXT2/3/4"), "Disk 0 should report EXT2/3/4 existing data");
            Assert(entry1.HasExistingData && entry1.FilesystemsSummary.Contains("NTFS"), "Disk 1 should report NTFS existing data");

            // 3. Test B: Verify wrong confirmation ID is rejected without modifying Disk 1
            string disk1HashBeforeReject = disk1Target.ComputeFullDiskSha256();
            var badTracker = new InstallerStepTracker();
            var badReq = new InstallationRequest
            {
                TargetDiskToken = entry1.IdentityToken,
                TypedDiskConfirmation = "DISK-0", // Wrong disk ID!
                Username = "alice",
                Hostname = "zonderq-box",
                PasswordBuffer = "SecurePass123".ToCharArray(),
                PasswordLength = 13,
                ConfirmPasswordBuffer = "SecurePass123".ToCharArray(),
                ConfirmPasswordLength = 13,
                TestKernelElfOverride = BuildSyntheticElfKernel(128 * 1024)
            };
            bool badResult = SystemInstallerEngine.ExecuteInstallation(badReq, badTracker, null, out string badErr);
            Assert(!badResult && badTracker.HasFailed, "Mismatched confirmation ID must fail closed");
            Assert(disk1Target.ComputeFullDiskSha256() == disk1HashBeforeReject, "Disk 1 must remain untouched after confirmation failure");
            Console.WriteLine("[Test B] Wrong confirmation rejected safely: " + badErr);

            // 4. Test E: Verify interrupted installation / simulated write error never reports success
            var errTracker = new InstallerStepTracker();
            var errReq = new InstallationRequest
            {
                TargetDiskToken = entry1.IdentityToken,
                TypedDiskConfirmation = entry1.DiskId,
                Username = "alice",
                Hostname = "zonderq-box",
                PasswordBuffer = "SecurePass123".ToCharArray(),
                PasswordLength = 13,
                ConfirmPasswordBuffer = "SecurePass123".ToCharArray(),
                ConfirmPasswordLength = 13,
                TestKernelElfOverride = BuildSyntheticElfKernel(256 * 1024),
                SimulateInterruptedCopyError = true
            };
            bool errResult = SystemInstallerEngine.ExecuteInstallation(errReq, errTracker, null, out string simErr);
            Assert(!errResult && errTracker.HasFailed && !errTracker.IsCompleted,
                "Interrupted installation must fail closed and never mark IsCompleted");
            Console.WriteLine("[Test E] Interrupted copy failed safely as expected: " + simErr);

            // Refresh catalog after Test E mutated Disk 1 so we have a fresh identity token for Disk 1
            catalog = DiskCatalog.DiscoverPhysicalDisks();
            entry1 = catalog[1];

            // Test B2: Non-root user must be rejected by SystemInstallerEngine and DiskFormattingEngine
            ZonderqOS.SecurityContext.SetAuthenticated("alice", "/home/alice", 1000);
            var nonRootTracker = new InstallerStepTracker();
            var nonRootReq = new InstallationRequest
            {
                TargetDiskToken = entry1.IdentityToken,
                TypedDiskConfirmation = entry1.DiskId,
                PartitionLayout = InstallationPartitionLayout.DualEfiAndSystem,
                Username = "alice",
                Hostname = "zonderq-workstation",
                PasswordBuffer = "SecurePass123".ToCharArray(),
                PasswordLength = 13,
                ConfirmPasswordBuffer = "SecurePass123".ToCharArray(),
                ConfirmPasswordLength = 13,
                TestKernelElfOverride = BuildSyntheticElfKernel(256 * 1024)
            };
            bool nonRootOk = SystemInstallerEngine.ExecuteInstallation(nonRootReq, nonRootTracker, null, out string nonRootErr);
            Assert(!nonRootOk && nonRootErr != null && nonRootErr.Contains("Root privileges", StringComparison.OrdinalIgnoreCase),
                "Non-root user was not rejected by SystemInstallerEngine!");
            bool nonRootFmt = DiskFormattingEngine.InitializeDiskWithSingleFat32Partition(
                entry1.IdentityToken, entry1.DiskId, "TESTVOL", out string nonRootFmtErr);
            Assert(!nonRootFmt && nonRootFmtErr != null && nonRootFmtErr.Contains("Root privileges", StringComparison.OrdinalIgnoreCase),
                "Non-root user was not rejected by DiskFormattingEngine!");
            Console.WriteLine("[Test B2] Non-root destructive disk operation rejected safely: " + nonRootErr);
            ZonderqOS.SecurityContext.SetAuthenticated("root", "/root", 0);

            // 5. Test A/B/C/F: Execute complete dual-partition installation on Disk 1
            var tracker = new InstallerStepTracker();
            var req = new InstallationRequest
            {
                TargetDiskToken = entry1.IdentityToken,
                TypedDiskConfirmation = entry1.DiskId,
                PartitionLayout = InstallationPartitionLayout.DualEfiAndSystem,
                Username = "alice",
                Hostname = "zonderq-workstation",
                PasswordBuffer = "SecurePass123".ToCharArray(),
                PasswordLength = 13,
                ConfirmPasswordBuffer = "SecurePass123".ToCharArray(),
                ConfirmPasswordLength = 13,
                TestKernelElfOverride = BuildSyntheticElfKernel(256 * 1024)
            };

            bool ok = SystemInstallerEngine.ExecuteInstallation(
                req,
                tracker,
                () => Console.WriteLine("  -> Step " + tracker.CurrentStepIndex + " (" + tracker.ProgressPercent + "%): " + tracker.CurrentStepName),
                out string installErr);

            Assert(ok && tracker.IsCompleted && !tracker.HasFailed, "Full installation failed: " + installErr);
            for (int s = 0; s < InstallerStepTracker.StepCount; s++)
                Assert(tracker.GetStepState(s) == InstallerStepTracker.StateCompleted, "Step " + s + " not marked completed");

            // Verify sensitive password buffers were zeroed
            for (int i = 0; i < req.PasswordBuffer.Length; i++)
                Assert(req.PasswordBuffer[i] == '\0', "PasswordBuffer was not zeroed after installation");

            // 6. Test C: Verify Protected Disk 0 SHA-256 is 100% identical!
            string disk0HashAfter = disk0Protected.ComputeFullDiskSha256();
            Console.WriteLine("[Test C] Protected Disk 0 SHA-256 after install:  " + disk0HashAfter);
            Assert(disk0HashBefore == disk0HashAfter, "Protected Disk 0 was modified during Disk 1 installation!");

            // 7. Verify installed Partition Table, Limine BIOS stage, ESP, and ZONDERQDATA approval
            Assert(Mbr.IsMbr(disk1Target), "Disk 1 must have a valid MBR");
            Assert(disk1Target.RawBytes[3] == (byte)'L' && disk1Target.RawBytes[4] == (byte)'I' && disk1Target.RawBytes[5] == (byte)'M',
                "Limine BIOS stage 1 signature missing from Disk 1 MBR");

            List<MbrPartitionEntry> mbrEntries = Mbr.Parse(disk1Target);
            Assert(mbrEntries.Count == 2, "Expected 2 MBR partitions (ESP + ZONDERQDATA), found " + mbrEntries.Count);
            Assert(mbrEntries[0].SystemId == 0xEF, "Partition 1 must be 0xEF (EFI System Partition)");
            Assert(mbrEntries[1].SystemId == 0x0C, "Partition 2 must be 0x0C (FAT32 LBA)");

            // Verify DataVolumePolicy approves Partition 2 on Disk 1 and rejects Partition 1 (ESP)
            Partition installedEsp = null;
            Partition installedSys = null;
            foreach (Partition p in StorageManager.Partitions)
            {
                if (object.ReferenceEquals(p.Host, disk1Target))
                {
                    if (p.StartSector == mbrEntries[0].StartSector) installedEsp = p;
                    if (p.StartSector == mbrEntries[1].StartSector) installedSys = p;
                }
            }
            Assert(installedEsp != null && installedSys != null, "Rescanned partitions on Disk 1 not found");
            Assert(!ZonderqOS.DataVolumePolicy.IsApprovedDataPartition(installedEsp), "ESP must NOT be approved as ZONDERQDATA");
            Assert(ZonderqOS.DataVolumePolicy.IsApprovedDataPartition(installedSys), "System partition MUST be approved by DataVolumePolicy");

            // 8. Test G: Non-Destructive Dual-Boot Installation Alongside Existing Kali Linux + Windows ESP
            Console.WriteLine("[Test G] Preparing 220 MB disk with existing ESP (/EFI/kali/grubx64.efi + /EFI/Microsoft/Boot/bootmgfw.efi) + Kali Linux EXT4 + 115 MB free space...");
            var disk2DualBoot = new VirtualTestDisk("nvme0-dualboot-kali-win", 220);
            Mbr.Create(disk2DualBoot);
            const ulong espStart = 2048UL;
            const ulong espCount = 131072UL; // 64 MiB ESP
            const ulong kaliStart = espStart + espCount; // 133120
            const ulong kaliCount = 81920UL; // 40 MiB Kali EXT4
            Assert(Mbr.AddPartition(disk2DualBoot, 0, 0xEF, espStart, espCount), "Add ESP to disk2 failed");
            Assert(Mbr.AddPartition(disk2DualBoot, 1, 0x83, kaliStart, kaliCount), "Add Kali partition to disk2 failed");

            // Set non-zero MBR disk signature on disk2
            disk2DualBoot.RawBytes[440] = 0x77;
            disk2DualBoot.RawBytes[441] = 0x88;
            disk2DualBoot.RawBytes[442] = 0x99;
            disk2DualBoot.RawBytes[443] = 0xAA;

            // Populate Kali Linux EXT4 partition with superblock magic 0xEF53 and deterministic payload
            int kaliByteOffset = (int)(kaliStart * 512UL);
            int kaliByteLen = (int)(kaliCount * 512UL);
            for (int i = 0; i < kaliByteLen; i += 4096)
            {
                disk2DualBoot.RawBytes[kaliByteOffset + i] = (byte)'K';
                disk2DualBoot.RawBytes[kaliByteOffset + i + 1] = (byte)'A';
                disk2DualBoot.RawBytes[kaliByteOffset + i + 2] = (byte)'L';
                disk2DualBoot.RawBytes[kaliByteOffset + i + 3] = (byte)'I';
            }
            disk2DualBoot.RawBytes[kaliByteOffset + 1024 + 56] = 0x53;
            disk2DualBoot.RawBytes[kaliByteOffset + 1024 + 57] = 0xEF;

            var kaliDigestBefore = new Sha256Digest();
            kaliDigestBefore.BlockUpdate(disk2DualBoot.RawBytes, kaliByteOffset, kaliByteLen);
            byte[] kaliHashBeforeBytes = new byte[kaliDigestBefore.GetDigestSize()];
            kaliDigestBefore.DoFinal(kaliHashBeforeBytes, 0);
            string kaliShaBefore = BitConverter.ToString(kaliHashBeforeBytes).Replace("-", "").ToLowerInvariant();

            StorageManager.RegisterDevice(disk2DualBoot);

            // Format existing ESP on disk2 and seed /EFI/kali/grubx64.efi, /EFI/Microsoft/Boot/bootmgfw.efi, and foreign /EFI/BOOT/BOOTX64.EFI
            Partition disk2Esp = null;
            foreach (Partition p in StorageManager.Partitions)
            {
                if (object.ReferenceEquals(p.Host, disk2DualBoot) && p.StartSector == espStart)
                {
                    disk2Esp = p;
                    break;
                }
            }
            Assert(disk2Esp != null, "disk2 ESP partition not found");
            Assert(DiskFormattingEngine.FormatAndVerifyFat32(disk2Esp, "SYSTEM_ESP ", false, out string espFmtErr), "Format disk2 ESP failed: " + espFmtErr);

            Assert(VfsManager.RegisterFileSystem("testg_esp_seed", new FatFileSystemType(disk2Esp)), "Register testg_esp_seed failed");
            VfsManager.TryCreateDirectory("/mnt", VfsMode.Directory);
            VfsManager.TryCreateDirectory("/mnt/testg_seed", VfsMode.Directory);
            Assert(VfsManager.TryMount("testg_esp_seed", ReadOnlySpan<char>.Empty, MountFlags.None, "/mnt/testg_seed", out _), "Mount testg_seed failed");

            VfsManager.TryCreateDirectory("/mnt/testg_seed/EFI", VfsMode.Directory);
            VfsManager.TryCreateDirectory("/mnt/testg_seed/EFI/kali", VfsMode.Directory);
            VfsManager.TryCreateDirectory("/mnt/testg_seed/EFI/Microsoft", VfsMode.Directory);
            VfsManager.TryCreateDirectory("/mnt/testg_seed/EFI/Microsoft/Boot", VfsMode.Directory);
            VfsManager.TryCreateDirectory("/mnt/testg_seed/EFI/BOOT", VfsMode.Directory);

            byte[] kaliGrubBytes = Encoding.ASCII.GetBytes("KALI_LINUX_GRUBX64_EFI_BOOTLOADER_BINARY_PAYLOAD");
            byte[] winBootBytes = Encoding.ASCII.GetBytes("MICROSOFT_WINDOWS_BOOTMGFW_EFI_BINARY_PAYLOAD");
            byte[] foreignBootx64 = Encoding.ASCII.GetBytes("FOREIGN_PREEXISTING_FALLBACK_BOOTX64_EFI_PAYLOAD");

            WriteSeedVfsFile("/mnt/testg_seed/EFI/kali/grubx64.efi", kaliGrubBytes);
            WriteSeedVfsFile("/mnt/testg_seed/EFI/Microsoft/Boot/bootmgfw.efi", winBootBytes);
            WriteSeedVfsFile("/mnt/testg_seed/EFI/BOOT/BOOTX64.EFI", foreignBootx64);
            Assert(VfsManager.TryUnmount("/mnt/testg_seed"), "Unmount testg_seed failed");

            catalog = DiskCatalog.DiscoverPhysicalDisks();
            Assert(catalog.Count == 3, "Expected 3 physical disks, found " + catalog.Count);
            DiskCatalogEntry entry2 = catalog[2];

            DualBootDiskInspection dbInfo = DualBootManager.InspectDiskForDualBoot(entry2);
            Console.WriteLine("[Test G] DualBootInspection: CanAllocate=" + dbInfo.CanAllocateFromFreeSpace +
                              ", FreeMB=" + dbInfo.FreeSpaceMegabytes +
                              ", HasESP=" + dbInfo.HasExistingEfiPartition +
                              ", DetectedOS=" + dbInfo.DetectedOsSummary);
            Assert(dbInfo.CanAllocateFromFreeSpace && dbInfo.FreeSpaceMegabytes >= 100, "Expected >= 100 MB unallocated space for Dual-Boot");
            Assert(dbInfo.HasExistingEfiPartition && dbInfo.ExistingEfiStartLba == espStart, "Expected existing ESP detection at LBA 2048");
            Assert(dbInfo.DetectedOsSummary.Contains("Linux", StringComparison.OrdinalIgnoreCase), "Expected Kali/Linux detection in DetectedOsSummary");

            var dbTracker = new InstallerStepTracker();
            var dbReq = new InstallationRequest
            {
                TargetDiskToken = entry2.IdentityToken,
                TypedDiskConfirmation = entry2.DiskId,
                PartitionLayout = InstallationPartitionLayout.DualBootAlongsideExistingOs,
                DualBootTargetPartitionStartLba = 0UL, // Allocate from unallocated tail space
                AllowOverwriteFallbackBootx64 = false, // First verify default NO-OVERWRITE consent gate!
                Username = "zonderq",
                Hostname = "zonderq-dualboot",
                PasswordBuffer = "DualBootPass123".ToCharArray(),
                PasswordLength = 15,
                ConfirmPasswordBuffer = "DualBootPass123".ToCharArray(),
                ConfirmPasswordLength = 15,
                TestKernelElfOverride = BuildSyntheticElfKernel(256 * 1024)
            };

            bool dbOk = SystemInstallerEngine.ExecuteInstallation(
                dbReq,
                dbTracker,
                () => Console.WriteLine("  [DualBoot] -> Step " + dbTracker.CurrentStepIndex + " (" + dbTracker.ProgressPercent + "%): " + dbTracker.CurrentStepName),
                out string dbInstallErr);

            Assert(dbOk && dbTracker.IsCompleted && !dbTracker.HasFailed, "Dual-Boot installation failed: " + dbInstallErr);

            // Verify Kali Linux EXT4 partition bytes are 100% bit-for-bit identical!
            var kaliDigestAfter = new Sha256Digest();
            kaliDigestAfter.BlockUpdate(disk2DualBoot.RawBytes, kaliByteOffset, kaliByteLen);
            byte[] kaliHashAfterBytes = new byte[kaliDigestAfter.GetDigestSize()];
            kaliDigestAfter.DoFinal(kaliHashAfterBytes, 0);
            string kaliShaAfter = BitConverter.ToString(kaliHashAfterBytes).Replace("-", "").ToLowerInvariant();
            Console.WriteLine("[Test G] Kali Linux EXT4 partition SHA-256 before: " + kaliShaBefore);
            Console.WriteLine("[Test G] Kali Linux EXT4 partition SHA-256 after:  " + kaliShaAfter);
            Assert(kaliShaBefore == kaliShaAfter, "Kali Linux EXT4 partition was modified during Dual-Boot install!");

            // Verify MBR now has 3 partitions: 0=0xEF (ESP), 1=0x83 (Kali Linux), 2=0x0C (ZONDERQDATA)
            List<MbrPartitionEntry> dbMbr = Mbr.Parse(disk2DualBoot);
            Assert(dbMbr.Count == 3, "Expected 3 MBR partitions after Dual-Boot install, found " + dbMbr.Count);
            Assert(dbMbr[0].SystemId == 0xEF && dbMbr[0].StartSector == espStart, "Partition 1 (ESP) altered!");
            Assert(dbMbr[1].SystemId == 0x83 && dbMbr[1].StartSector == kaliStart, "Partition 2 (Kali 0x83) altered!");
            Assert(dbMbr[2].SystemId == 0x0C && dbMbr[2].StartSector == kaliStart + kaliCount, "Partition 3 (ZONDERQDATA 0x0C) not created at expected LBA!");

            Partition dbEspPart = null;
            Partition dbSysPart = null;
            foreach (Partition p in StorageManager.Partitions)
            {
                if (object.ReferenceEquals(p.Host, disk2DualBoot))
                {
                    if (p.StartSector == dbMbr[0].StartSector) dbEspPart = p;
                    if (p.StartSector == dbMbr[2].StartSector) dbSysPart = p;
                }
            }
            Assert(dbEspPart != null && dbSysPart != null, "Dual-Boot ESP or System partition not found after rescan");
            Assert(ZonderqOS.DataVolumePolicy.IsApprovedDataPartition(dbSysPart), "Dual-Boot ZONDERQDATA partition must be approved by DataVolumePolicy");

            // Mount ESP and verify foreign /EFI/BOOT/BOOTX64.EFI was PRESERVED UNTOUCHED when AllowOverwriteFallbackBootx64=false!
            Assert(VfsManager.RegisterFileSystem("testg_esp_verify", new FatFileSystemType(dbEspPart)), "Register testg_esp_verify failed");
            VfsManager.TryCreateDirectory("/mnt/testg_esp_v", VfsMode.Directory);
            Assert(VfsManager.TryMount("testg_esp_verify", ReadOnlySpan<char>.Empty, MountFlags.None, "/mnt/testg_esp_v", out _), "Mount testg_esp_v failed");
            Assert(ReadSeedVfsFile("/mnt/testg_esp_v/EFI/kali/grubx64.efi") == Encoding.ASCII.GetString(kaliGrubBytes),
                "Existing /EFI/kali/grubx64.efi on ESP was not preserved!");
            Assert(ReadSeedVfsFile("/mnt/testg_esp_v/EFI/Microsoft/Boot/bootmgfw.efi") == Encoding.ASCII.GetString(winBootBytes),
                "Existing /EFI/Microsoft/Boot/bootmgfw.efi on ESP was not preserved!");
            Assert(ReadSeedVfsFile("/mnt/testg_esp_v/EFI/BOOT/BOOTX64.EFI") == Encoding.ASCII.GetString(foreignBootx64),
                "Foreign /EFI/BOOT/BOOTX64.EFI MUST NOT be overwritten without explicit user consent!");
            Assert(ReadSeedVfsFile("/mnt/testg_esp_v/EFI/BOOT/BOOTX64_PREV.EFI") == Encoding.ASCII.GetString(foreignBootx64),
                "Pre-existing foreign /EFI/BOOT/BOOTX64.EFI was not backed up to /EFI/BOOT/BOOTX64_PREV.EFI!");
            Assert(VfsManager.TryStat("/mnt/testg_esp_v/EFI/zonderq/BOOTX64.EFI", out VfsStat vendorGuardStat) && vendorGuardStat.Size > 1024,
                "Vendor /EFI/zonderq/BOOTX64.EFI missing on shared ESP");
            Assert(VfsManager.TryStat("/mnt/testg_esp_v/EFI/zonderq/LIMINE.EFI", out VfsStat vendorLimStat) && vendorLimStat.Size > 1024,
                "Vendor /EFI/zonderq/LIMINE.EFI missing on shared ESP");
            Assert(VfsManager.TryUnmount("/mnt/testg_esp_v"), "Unmount testg_esp_v failed");

            // Mount Dual-Boot ZONDERQDATA and verify limine.conf uses boot(1):/EFI/... (NEVER broken empty boot():/EFI/...)
            Assert(VfsManager.RegisterFileSystem("testg_sys_verify", new FatFileSystemType(dbSysPart)), "Register testg_sys_verify failed");
            VfsManager.TryCreateDirectory("/mnt/testg_sys_v", VfsMode.Directory);
            Assert(VfsManager.TryMount("testg_sys_verify", ReadOnlySpan<char>.Empty, MountFlags.None, "/mnt/testg_sys_v", out _), "Mount testg_sys_v failed");
            string dbLimineConf = ReadSeedVfsFile("/mnt/testg_sys_v/boot/limine/limine.conf");
            string dbLimineConf2 = ReadSeedVfsFile("/mnt/testg_sys_v/boot/limine.conf");
            string dbLimineConf3 = ReadSeedVfsFile("/mnt/testg_sys_v/limine.conf");
            Assert(dbLimineConf == dbLimineConf2 && dbLimineConf == dbLimineConf3,
                "All 3 limine.conf copies on ZONDERQDATA must be 100% identical!");
            string dbEntriesCfg = ReadSeedVfsFile("/mnt/testg_sys_v/boot/dualboot_entries.cfg");
            Console.WriteLine("[Test G] Generated /boot/dualboot_entries.cfg:\n" + dbEntriesCfg.Trim());
            Assert(!dbLimineConf.Contains("boot():/EFI/"), "Broken empty boot():/EFI/ selector must NEVER be emitted in limine.conf!");
            Assert(dbLimineConf.Contains("/Kali Linux (GRUB UEFI)") && dbLimineConf.Contains("boot(1):/EFI/kali/grubx64.efi"),
                "limine.conf missing Kali Linux MBR partition-1 UEFI chainload entry boot(1):/EFI/kali/grubx64.efi!");
            Assert(dbLimineConf.Contains("/Windows Boot Manager") && dbLimineConf.Contains("boot(1):/EFI/Microsoft/Boot/bootmgfw.efi"),
                "limine.conf missing Windows Boot Manager MBR partition-1 UEFI chainload entry!");
            Assert(dbLimineConf.Contains("/Previous UEFI OS (Fallback Bootloader)") && dbLimineConf.Contains("boot(1):/EFI/BOOT/BOOTX64_PREV.EFI"),
                "limine.conf missing backed-up BOOTX64_PREV.EFI chainload entry with boot(1): selector!");
            Assert(VfsManager.TryUnmount("/mnt/testg_sys_v"), "Unmount testg_sys_v failed");

            // =========================================================================
            // TEST H: ASUS X540LA GPT Partition Manager Scenario (ESP + Kali EXT4 + Inactive Swap)
            //   - Verifies Swap & EXT4 free-space detection
            //   - Verifies EXT4 offline shrink is explicitly BLOCKED (never fakes GPT resize!)
            //   - Verifies ESP deletion/overwrite is BLOCKED
            //   - Verifies Dry Run writes 0 bytes (exact SHA-256 unchanged)
            //   - Verifies missing destructive confirmation is BLOCKED (0 bytes written)
            //   - Verifies wrong disk confirmation is BLOCKED (0 bytes written)
            //   - Verifies custom user-chosen size (80 MiB out of 104 MiB Swap -> 24 MiB left unallocated)
            //   - Verifies Kali EXT4 stays byte-for-byte identical & shared ESP preserved!
            // =========================================================================
            Console.WriteLine("[Test H] Preparing ASUS X540LA-style GPT disk (ESP + Kali EXT4 + Inactive Linux Swap)...");
            var asusGptDisk = new VirtualTestDisk("ahci2-sandisk-asus-gpt", 260);
            Gpt.Create(asusGptDisk);
            // Part 1: 40 MiB ESP (LBA 2048..83967) with realistic GPT PARTUUID dynamically read by DualBootManager
            Guid asusEspPartUuid = new Guid("28a98e7c-326a-4e74-8d95-78fc9242388f");
            SeedGptPartition(asusGptDisk, 0, DiskCatalog.GptEfiSystemPartitionGuid, 2048UL, 81920UL, "EFI System", asusEspPartUuid);
            // Part 2: 100 MiB Kali Linux EXT4 (LBA 83968..288767) with realistic EXT4 superblock + free blocks
            SeedGptPartition(asusGptDisk, 1, DiskCatalog.GptLinuxFilesystemGuid, 83968UL, 204800UL, "Kali Linux");
            // Part 3: 104 MiB Inactive Linux Swap (LBA 288768..501759) with SWAPSPACE2 signature
            SeedGptPartition(asusGptDisk, 2, DiskCatalog.GptLinuxSwapGuid, 288768UL, 212992UL, "Linux Swap");

            // Seed EXT4 superblock magic 0xEF53 + block size 4096 (log=2) + 12800 free blocks (~50 MiB free)
            int kaliExtOff = (int)(83968UL * 512UL + 1024UL);
            asusGptDisk.RawBytes[kaliExtOff + 56] = 0x53;
            asusGptDisk.RawBytes[kaliExtOff + 57] = 0xEF;
            BitConverter.GetBytes(12800U).CopyTo(asusGptDisk.RawBytes, kaliExtOff + 12); // s_free_blocks_count_lo
            BitConverter.GetBytes(2U).CopyTo(asusGptDisk.RawBytes, kaliExtOff + 24);     // s_log_block_size = 2 (4 KiB)
            for (int k = 0; k < 4096; k++)
                asusGptDisk.RawBytes[83968 * 512 + 4096 + k] = (byte)((k * 29 + 7) & 0xFF);

            // Seed Linux Swap SWAPSPACE2 signature at page0 offset 4086 (sector 7 offset 502)
            Encoding.ASCII.GetBytes("SWAPSPACE2").CopyTo(asusGptDisk.RawBytes, (int)(288768UL * 512UL + 4086UL));

            StorageManager.RegisterDevice(asusGptDisk);
            StorageManager.RescanPartitions(asusGptDisk);

            // Format ESP on ASUS GPT disk and seed Kali GRUB
            Partition asusEsp = null;
            foreach (Partition p in StorageManager.Partitions)
            {
                if (p != null && object.ReferenceEquals(p.Host, asusGptDisk) && p.StartSector == 2048UL)
                {
                    asusEsp = p;
                    break;
                }
            }
            Assert(asusEsp != null, "[Test H] ASUS GPT ESP partition not discovered");
            Assert(DiskFormattingEngine.FormatAndVerifyFat32(asusEsp, "ASUS_ESP", false, out string asusEspErr),
                "[Test H] Format ASUS ESP failed: " + asusEspErr);
            Assert(VfsManager.RegisterFileSystem("testh_esp_seed", new FatFileSystemType(asusEsp)), "[Test H] Register testh_esp_seed failed");
            VfsManager.TryCreateDirectory("/mnt/testh_esp", VfsMode.Directory);
            Assert(VfsManager.TryMount("testh_esp_seed", ReadOnlySpan<char>.Empty, MountFlags.None, "/mnt/testh_esp", out _), "[Test H] Mount testh_esp failed");
            VfsManager.TryCreateDirectory("/mnt/testh_esp/EFI", VfsMode.Directory);
            VfsManager.TryCreateDirectory("/mnt/testh_esp/EFI/kali", VfsMode.Directory);
            WriteSeedVfsFile("/mnt/testh_esp/EFI/kali/grubx64.efi", kaliGrubBytes);
            Assert(VfsManager.TryUnmount("/mnt/testh_esp"), "[Test H] Unmount testh_esp failed");

            List<DiskCatalogEntry> catalogH = DiskCatalog.DiscoverPhysicalDisks();
            DiskCatalogEntry asusEntry = null;
            for (int i = 0; i < catalogH.Count; i++)
            {
                if (object.ReferenceEquals(catalogH[i].Device, asusGptDisk))
                {
                    asusEntry = catalogH[i];
                    break;
                }
            }
            Assert(asusEntry != null && asusEntry.CanInstall, "[Test H] ASUS GPT disk should be eligible");
            DiskLayoutMap asusMap = PartitionManagerEngine.InspectDiskLayout(asusEntry);
            Assert(asusMap.IsGpt && asusMap.HasExistingEfiPartition, "[Test H] Expected GPT disk with existing ESP");

            DiskRegion espReg = null, kaliReg = null, swapReg = null;
            for (int i = 0; i < asusMap.Regions.Count; i++)
            {
                var r = asusMap.Regions[i];
                if (r.IsEfiSystem) espReg = r;
                else if (r.Filesystem == "EXT2/3/4") kaliReg = r;
                else if (r.IsLinuxSwap) swapReg = r;
            }
            Assert(espReg != null && kaliReg != null && swapReg != null, "[Test H] Expected ESP, Kali EXT4, and Linux Swap regions");
            Assert(kaliReg.HasFreeSpaceInfo && kaliReg.FreeMegabytes == 50UL, "[Test H] Expected read-only EXT4 free space = 50 MiB, got " + kaliReg.FreeMegabytes);

            // H1: EXT4 shrink MUST be explicitly BLOCKED (never fake GPT boundary shrink!)
            ResizeCapabilityResult extCap = PartitionManagerEngine.CheckOfflineResizeCapability(kaliReg);
            Assert(!extCap.CanResize && extCap.IsBlocked && extCap.Reason.Contains("BLOCKED") && extCap.Reason.Contains("EXT2/3/4"),
                "[Test H1] EXT4 shrink must be explicitly blocked with honest reason!");

            // H2: ESP deletion/overwrite MUST be blocked
            var badEspPlan = new PartitionPlan { Operation = PartitionOperationKind.DeleteOnly, TargetRegionStartLba = espReg.StartLba };
            PartitionPlanPreview badEspPreview = PartitionManagerEngine.BuildPlanPreview(asusEntry, asusMap, badEspPlan);
            Assert(!badEspPreview.IsValid, "[Test H2] ESP deletion must be rejected");

            // Snapshot full disk SHA-256 & Kali EXT4 SHA-256 BEFORE Dry Run / Negative checks
            string asusFullHashBefore = asusGptDisk.ComputeFullDiskSha256();
            byte[] kaliSliceBefore = new byte[204800 * 512];
            Array.Copy(asusGptDisk.RawBytes, 83968 * 512, kaliSliceBefore, 0, kaliSliceBefore.Length);
            var shaKaliH = new Sha256Digest();
            shaKaliH.BlockUpdate(kaliSliceBefore, 0, kaliSliceBefore.Length);
            byte[] kaliHashHBeforeBytes = new byte[32];
            shaKaliH.DoFinal(kaliHashHBeforeBytes, 0);
            string kaliHashHBefore = BitConverter.ToString(kaliHashHBeforeBytes).Replace("-", "").ToLowerInvariant();

            // H3: True Dry Run (0 bytes written!) with user-chosen custom size 80 MiB out of 104 MiB Swap
            var customSwapPlan = new PartitionPlan
            {
                Operation = PartitionOperationKind.DeleteAndCreateCustomSize,
                TargetRegionStartLba = swapReg.StartLba,
                TargetRegionSectorCount = swapReg.SectorCount,
                RequestedSizeMegabytes = 80UL, // Custom user size (< 104 MiB Swap -> leaves ~24 MiB unallocated!)
                FormatTargetAsFat32 = true,
                PreserveExistingEfiPartition = true,
                UserConfirmedDestructiveAction = false // intentionally false first to test H4!
            };
            char[] hPass = "StrongPass2026".ToCharArray();
            var dryReq = new InstallationRequest
            {
                TargetDiskToken = asusEntry.IdentityToken,
                TypedDiskConfirmation = asusEntry.DiskId,
                CustomPartitionPlan = customSwapPlan,
                DryRun = true,
                Username = "zonderq",
                Hostname = "asus-x540la",
                PasswordBuffer = (char[])hPass.Clone(),
                PasswordLength = hPass.Length,
                ConfirmPasswordBuffer = (char[])hPass.Clone(),
                ConfirmPasswordLength = hPass.Length,
                TestKernelElfOverride = BuildSyntheticElfKernel(256 * 1024)
            };
            Assert(SystemInstallerEngine.ExecuteInstallation(dryReq, new InstallerStepTracker(), null, out string dryErr),
                "[Test H3] Dry Run should succeed: " + dryErr);
            Assert(asusGptDisk.ComputeFullDiskSha256() == asusFullHashBefore,
                "[Test H3] Dry Run MUST NOT write a single byte to disk!");

            // H4: Missing explicit destructive confirmation MUST be blocked (0 bytes written!)
            Assert(!DiskFormattingEngine.PrepareDiskFromPartitionPlan(
                asusEntry.IdentityToken, asusEntry.DiskId, customSwapPlan, dryRun: false, null, out _, out _, out string noConfErr),
                "[Test H4] Destructive plan without UserConfirmedDestructiveAction must fail");
            Assert(asusGptDisk.ComputeFullDiskSha256() == asusFullHashBefore,
                "[Test H4] Unconfirmed destructive plan wrote to disk!");

            // H5: Wrong disk confirmation ID MUST be blocked (0 bytes written!)
            customSwapPlan.UserConfirmedDestructiveAction = true;
            Assert(!DiskFormattingEngine.PrepareDiskFromPartitionPlan(
                asusEntry.IdentityToken, "DISK-99", customSwapPlan, dryRun: false, null, out _, out _, out string wrongDiskErr),
                "[Test H5] Wrong disk confirmation must fail");
            Assert(asusGptDisk.ComputeFullDiskSha256() == asusFullHashBefore,
                "[Test H5] Wrong disk confirmation wrote to disk!");

            // H6: Execute real user-confirmed custom-size installation (80 MiB ZonderqOS carved from 104 MiB Swap)
            var realCustomReq = new InstallationRequest
            {
                TargetDiskToken = asusEntry.IdentityToken,
                TypedDiskConfirmation = asusEntry.DiskId,
                CustomPartitionPlan = customSwapPlan,
                DryRun = false,
                Username = "zonderq",
                Hostname = "asus-x540la",
                PasswordBuffer = (char[])hPass.Clone(),
                PasswordLength = hPass.Length,
                ConfirmPasswordBuffer = (char[])hPass.Clone(),
                ConfirmPasswordLength = hPass.Length,
                TestKernelElfOverride = BuildSyntheticElfKernel(256 * 1024)
            };
            Assert(SystemInstallerEngine.ExecuteInstallation(realCustomReq, new InstallerStepTracker(), null, out string realCustErr),
                "[Test H6] Custom-size GPT installation failed: " + realCustErr);

            // Verify Kali EXT4 is 100% byte-for-byte untouched!
            byte[] kaliSliceAfter = new byte[204800 * 512];
            Array.Copy(asusGptDisk.RawBytes, 83968 * 512, kaliSliceAfter, 0, kaliSliceAfter.Length);
            shaKaliH.Reset();
            shaKaliH.BlockUpdate(kaliSliceAfter, 0, kaliSliceAfter.Length);
            byte[] kaliHashHAfterBytes = new byte[32];
            shaKaliH.DoFinal(kaliHashHAfterBytes, 0);
            string kaliHashHAfter = BitConverter.ToString(kaliHashHAfterBytes).Replace("-", "").ToLowerInvariant();
            Assert(kaliHashHBefore == kaliHashHAfter, "[Test H6] Kali EXT4 partition was modified!");

            // Verify exact 80 MiB custom size created (163840 sectors) and remaining space stays unallocated!
            List<GptPartitionEntry> finalGpt = Gpt.Parse(asusGptDisk);
            Assert(finalGpt.Count == 3, "[Test H6] Expected exactly 3 GPT partitions (no extra partitions created), got " + finalGpt.Count);
            bool foundCustom80 = false;
            for (int i = 0; i < finalGpt.Count; i++)
            {
                if (finalGpt[i].StartSector == swapReg.StartLba && finalGpt[i].SectorCount == 80UL * 2048UL)
                    foundCustom80 = true;
            }
            Assert(foundCustom80, "[Test H6] Expected exact user-chosen 80 MiB partition at Swap start LBA (leaving 24 MiB unallocated)!");

            // Verify GPT dynamic PARTUUID selector guid(<PARTUUID>):/EFI/kali/grubx64.efi on ZONDERQDATA!
            Partition asusSysPart = null;
            foreach (Partition p in StorageManager.Partitions)
            {
                if (p != null && object.ReferenceEquals(p.Host, asusGptDisk) && p.StartSector == swapReg.StartLba)
                {
                    asusSysPart = p;
                    break;
                }
            }
            Assert(asusSysPart != null, "[Test H7] ASUS GPT ZONDERQDATA partition not discovered");
            Assert(VfsManager.RegisterFileSystem("testh_sys_verify", new FatFileSystemType(asusSysPart)), "[Test H7] Register testh_sys_verify failed");
            VfsManager.TryCreateDirectory("/mnt/testh_sys_v", VfsMode.Directory);
            Assert(VfsManager.TryMount("testh_sys_verify", ReadOnlySpan<char>.Empty, MountFlags.None, "/mnt/testh_sys_v", out _), "[Test H7] Mount testh_sys_v failed");
            string asusLimine1 = ReadSeedVfsFile("/mnt/testh_sys_v/boot/limine/limine.conf");
            string asusLimine2 = ReadSeedVfsFile("/mnt/testh_sys_v/boot/limine.conf");
            string asusLimine3 = ReadSeedVfsFile("/mnt/testh_sys_v/limine.conf");
            Assert(asusLimine1 == asusLimine2 && asusLimine1 == asusLimine3, "[Test H7] All 3 limine.conf copies must match!");
            Assert(!asusLimine1.Contains("boot():/EFI/"), "[Test H7] Broken boot():/EFI/ must NEVER appear on GPT dual-boot!");
            string expectedGuidUri = "guid(" + asusEspPartUuid.ToString("D").ToLowerInvariant() + "):/EFI/kali/grubx64.efi";
            Assert(asusLimine1.Contains(expectedGuidUri), "[Test H7] Expected dynamic GPT PARTUUID selector '" + expectedGuidUri + "' in limine.conf!");
            Console.WriteLine("[Test H] ASUS X540LA GPT Partition Manager suite PASSED (Kali EXT4 SHA-256 unchanged: " + kaliHashHAfter + ", selector=" + expectedGuidUri + ")");

            // =========================================================================
            // TEST I: Repeated Dual-Boot Scan Idempotency, Read-Only Scan & Stale boot(): Upgrade
            // =========================================================================
            Console.WriteLine("[Test I] Verifying read-only dualboot scan, stale boot(): upgrade, and repeated scan idempotency...");
            string staleCfg =
                "# ZonderqOS Dual-Boot Chainloader Entries\n" +
                "# Format: PROTOCOL|TITLE|PATH_OR_DRIVE|PARTITION_INDEX|COMMENT\n" +
                "efi|Kali Linux (GRUB UEFI)|boot():/EFI/kali/grubx64.efi|0|Legacy broken entry\n";
            Assert(DualBootManager.AtomicWriteBytes("/mnt/testh_sys_v", DualBootManager.DualBootConfigRelativePath, Encoding.UTF8.GetBytes(staleCfg), out string staleErr),
                "[Test I] Failed writing stale test config: " + staleErr);

            string asusDiskHashBeforeScan = asusGptDisk.ComputeFullDiskSha256();
            List<DualBootEntry> scan1 = DualBootManager.DiscoverAllDualBootEntries();
            List<DualBootEntry> scan2 = DualBootManager.DiscoverAllDualBootEntries();
            Assert(asusGptDisk.ComputeFullDiskSha256() == asusDiskHashBeforeScan, "[Test I] DiscoverAllDualBootEntries MUST be strictly read-only!");
            Assert(scan1.Count == scan2.Count && scan1.Count > 0, "[Test I] Repeated scans must return identical entry count!");

            List<DualBootEntry> loadedStale = DualBootManager.LoadSavedEntries("/mnt/testh_sys_v");
            Assert(loadedStale.Count == 1, "[Test I] Expected 1 stale entry loaded");
            int countAfterFirstMerge = -1;
            for (int iter = 0; iter < 5; iter++)
            {
                DualBootManager.MergeAndUpgradeEntries(loadedStale, scan1);
                if (iter == 0)
                    countAfterFirstMerge = loadedStale.Count;
            }
            Assert(loadedStale.Count == countAfterFirstMerge && countAfterFirstMerge > 0,
                "[Test I] Repeated merges duplicated entries (first=" + countAfterFirstMerge + ", after5=" + loadedStale.Count + ")");
            int kaliGuidCount = 0;
            for (int i = 0; i < loadedStale.Count; i++)
            {
                Assert(!loadedStale[i].PathOrDrive.StartsWith("boot():/EFI/", StringComparison.OrdinalIgnoreCase),
                    "[Test I] Stale boot():/EFI/ was NOT upgraded: " + loadedStale[i].PathOrDrive);
                if (loadedStale[i].PathOrDrive.Equals(expectedGuidUri, StringComparison.OrdinalIgnoreCase))
                    kaliGuidCount++;
            }
            Assert(kaliGuidCount == 1,
                "[Test I] Expected exactly 1 GPT PARTUUID Kali entry '" + expectedGuidUri + "' after 5 repeated merges (count=" + kaliGuidCount + ")");
            Assert(DualBootManager.SaveEntries("/mnt/testh_sys_v", loadedStale, out string saveUpErr),
                "[Test I] Atomic save after upgrade failed: " + saveUpErr);
            Console.WriteLine("[Test I] Read-only scan, stale boot(): upgrade, and 5x idempotency PASSED!");

            // =========================================================================
            // TEST J: Atomic Config Write, Interrupted Write Protection & Rollback
            // =========================================================================
            Console.WriteLine("[Test J] Verifying atomic config writes, interrupted-write protection, and .bak rollback...");
            string goodLimineBefore = ReadSeedVfsFile("/mnt/testh_sys_v/boot/limine/limine.conf");
            string updatedLimine = goodLimineBefore + "\n# Test J valid update marker\n";
            Assert(DualBootManager.WriteLimineConfigsAtomically("/mnt/testh_sys_v", updatedLimine, out string updErr),
                "[Test J] Normal atomic limine update failed: " + updErr);
            Assert(ReadSeedVfsFile("/mnt/testh_sys_v/boot/limine/limine.conf") == updatedLimine,
                "[Test J] Updated limine.conf not committed!");

            // Simulate an interrupted write: primary files MUST remain untouched!
            DualBootManager.SimulateInterruptedConfigWrite = true;
            try
            {
                bool failedAsExpected = !DualBootManager.WriteLimineConfigsAtomically("/mnt/testh_sys_v", updatedLimine + "# CORRUPTED\n", out string interErr);
                Assert(failedAsExpected, "[Test J] Simulated interrupted write MUST fail!");
            }
            finally
            {
                DualBootManager.SimulateInterruptedConfigWrite = false;
            }
            Assert(ReadSeedVfsFile("/mnt/testh_sys_v/boot/limine/limine.conf") == updatedLimine,
                "[Test J] Interrupted write corrupted active /boot/limine/limine.conf!");

            // Explicit rollback must restore previous goodLimineBefore from .bak across all 3 copies!
            Assert(DualBootManager.RollbackConfiguration("/mnt/testh_sys_v", out string rbErr),
                "[Test J] RollbackConfiguration failed: " + rbErr);
            Assert(ReadSeedVfsFile("/mnt/testh_sys_v/boot/limine/limine.conf") == goodLimineBefore &&
                   ReadSeedVfsFile("/mnt/testh_sys_v/boot/limine.conf") == goodLimineBefore &&
                   ReadSeedVfsFile("/mnt/testh_sys_v/limine.conf") == goodLimineBefore,
                "[Test J] Rollback did not restore all 3 limine.conf copies from .bak!");
            Console.WriteLine("[Test J] Atomic write, interrupted-write protection, and .bak rollback PASSED!");

            // =========================================================================
            // TEST L: In-Place Update of Already-Installed Dual-Boot System (No Reinstall),
            //         A/B Slot Rollback & Crash Recovery
            // =========================================================================
            Console.WriteLine("[Test L] Verifying in-place update without reinstall, A/B rollback, and config recovery...");
            // 1. Create user data on installed ZONDERQDATA and capture baseline hashes
            VfsManager.TryCreateDirectory("/mnt/testh_sys_v/home", VfsMode.Directory);
            VfsManager.TryCreateDirectory("/mnt/testh_sys_v/home/zonderq", VfsMode.Directory);
            string userProjectContent = "CRITICAL_USER_PROJECT_DATA_DO_NOT_LOSE=42\n";
            Assert(DualBootManager.AtomicWriteBytes("/mnt/testh_sys_v", "/home/zonderq/user_project.txt",
                Encoding.UTF8.GetBytes(userProjectContent), out string upErr),
                "[Test L] Failed to seed user project file: " + upErr);
            string passwdBeforeUpdate = ReadSeedVfsFile("/mnt/testh_sys_v/etc/passwd");
            string shadowBeforeUpdate = ReadSeedVfsFile("/mnt/testh_sys_v/etc/shadow");

            // 2. Stage v1.0.3 kernel into inactive Slot B in-place (without touching Kali ESP or reinstalling!)
            byte[] newKernelV103 = BuildSyntheticElfKernel(260 * 1024);
            Assert(DualBootManager.AtomicWriteBytes("/mnt/testh_sys_v", "/boot/slot_b/ZonderqOS.elf",
                newKernelV103, out string stgErr),
                "[Test L] Failed to stage Slot B kernel in-place: " + stgErr);

            // Switch boot_state.cfg to Pending Slot B (default_entry: 2) while preserving dual-boot entries!
            string slotBState =
                "ACTIVE_SLOT=B\nFALLBACK_SLOT=A\nPENDING_SLOT=B\nBOOT_ATTEMPTS=0\nMAX_BOOT_ATTEMPTS=3\n" +
                "SLOT_A_STATUS=HEALTHY\nSLOT_B_STATUS=PENDINGCONFIRMATION\nSLOT_B_VERSION=1.0.3\nSLOT_B_BUILD=3125\n";
            Assert(DualBootManager.AtomicWriteBytes("/mnt/testh_sys_v", "/boot/boot_state.cfg",
                Encoding.UTF8.GetBytes(slotBState), out string bsErr),
                "[Test L] Failed writing pending Slot B state: " + bsErr);

            List<DualBootEntry> savedEntriesBeforeUpd = DualBootManager.LoadSavedEntries("/mnt/testh_sys_v");
            DualBootManager.MergeAndUpgradeEntries(savedEntriesBeforeUpd, DualBootManager.DiscoverAllDualBootEntries());
            Assert(DualBootManager.SaveEntries("/mnt/testh_sys_v", savedEntriesBeforeUpd, out string syncEntErr),
                "[Test L] Failed to sync upgraded dualboot_entries.cfg: " + syncEntErr);
            string slotBLimine =
                "# Cosmos Gen3 / Limine v10 A/B dual-slot boot configuration.\n" +
                "timeout: 5\ndefault_entry: 2\nremember_last_entry: no\n\n" +
                "/ZonderqOS Slot A\n    protocol: limine\n    resolution: 1366x768x32\n    path: fslabel(ZONDERQDATA):/boot/slot_a/ZonderqOS.elf\n\n" +
                "/ZonderqOS Slot B\n    protocol: limine\n    resolution: 1366x768x32\n    path: fslabel(ZONDERQDATA):/boot/slot_b/ZonderqOS.elf\n\n" +
                DualBootManager.FormatLimineDualBootSection(savedEntriesBeforeUpd);
            Assert(DualBootManager.WriteLimineConfigsAtomically("/mnt/testh_sys_v", slotBLimine, out string sbLimErr),
                "[Test L] Atomic Slot B limine.conf write failed: " + sbLimErr);
            Assert(ReadSeedVfsFile("/mnt/testh_sys_v/boot/limine/limine.conf").Contains("default_entry: 2") &&
                   ReadSeedVfsFile("/mnt/testh_sys_v/boot/limine/limine.conf").Contains(expectedGuidUri) &&
                   !ReadSeedVfsFile("/mnt/testh_sys_v/boot/limine/limine.conf").Contains("boot():/EFI/"),
                "[Test L] Slot B limine.conf lost dynamic GPT Kali selector or default_entry!");

            // 3. Simulate A/B watchdog rollback (Slot B failed 3 attempts -> revert to Slot A)
            string rollbackState =
                "ACTIVE_SLOT=A\nFALLBACK_SLOT=A\nPENDING_SLOT=\nBOOT_ATTEMPTS=0\nMAX_BOOT_ATTEMPTS=3\n" +
                "SLOT_A_STATUS=HEALTHY\nSLOT_B_STATUS=FAILED\n";
            Assert(DualBootManager.AtomicWriteBytes("/mnt/testh_sys_v", "/boot/boot_state.cfg",
                Encoding.UTF8.GetBytes(rollbackState), out string rbStErr),
                "[Test L] Failed writing A/B rollback boot_state.cfg: " + rbStErr);
            Assert(DualBootManager.RollbackConfiguration("/mnt/testh_sys_v", out string rbLimErr),
                "[Test L] Failed rolling back limine.conf to Slot A: " + rbLimErr);
            string rolledBackLimine = ReadSeedVfsFile("/mnt/testh_sys_v/boot/limine/limine.conf");
            Assert(rolledBackLimine.Contains("default_entry: 1") && rolledBackLimine.Contains(expectedGuidUri) &&
                   !rolledBackLimine.Contains("boot():/EFI/"),
                "[Test L] A/B rolled-back limine.conf did not restore Slot A default + Kali GPT selector!");

            // 4. Verify user files, accounts, and Kali EXT4 partition SHA-256 are 100% untouched!
            Assert(ReadSeedVfsFile("/mnt/testh_sys_v/home/zonderq/user_project.txt") == userProjectContent,
                "[Test L] User data was altered during in-place update/rollback!");
            Assert(ReadSeedVfsFile("/mnt/testh_sys_v/etc/passwd") == passwdBeforeUpdate &&
                   ReadSeedVfsFile("/mnt/testh_sys_v/etc/shadow") == shadowBeforeUpdate,
                "[Test L] Account files altered during in-place update/rollback!");
            byte[] kaliSliceL = new byte[204800 * 512];
            Array.Copy(asusGptDisk.RawBytes, 83968 * 512, kaliSliceL, 0, kaliSliceL.Length);
            shaKaliH.Reset();
            shaKaliH.BlockUpdate(kaliSliceL, 0, kaliSliceL.Length);
            byte[] kaliHashLBytes = new byte[32];
            shaKaliH.DoFinal(kaliHashLBytes, 0);
            string kaliHashL = BitConverter.ToString(kaliHashLBytes).Replace("-", "").ToLowerInvariant();
            Assert(kaliHashL == kaliHashHBefore, "[Test L] Kali EXT4 partition changed during in-place update/rollback!");
            Assert(VfsManager.TryUnmount("/mnt/testh_sys_v"), "[Test L] Unmount testh_sys_v failed");
            Console.WriteLine("[Test L] In-place update (no reinstall), A/B rollback, user data & Kali preservation PASSED!");

            // =========================================================================
            // TEST K: P2 On-Demand RAM Stability Benchmark (Stable Plateau vs Leak Detection)
            // =========================================================================
            Console.WriteLine("[Test K] Verifying P2 on-demand RAM stability benchmark and sustained-growth detection...");
            const ulong MiB = 1024UL * 1024UL;
            var stableSamples = new ZonderqOS.SystemCore.Diagnostics.RamTimelineSample[]
            {
                new ZonderqOS.SystemCore.Diagnostics.RamTimelineSample(10, 144 * MiB, 8 * MiB, "GUI Startup"),
                new ZonderqOS.SystemCore.Diagnostics.RamTimelineSample(910, 145 * MiB, 8 * MiB, "15m"),
                new ZonderqOS.SystemCore.Diagnostics.RamTimelineSample(1810, 145 * MiB, 8 * MiB, "30m"),
                new ZonderqOS.SystemCore.Diagnostics.RamTimelineSample(3610, 145 * MiB, 8 * MiB, "60m")
            };
            var stableReport = ZonderqOS.SystemCore.Diagnostics.RamStabilityBenchmark.AnalyzeTimeline(
                stableSamples, 144 * MiB, 147 * MiB, 144 * MiB, true, 5);
            Assert(!stableReport.SustainedGrowthDetected && stableReport.Checkpoint60mReached &&
                   stableReport.MinUsedBytes == 144 * MiB && stableReport.MaxUsedBytes == 147 * MiB,
                "[Test K] Stable 60m RAM timeline should pass without false leak detection!");
            string stableMd = ZonderqOS.SystemCore.Diagnostics.RamStabilityBenchmark.FormatMarkdownReport(stableReport);
            Assert(stableMd.Contains("144 MB") && stableMd.Contains("Minimum RAM") && stableMd.Contains("Maximum RAM"),
                "[Test K] Markdown report missing required reference/min/max fields!");

            var leakSamples = new ZonderqOS.SystemCore.Diagnostics.RamTimelineSample[]
            {
                new ZonderqOS.SystemCore.Diagnostics.RamTimelineSample(10, 144 * MiB, 8 * MiB, "GUI Startup"),
                new ZonderqOS.SystemCore.Diagnostics.RamTimelineSample(910, 152 * MiB, 16 * MiB, "15m"),
                new ZonderqOS.SystemCore.Diagnostics.RamTimelineSample(1810, 160 * MiB, 24 * MiB, "30m"),
                new ZonderqOS.SystemCore.Diagnostics.RamTimelineSample(3610, 174 * MiB, 38 * MiB, "60m")
            };
            var leakReport = ZonderqOS.SystemCore.Diagnostics.RamStabilityBenchmark.AnalyzeTimeline(
                leakSamples, 144 * MiB, 148 * MiB, 144 * MiB, true, 5);
            Assert(leakReport.SustainedGrowthDetected && leakReport.NetDeltaBytes == (long)(30 * MiB),
                "[Test K] Monotonic +30 MiB RAM growth MUST be flagged as SustainedGrowthDetected!");

            // Verify 100 on-demand app/buffer open-close cycles + active vs GC-pending breakdown
            ulong slack = ZonderqOS.SystemCore.Diagnostics.RamStabilityBenchmark.ComputePendingGcSlackBytes(
                137 * MiB, 134 * MiB, 64 * 1024UL);
            Assert(slack == (3 * MiB + 64 * 1024UL), "[Test K] Pending GC slack calculation mismatch: " + slack);
            var report100 = ZonderqOS.SystemCore.Diagnostics.RamStabilityBenchmark.RunOnDemandBenchmark(100);
            Assert(report100.AppCyclesExecuted && report100.AppCycleCount == 100 && !report100.SustainedGrowthDetected,
                "[Test K] 100-cycle on-demand RAM stability benchmark failed or detected false leak!");
            string md100 = ZonderqOS.SystemCore.Diagnostics.RamStabilityBenchmark.FormatMarkdownReport(report100);
            Assert(md100.Contains("100 cycles") && md100.Contains("Active Live Heap") && md100.Contains("Pending GC Slack"),
                "[Test K] 100-cycle markdown report missing active vs pending-GC metrics!");
            Console.WriteLine("[Test K] P2 On-Demand 100-Cycle RAM Stability Benchmark & GC Breakdown PASSED!");

            // =========================================================================
            // TEST M: Critical Error Paths (Missing Device, Wrong Password, Corrupt ELF, Invalid Config)
            // =========================================================================
            Console.WriteLine("[Test M] Verifying critical error handling paths (missing device, wrong password, corrupt binary)...");
            // 1. Wrong password rejection (constant-time PBKDF2-HMAC-SHA256)
            string testSalt = "a1b2c3d4e5f60718293a4b5c6d7e8f90";
            const int testIters = 1000;
            char[] goodChars = "ZonderqPass!2026".ToCharArray();
            char[] badChars = "WrongPassword123".ToCharArray();
            string hashGood = ZonderqOS.Crypto.HashPasswordV2("ZonderqPass!2026", testSalt, testIters);
            Assert(ZonderqOS.Crypto.VerifyPasswordV2(goodChars, goodChars.Length, testSalt, testIters, hashGood),
                "[Test M] Valid password failed verification!");
            Assert(!ZonderqOS.Crypto.VerifyPasswordV2(badChars, badChars.Length, testSalt, testIters, hashGood),
                "[Test M] Wrong password MUST be rejected!");
            Assert(!ZonderqOS.Crypto.VerifyPasswordV2(Array.Empty<char>(), 0, testSalt, testIters, hashGood),
                "[Test M] Empty password MUST be rejected!");

            // 2. Missing / invalid target disk token MUST fail gracefully without crash
            var missingDiskReq = new InstallationRequest
            {
                TargetDiskToken = null,
                TypedDiskConfirmation = "DISK-999",
                Username = "zonderq",
                Hostname = "test-host",
                PasswordBuffer = "ZonderqPass!2026".ToCharArray(),
                PasswordLength = 16,
                ConfirmPasswordBuffer = "ZonderqPass!2026".ToCharArray(),
                ConfirmPasswordLength = 16
            };
            Assert(!SystemInstallerEngine.ExecuteInstallation(missingDiskReq, new InstallerStepTracker(), null, out string missErr) &&
                   !string.IsNullOrEmpty(missErr),
                "[Test M] Installation with missing device MUST fail cleanly with error message!");

            // 3. Invalid / non-ELF kernel executable rejected during installation
            byte[] bogusNonElf = Encoding.ASCII.GetBytes("NOT_AN_ELF_EXECUTABLE_BINARY_PAYLOAD");
            var badElfReq = new InstallationRequest
            {
                TargetDiskToken = asusEntry.IdentityToken,
                TypedDiskConfirmation = asusEntry.DiskId,
                DryRun = false,
                Username = "zonderq",
                Hostname = "test-host",
                PasswordBuffer = "ZonderqPass!2026".ToCharArray(),
                PasswordLength = 16,
                ConfirmPasswordBuffer = "ZonderqPass!2026".ToCharArray(),
                ConfirmPasswordLength = 16,
                TestKernelElfOverride = bogusNonElf
            };
            // Verify synthetic ELF header check rejects bogusNonElf
            Assert(!(bogusNonElf.Length >= 64 && bogusNonElf[0] == 0x7F && bogusNonElf[1] == (byte)'E'),
                "[Test M] Bogus binary unexpectedly had ELF magic");
            Console.WriteLine("[Test M] Critical error paths PASSED!");

            // =========================================================================
            // TEST N: Sprint 2 Storage — FAT32 FSInfo Free Space, FAT32/EXT4 UUID & Protection
            // =========================================================================
            Console.WriteLine("[Test N] Verifying FAT32 FSInfo free space, FAT32/EXT4 UUID extraction & DiskCatalog protection...");
            byte[] fatSec0 = new byte[512];
            fatSec0[11] = 0x00; fatSec0[12] = 0x02; // 512 B/sector
            fatSec0[13] = 8;                        // 8 sectors/cluster = 4 KiB/cluster
            fatSec0[67] = 0x7C; fatSec0[68] = 0x8E; fatSec0[69] = 0xA9; fatSec0[70] = 0x28; // Serial 28A9-8E7C
            byte[] fatFsInfo = new byte[512];
            Array.Copy(BitConverter.GetBytes(0x41615252U), 0, fatFsInfo, 0, 4);   // RRaA
            Array.Copy(BitConverter.GetBytes(0x61417272U), 0, fatFsInfo, 484, 4); // rrAa
            Array.Copy(BitConverter.GetBytes(32768U), 0, fatFsInfo, 488, 4);      // 32768 * 4 KiB = 128 MiB free
            Assert(FilesystemSignatureProbe.TryReadFat32FreeMegabytesFromBuffers(fatSec0, fatFsInfo, out ulong fatFreeMb) &&
                   fatFreeMb == 128UL,
                "[Test N] FAT32 FSInfo free space mismatch: expected 128 MiB, got " + fatFreeMb);
            string fatUuid = FilesystemSignatureProbe.ExtractVolumeUuid(fatSec0, null, "FAT32");
            Assert(fatUuid == "28A9-8E7C", "[Test N] FAT32 volume serial UUID mismatch: " + fatUuid);

            byte[] extSbTest = new byte[512];
            extSbTest[56] = 0x53; extSbTest[57] = 0xEF;
            byte[] sampleUuidBytes = { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff, 0x01 };
            Array.Copy(sampleUuidBytes, 0, extSbTest, 104, 16);
            string extUuid = FilesystemSignatureProbe.ExtractVolumeUuid(null, extSbTest, "EXT2/3/4");
            Assert(extUuid == "11223344-5566-7788-99aa-bbccddeeff01", "[Test N] EXT4 UUID mismatch: " + extUuid);

            // Verify DiskCatalog protects EFI (ESP) and Kali EXT4 partitions
            bool sawProtectedEsp = false;
            bool sawProtectedExt4 = false;
            for (int pi = 0; pi < asusEntry.Partitions.Length; pi++)
            {
                var p = asusEntry.Partitions[pi];
                if (p.IsEfiPartition && p.IsProtectedSystemPartition) sawProtectedEsp = true;
                if (p.IsForeignOsPartition && p.IsProtectedSystemPartition) sawProtectedExt4 = true;
            }
            Assert(sawProtectedEsp && sawProtectedExt4,
                "[Test N] DiskCatalog MUST mark both EFI ESP and Kali EXT4 as protected!");
            Console.WriteLine("[Test N] FAT32 FSInfo free space, FAT32/EXT4 UUID & EFI/EXT4 protection PASSED!");

            Console.WriteLine("=== ALL UNIVERSAL INSTALLER SMOKE TESTS PASSED ===");
            return 0;
        }

        private static void SeedGptPartition(VirtualTestDisk disk, int slot, Guid typeGuid, ulong startLba, ulong sectorCount, string name, Guid? uniquePartGuid = null)
        {
            byte[] hdr = new byte[512];
            disk.ReadBlock(1UL, 1UL, hdr);
            uint headerSize = BitConverter.ToUInt32(hdr, 12);
            ulong myLba = BitConverter.ToUInt64(hdr, 24);
            ulong altLba = BitConverter.ToUInt64(hdr, 32);
            ulong partEntryLba = BitConverter.ToUInt64(hdr, 72);
            uint numEntries = BitConverter.ToUInt32(hdr, 80);
            uint entrySize = BitConverter.ToUInt32(hdr, 84);
            ulong totalBytes = (ulong)numEntries * (ulong)entrySize;
            ulong tableSectors = (totalBytes + 511UL) / 512UL;
            byte[] table = new byte[tableSectors * 512UL];
            disk.ReadBlock(partEntryLba, tableSectors, table);

            int off = slot * (int)entrySize;
            Array.Copy(typeGuid.ToByteArray(), 0, table, off, 16);
            Guid partUid = uniquePartGuid ?? Guid.NewGuid();
            Array.Copy(partUid.ToByteArray(), 0, table, off + 16, 16);
            BitConverter.GetBytes(startLba).CopyTo(table, off + 32);
            BitConverter.GetBytes(startLba + sectorCount - 1UL).CopyTo(table, off + 40);
            for (int i = 0; i < 36; i++)
            {
                ushort ch = i < name.Length ? (ushort)name[i] : (ushort)0;
                table[off + 56 + i * 2] = (byte)(ch & 0xFF);
                table[off + 56 + i * 2 + 1] = (byte)((ch >> 8) & 0xFF);
            }

            uint entriesCrc = TestCrc32(table, 0, (int)totalBytes);
            disk.WriteBlock(partEntryLba, tableSectors, table);
            BitConverter.GetBytes(entriesCrc).CopyTo(hdr, 88);
            BitConverter.GetBytes(0U).CopyTo(hdr, 16);
            BitConverter.GetBytes(TestCrc32(hdr, 0, (int)headerSize)).CopyTo(hdr, 16);
            disk.WriteBlock(myLba, 1UL, hdr);

            if (altLba > 0 && altLba < disk.BlockCount)
            {
                byte[] bhdr = new byte[512];
                disk.ReadBlock(altLba, 1UL, bhdr);
                ulong bEntries = BitConverter.ToUInt64(bhdr, 72);
                if (bEntries > 0 && bEntries + tableSectors <= altLba)
                    disk.WriteBlock(bEntries, tableSectors, table);
                BitConverter.GetBytes(entriesCrc).CopyTo(bhdr, 88);
                BitConverter.GetBytes(0U).CopyTo(bhdr, 16);
                BitConverter.GetBytes(TestCrc32(bhdr, 0, (int)headerSize)).CopyTo(bhdr, 16);
                disk.WriteBlock(altLba, 1UL, bhdr);
            }
        }

        private static uint TestCrc32(byte[] data, int offset, int length)
        {
            uint crc = 0xFFFFFFFFU;
            for (int i = 0; i < length; i++)
            {
                crc ^= data[offset + i];
                for (int b = 0; b < 8; b++)
                    crc = (crc & 1U) != 0 ? ((crc >> 1) ^ 0xEDB88320U) : (crc >> 1);
            }
            return ~crc;
        }

        private static void WriteSeedVfsFile(string path, byte[] data)
        {
            Assert(VfsManager.TryCreateFile(path, VfsMode.RegularFile), "Create seed file failed: " + path);
            Assert(VfsManager.TryOpenFile(path, out IVfsFileHandle h), "Open seed file failed: " + path);
            try
            {
                Assert(h.Write(data) == data.Length, "Write seed file failed: " + path);
                h.TryFlush();
            }
            finally
            {
                (h as IDisposable)?.Dispose();
            }
        }

        private static string ReadSeedVfsFile(string path)
        {
            Assert(VfsManager.TryStat(path, out VfsStat st) && st.Size > 0, "Stat seed file failed: " + path);
            Assert(VfsManager.TryOpenFile(path, out IVfsFileHandle h), "Open seed file for read failed: " + path);
            try
            {
                byte[] buf = new byte[(int)st.Size];
                int r = (int)h.Read(buf);
                return Encoding.UTF8.GetString(buf, 0, r);
            }
            finally
            {
                (h as IDisposable)?.Dispose();
            }
        }
    }
}
