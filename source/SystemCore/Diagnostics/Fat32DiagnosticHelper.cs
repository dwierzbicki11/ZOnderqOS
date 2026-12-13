using System;
using System.IO;

namespace ZonderqOS.SystemCore.Diagnostics
{
    public static class Fat32DiagnosticHelper
    {
        private const string DiagDirName = "diag_sysbench_tmp";
        private const string DiagFileName = "sysbench_4k.bin";

        public static bool TryFindZonderqDataRoot(out string rootPath)
        {
            // Disk.Initialize() binds the only DataVolumePolicy-approved FAT32
            // ZONDERQDATA partition to "/". The mount is the authority;
            // boot_state.cfg may be absent/recovered and is not a disk identity.
            // RAM-root and unknown host disks are never approved here.
            rootPath = null;
            if (!global::ZonderqOS.Disk.IsVerifiedPersistentDataRootMounted)
                return false;

            rootPath = "/";
            return true;
        }

        public static (bool ok, string reason, string metrics) RunIsolatedFat32Test(string rootPath)
        {
            if (rootPath != "/" ||
                !global::ZonderqOS.Disk.IsVerifiedPersistentDataRootMounted)
                return (false, "No verified ZONDERQDATA mount at /", "root_unverified");

            string diagDir = Path.Combine(rootPath, DiagDirName);
            string testFile = Path.Combine(diagDir, DiagFileName);
            const int size = 4096;
            byte[] writeBuf = new byte[size];
            uint expectedSum = 0;
            for (int i = 0; i < size; i++)
            {
                byte b = (byte)((i * 31 + 7) & 0xFF);
                writeBuf[i] = b;
                expectedSum += b;
            }

            bool directoryCreated = false;
            bool fileCreated = false;
            try
            {
                // A previous run's files or unknown user data must never be overwritten.
                if (Directory.Exists(diagDir) || File.Exists(diagDir))
                    return (false, "Diagnostic directory already exists: refusing to overwrite", "existing_diag_path");
                Directory.CreateDirectory(diagDir);
                directoryCreated = true;

                using (var fs = new FileStream(testFile, FileMode.CreateNew, FileAccess.Write))
                {
                    fileCreated = true;
                    fs.Write(writeBuf, 0, size);
                    fs.Flush();
                }

                byte[] readBuf = new byte[size];
                int totalRead = 0;
                using (var fs = new FileStream(testFile, FileMode.Open, FileAccess.Read))
                {
                    while (totalRead < size)
                    {
                        int n = fs.Read(readBuf, totalRead, size - totalRead);
                        if (n <= 0) break;
                        totalRead += n;
                    }
                }

                if (totalRead != size)
                    return (false, $"Read {totalRead}/{size} B", $"bytes={totalRead}");

                uint actualSum = 0;
                uint mismatches = 0;
                for (int i = 0; i < size; i++)
                {
                    actualSum += readBuf[i];
                    // The sum alone misses permuted or compensating corruption;
                    // the payload is a known pattern, so verify it exactly.
                    if (readBuf[i] != (byte)((i * 31 + 7) & 0xFF))
                        mismatches++;
                }

                if (actualSum != expectedSum)
                    return (false, "FAT32 checksum mismatch", $"exp={expectedSum},act={actualSum},mismatch={mismatches}");
                if (mismatches != 0)
                    return (false, "FAT32 data mismatch", $"sum={actualSum},mismatch={mismatches}");

                return (true, "4KB write, read & checksum OK", $"4096B,sum={actualSum}");
            }
            catch (IOException ex)
            {
                return (false, "FAT32 I/O error: " + ex.Message, "io_error");
            }
            catch (Exception ex)
            {
                return (false, "FAT32 exception: " + ex.Message, "error");
            }
            finally
            {
                try
                {
                    if (fileCreated && File.Exists(testFile)) File.Delete(testFile);
                    if (directoryCreated && Directory.Exists(diagDir)) Directory.Delete(diagDir, false);
                }
                catch
                {
                    // Best-effort cleanup
                }
            }
        }
    }
}
