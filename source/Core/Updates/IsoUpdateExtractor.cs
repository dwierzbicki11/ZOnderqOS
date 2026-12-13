using System;
using System.IO;
using System.Text;

namespace ZonderqOS.SystemCore.Updates
{
    /// <summary>
    /// Pure C# ISO-9660 reader that extracts and validates /boot/ZonderqOS.elf
    /// from a ZonderqOS .iso image for safe A/B slot updates.
    /// </summary>
    public static class IsoUpdateExtractor
    {
        private const int SectorSize = 2048;
        private const int PvdStartLba = 16;
        private const int MaxVolumeDescriptors = 32;
        private const long MinKernelBytes = 64L * 1024L;
        private const long MaxKernelBytes = 128L * 1024L * 1024L;

        public static bool TryExtractKernelFromIso(
            string isoPath,
            string outputKernelPath,
            Action<int, string> progress,
            out string sha256,
            out long kernelSizeBytes,
            out string error)
        {
            sha256 = string.Empty;
            kernelSizeBytes = 0;
            error = string.Empty;

            if (string.IsNullOrEmpty(isoPath) || !File.Exists(isoPath))
            {
                error = "ISO file not found: " + (isoPath ?? "(null)");
                return false;
            }

            try
            {
                progress?.Invoke(5, "Opening ISO image...");
                using (var fs = new FileStream(isoPath, FileMode.Open, FileAccess.Read))
                {
                    if (fs.Length < (PvdStartLba + 2) * SectorSize)
                    {
                        error = "File is too small to be a valid ISO-9660 image.";
                        return false;
                    }

                    byte[] sector = new byte[SectorSize];
                    bool foundPvd = false;
                    uint blockSize = SectorSize;
                    uint rootLba = 0;
                    uint rootLen = 0;
                    uint jolietRootLba = 0;
                    uint jolietRootLen = 0;
                    bool useJoliet = false;

                    for (int i = 0; i < MaxVolumeDescriptors; i++)
                    {
                        long vdOffset = (long)(PvdStartLba + i) * SectorSize;
                        if (vdOffset + SectorSize > fs.Length)
                            break;

                        fs.Seek(vdOffset, SeekOrigin.Begin);
                        if (ReadExact(fs, sector, 0, SectorSize) != SectorSize)
                            break;

                        if (sector[1] != (byte)'C' || sector[2] != (byte)'D' ||
                            sector[3] != (byte)'0' || sector[4] != (byte)'0' || sector[5] != (byte)'1')
                        {
                            break;
                        }

                        byte vdType = sector[0];
                        if (vdType == 0xFF)
                            break;

                        if (vdType == 1) // Primary Volume Descriptor
                        {
                            ushort lbs = ReadU16LE(sector, 128);
                            if (lbs >= 512 && lbs <= 4096)
                                blockSize = lbs;

                            rootLba = ReadU32LE(sector, 156 + 2);
                            rootLen = ReadU32LE(sector, 156 + 10);
                            foundPvd = true;
                        }
                        else if (vdType == 2 && sector[88] == 0x25 && sector[89] == 0x2F &&
                                 (sector[90] == 0x40 || sector[90] == 0x43 || sector[90] == 0x45))
                        {
                            // Joliet Supplementary Volume Descriptor (UCS-2BE filenames)
                            jolietRootLba = ReadU32LE(sector, 156 + 2);
                            jolietRootLen = ReadU32LE(sector, 156 + 10);
                        }
                    }

                    if (jolietRootLba != 0 && jolietRootLen != 0)
                    {
                        rootLba = jolietRootLba;
                        rootLen = jolietRootLen;
                        useJoliet = true;
                    }

                    if (!foundPvd || rootLba == 0 || rootLen == 0)
                    {
                        error = "ISO-9660 Primary Volume Descriptor not found.";
                        return false;
                    }

                    progress?.Invoke(15, "Locating /boot/ZonderqOS.elf inside ISO...");
                    if (!TryFindEntry(fs, blockSize, rootLba, rootLen, "boot", wantDir: true, useJoliet, out uint bootLba, out uint bootLen))
                    {
                        error = "Directory /boot not found in ISO image.";
                        return false;
                    }

                    uint kernelLba = 0;
                    uint kernelLen = 0;
                    bool foundKernel = TryFindEntry(fs, blockSize, bootLba, bootLen, "ZonderqOS.elf", wantDir: false, useJoliet, out kernelLba, out kernelLen);
                    if (!foundKernel)
                    {
                        if (TryFindEntry(fs, blockSize, bootLba, bootLen, "slot_a", wantDir: true, useJoliet, out uint slotALba, out uint slotALen))
                        {
                            foundKernel = TryFindEntry(fs, blockSize, slotALba, slotALen, "ZonderqOS.elf", wantDir: false, useJoliet, out kernelLba, out kernelLen);
                        }
                    }

                    if (!foundKernel || kernelLba == 0)
                    {
                        error = "/boot/ZonderqOS.elf not found in ISO image.";
                        return false;
                    }

                    if (kernelLen < MinKernelBytes || kernelLen > MaxKernelBytes)
                    {
                        error = "Invalid kernel size in ISO: " + kernelLen + " bytes.";
                        return false;
                    }

                    long kernelOffset = (long)kernelLba * blockSize;
                    if (kernelOffset + kernelLen > fs.Length)
                    {
                        error = "Kernel extent exceeds ISO file bounds (truncated ISO).";
                        return false;
                    }

                    string outDir = Path.GetDirectoryName(outputKernelPath);
                    if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
                    {
                        Directory.CreateDirectory(outDir);
                    }
                    if (File.Exists(outputKernelPath))
                    {
                        File.Delete(outputKernelPath);
                    }

                    progress?.Invoke(25, "Extracting kernel (" + (kernelLen / 1024) + " KB)...");
                    fs.Seek(kernelOffset, SeekOrigin.Begin);

                    byte[] copyBuf = new byte[65536];
                    long remaining = kernelLen;
                    bool headerChecked = false;

                    using (var outFs = new FileStream(outputKernelPath, FileMode.Create, FileAccess.Write))
                    {
                        while (remaining > 0)
                        {
                            int toRead = (int)Math.Min(copyBuf.Length, remaining);
                            int read = ReadExact(fs, copyBuf, 0, toRead);
                            if (read <= 0)
                            {
                                error = "Unexpected EOF while reading kernel from ISO.";
                                return false;
                            }

                            if (!headerChecked)
                            {
                                if (!IsValidElf64ForCurrentArch(copyBuf, read, out string archErr))
                                {
                                    error = archErr;
                                    return false;
                                }
                                headerChecked = true;
                            }

                            outFs.Write(copyBuf, 0, read);
                            remaining -= read;
                        }
                        outFs.Flush();
                    }

                    kernelSizeBytes = kernelLen;
                    progress?.Invoke(50, "Computing SHA-256 of extracted kernel...");
                    sha256 = BootSlotManager.ComputeFileSha256(outputKernelPath);
                    if (string.IsNullOrEmpty(sha256))
                    {
                        error = "Failed to compute SHA-256 of extracted kernel.";
                        return false;
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                error = "ISO extraction error: " + ex.Message;
                return false;
            }
        }

        private static bool IsValidElf64ForCurrentArch(byte[] buf, int len, out string error)
        {
            error = string.Empty;
            if (len < 20)
            {
                error = "Kernel ELF header too short.";
                return false;
            }

            if (buf[0] != 0x7F || buf[1] != (byte)'E' || buf[2] != (byte)'L' || buf[3] != (byte)'F')
            {
                error = "Extracted file is not a valid ELF binary.";
                return false;
            }

            if (buf[4] != 2) // ELFCLASS64
            {
                error = "Kernel ELF is not 64-bit.";
                return false;
            }

            ushort machine = ReadU16LE(buf, 18);
#if ZONDERQ_ARCH_ARM64
            if (machine != 0xB7)
            {
                error = "ISO kernel architecture mismatch (expected ARM64 ELF, got 0x" + machine.ToString("X") + ").";
                return false;
            }
#else
            if (machine != 0x3E)
            {
                error = "ISO kernel architecture mismatch (expected x86-64 ELF, got 0x" + machine.ToString("X") + ").";
                return false;
            }
#endif
            return true;
        }

        private static bool TryFindEntry(
            FileStream fs,
            uint blockSize,
            uint dirLba,
            uint dirLen,
            string targetName,
            bool wantDir,
            bool useJoliet,
            out uint entryLba,
            out uint entryLen)
        {
            entryLba = 0;
            entryLen = 0;

            long baseOffset = (long)dirLba * blockSize;
            if (baseOffset + dirLen > fs.Length || dirLen == 0 || dirLen > 4 * 1024 * 1024)
                return false;

            byte[] dirBuf = new byte[dirLen];
            fs.Seek(baseOffset, SeekOrigin.Begin);
            if (ReadExact(fs, dirBuf, 0, (int)dirLen) != (int)dirLen)
                return false;

            int pos = 0;
            while (pos < dirBuf.Length)
            {
                byte recLen = dirBuf[pos];
                if (recLen == 0)
                {
                    int nextSector = ((pos / (int)blockSize) + 1) * (int)blockSize;
                    if (nextSector <= pos || nextSector >= dirBuf.Length)
                        break;
                    pos = nextSector;
                    continue;
                }

                if (pos + recLen > dirBuf.Length || recLen < 34)
                    break;

                byte flags = dirBuf[pos + 25];
                bool isDir = (flags & 0x02) != 0;
                byte nameLen = dirBuf[pos + 32];

                if (nameLen > 0 && pos + 33 + nameLen <= pos + recLen)
                {
                    string name = useJoliet
                        ? Encoding.BigEndianUnicode.GetString(dirBuf, pos + 33, nameLen)
                        : Encoding.ASCII.GetString(dirBuf, pos + 33, nameLen);

                    if (!useJoliet)
                    {
                        string rrName = TryReadRockRidgeName(dirBuf, pos, recLen, nameLen);
                        if (!string.IsNullOrEmpty(rrName))
                            name = rrName;
                    }

                    int semi = name.IndexOf(';');
                    if (semi >= 0)
                        name = name.Substring(0, semi);

                    if (isDir == wantDir && string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase))
                    {
                        entryLba = ReadU32LE(dirBuf, pos + 2);
                        entryLen = ReadU32LE(dirBuf, pos + 10);
                        return true;
                    }
                }

                pos += recLen;
            }

            return false;
        }

        private static string TryReadRockRidgeName(byte[] dirBuf, int recStart, int recLen, int nameLen)
        {
            int suStart = recStart + 33 + nameLen + ((nameLen & 1) == 0 ? 1 : 0);
            int suEnd = recStart + recLen;
            StringBuilder sb = null;
            int p = suStart;
            while (p + 4 <= suEnd)
            {
                byte sig0 = dirBuf[p];
                byte sig1 = dirBuf[p + 1];
                byte len = dirBuf[p + 2];
                if (len < 4 || p + len > suEnd)
                    break;
                if (sig0 == (byte)'N' && sig1 == (byte)'M' && len > 5)
                {
                    if (sb == null)
                        sb = new StringBuilder();
                    sb.Append(Encoding.ASCII.GetString(dirBuf, p + 5, len - 5));
                }
                p += len;
            }
            return sb != null ? sb.ToString() : string.Empty;
        }

        private static int ReadExact(FileStream fs, byte[] buf, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = fs.Read(buf, offset + total, count - total);
                if (n <= 0)
                    break;
                total += n;
            }
            return total;
        }

        private static ushort ReadU16LE(byte[] buf, int offset)
        {
            return (ushort)(buf[offset] | (buf[offset + 1] << 8));
        }

        private static uint ReadU32LE(byte[] buf, int offset)
        {
            return (uint)(buf[offset] |
                          (buf[offset + 1] << 8) |
                          (buf[offset + 2] << 16) |
                          (buf[offset + 3] << 24));
        }
    }
}
