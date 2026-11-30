using System;
using Cosmos.Kernel.HAL.Devices.Storage;
using Cosmos.Kernel.System.FileSystem.Fat;
using Cosmos.Kernel.System.Storage;

namespace ZonderqOS.Storage
{
    /// <summary>
    /// Read-only filesystem and volume label probe for disk and partition discovery.
    /// Never modifies sectors or mounts volumes.
    /// </summary>
    public static class FilesystemSignatureProbe
    {
        public static string DetectFilesystemName(byte[] sector0, byte[] extSuperblock)
        {
            if (sector0 == null || sector0.Length < 512)
                return "Unknown";

            // NTFS OEM ID at offset 3: "NTFS    "
            if (sector0[3] == (byte)'N' &&
                sector0[4] == (byte)'T' &&
                sector0[5] == (byte)'F' &&
                sector0[6] == (byte)'S')
            {
                return "NTFS";
            }

            // exFAT OEM ID at offset 3: "EXFAT   "
            if (sector0[3] == (byte)'E' &&
                sector0[4] == (byte)'X' &&
                sector0[5] == (byte)'F' &&
                sector0[6] == (byte)'A' &&
                sector0[7] == (byte)'T')
            {
                return "exFAT";
            }

            // FAT32 signature at offset 82 ("FAT32") + 0x55AA boot signature
            if (sector0[510] == 0x55 && sector0[511] == 0xAA)
            {
                if (sector0[82] == (byte)'F' &&
                    sector0[83] == (byte)'A' &&
                    sector0[84] == (byte)'T' &&
                    sector0[85] == (byte)'3' &&
                    sector0[86] == (byte)'2')
                {
                    return "FAT32";
                }

                if (sector0[54] == (byte)'F' &&
                    sector0[55] == (byte)'A' &&
                    sector0[56] == (byte)'T' &&
                    sector0[57] == (byte)'1' &&
                    sector0[58] == (byte)'6')
                {
                    return "FAT16";
                }

                if (sector0[54] == (byte)'F' &&
                    sector0[55] == (byte)'A' &&
                    sector0[56] == (byte)'T' &&
                    sector0[57] == (byte)'1' &&
                    sector0[58] == (byte)'2')
                {
                    return "FAT12";
                }

                if (FatBootSector.TryParse(sector0, out FatBootSector parsed))
                {
                    if (parsed.Type == FatType.Fat32) return "FAT32";
                    if (parsed.Type == FatType.Fat16) return "FAT16";
                    if (parsed.Type == FatType.Fat12) return "FAT12";
                }
            }

            // Ext2/3/4 superblock magic 0xEF53 at byte offset 56 of superblock (1024 + 56 = 1080 from partition start)
            if (extSuperblock != null && extSuperblock.Length >= 60 &&
                extSuperblock[56] == 0x53 && extSuperblock[57] == 0xEF)
            {
                return "EXT2/3/4";
            }

            bool allZero = true;
            for (int i = 0; i < 512; i++)
            {
                if (sector0[i] != 0)
                {
                    allZero = false;
                    break;
                }
            }

            if (allZero)
                return "Unformatted";

            return "Unknown";
        }

        public static string ExtractFatVolumeLabel(byte[] sector0)
        {
            if (sector0 == null || sector0.Length < 512)
                return string.Empty;

            int offset = -1;
            if (sector0[82] == (byte)'F' && sector0[83] == (byte)'A' &&
                sector0[84] == (byte)'T' && sector0[85] == (byte)'3' && sector0[86] == (byte)'2')
            {
                offset = 71;
            }
            else if (sector0[54] == (byte)'F' && sector0[55] == (byte)'A' && sector0[56] == (byte)'T')
            {
                offset = 43;
            }

            if (offset < 0)
                return string.Empty;

            char[] chars = new char[11];
            int len = 0;
            for (int i = 0; i < 11; i++)
            {
                byte b = sector0[offset + i];
                if (b < 32 || b > 126)
                    chars[i] = ' ';
                else
                    chars[i] = (char)b;

                if (chars[i] != ' ')
                    len = i + 1;
            }

            if (len == 0)
                return string.Empty;

            string label = new string(chars, 0, len);
            if (string.Equals(label, "NO NAME", StringComparison.OrdinalIgnoreCase))
                return string.Empty;
            return label;
        }

        public static bool HasLinuxSwapSignature(byte[] page0Sector7)
        {
            if (page0Sector7 == null || page0Sector7.Length < 512)
                return false;

            // Linux swap v1/v2 magic sits at byte offset 4086 of the 4 KiB page (= offset 502 of 512B sector 7).
            const int off = 502;
            bool isSwap2 =
                page0Sector7[off + 0] == (byte)'S' && page0Sector7[off + 1] == (byte)'W' &&
                page0Sector7[off + 2] == (byte)'A' && page0Sector7[off + 3] == (byte)'P' &&
                page0Sector7[off + 4] == (byte)'S' && page0Sector7[off + 5] == (byte)'P' &&
                page0Sector7[off + 6] == (byte)'A' && page0Sector7[off + 7] == (byte)'C' &&
                page0Sector7[off + 8] == (byte)'E' && page0Sector7[off + 9] == (byte)'2';
            if (isSwap2)
                return true;

            return
                page0Sector7[off + 0] == (byte)'S' && page0Sector7[off + 1] == (byte)'W' &&
                page0Sector7[off + 2] == (byte)'A' && page0Sector7[off + 3] == (byte)'P' &&
                page0Sector7[off + 4] == (byte)'-' && page0Sector7[off + 5] == (byte)'S' &&
                page0Sector7[off + 6] == (byte)'P' && page0Sector7[off + 7] == (byte)'A' &&
                page0Sector7[off + 8] == (byte)'C' && page0Sector7[off + 9] == (byte)'E';
        }

        public static bool TryReadExt4FreeMegabytes(byte[] superblock1024, out ulong freeMegabytes)
        {
            freeMegabytes = 0;
            if (superblock1024 == null || superblock1024.Length < 512)
                return false;
            if (superblock1024[56] != 0x53 || superblock1024[57] != 0xEF)
                return false;

            uint logBlockSize = BitConverter.ToUInt32(superblock1024, 24);
            if (logBlockSize > 6)
                return false;

            ulong blockSize = 1024UL << (int)logBlockSize;
            ulong freeBlocks = BitConverter.ToUInt32(superblock1024, 12);
            uint incompat = BitConverter.ToUInt32(superblock1024, 96);
            if ((incompat & 0x80U) != 0 && superblock1024.Length >= 348)
            {
                ulong freeHi = BitConverter.ToUInt32(superblock1024, 344);
                freeBlocks |= (freeHi << 32);
            }

            if (freeBlocks == 0)
            {
                freeMegabytes = 0;
                return true;
            }

            ulong mibPerBlockShift = blockSize / 1024UL; // KiB per block
            ulong totalKiB = freeBlocks > (ulong.MaxValue / mibPerBlockShift)
                ? ulong.MaxValue
                : freeBlocks * mibPerBlockShift;
            freeMegabytes = totalKiB / 1024UL;
            return true;
        }

        public static bool TryReadFat32FreeMegabytesFromBuffers(
            byte[] sector0,
            byte[] fsInfoSector,
            out ulong freeMegabytes)
        {
            freeMegabytes = 0;
            if (sector0 == null || sector0.Length < 512 || fsInfoSector == null || fsInfoSector.Length < 512)
                return false;

            ushort bytesPerSector = BitConverter.ToUInt16(sector0, 11);
            byte sectorsPerCluster = sector0[13];
            if (bytesPerSector < 512 || bytesPerSector > 4096 || sectorsPerCluster == 0)
                return false;

            // Verify FAT32 FSInfo lead (0x41615252 "RRaA") and struct (0x61417272 "rrAa") signatures.
            uint leadSig = BitConverter.ToUInt32(fsInfoSector, 0);
            uint structSig = BitConverter.ToUInt32(fsInfoSector, 484);
            if (leadSig != 0x41615252U || structSig != 0x61417272U)
                return false;

            uint freeClusters = BitConverter.ToUInt32(fsInfoSector, 488);
            if (freeClusters == 0xFFFFFFFFU)
                return false;

            ulong clusterBytes = (ulong)bytesPerSector * (ulong)sectorsPerCluster;
            ulong freeBytes = freeClusters > (ulong.MaxValue / clusterBytes)
                ? ulong.MaxValue
                : (ulong)freeClusters * clusterBytes;
            freeMegabytes = freeBytes / (1024UL * 1024UL);
            return true;
        }

        public static bool TryReadFat32FreeMegabytes(
            Partition partition,
            byte[] sector0,
            out ulong freeMegabytes)
        {
            freeMegabytes = 0;
            if (partition == null || sector0 == null || sector0.Length < 512)
                return false;

            try
            {
                ushort bytesPerSector = BitConverter.ToUInt16(sector0, 11);
                byte sectorsPerCluster = sector0[13];
                ushort reservedSectors = BitConverter.ToUInt16(sector0, 14);
                byte numFats = sector0[16];
                uint totalSectors32 = BitConverter.ToUInt32(sector0, 32);
                uint fatSize32 = BitConverter.ToUInt32(sector0, 36);
                ushort fsInfoLba = BitConverter.ToUInt16(sector0, 48);

                if (bytesPerSector < 512 || bytesPerSector > 4096 || sectorsPerCluster == 0)
                    return false;

                if (fsInfoLba > 0 && (ulong)fsInfoLba < partition.BlockCount)
                {
                    byte[] fsInfo = new byte[(int)partition.BlockSize];
                    partition.ReadBlock((ulong)fsInfoLba, 1UL, fsInfo);
                    if (TryReadFat32FreeMegabytesFromBuffers(sector0, fsInfo, out freeMegabytes))
                        return true;
                }

                // Fallback for small FAT32 volumes where FSInfo FSI_Free_Count is 0xFFFFFFFF:
                // scan the first FAT table directly when <= 128 sectors (fast, read-only).
                if (fatSize32 > 0 && fatSize32 <= 128U && numFats > 0 &&
                    (ulong)reservedSectors + (ulong)fatSize32 <= partition.BlockCount)
                {
                    ulong dataSectors = totalSectors32 > (uint)(reservedSectors + numFats * fatSize32)
                        ? (ulong)(totalSectors32 - reservedSectors - numFats * fatSize32)
                        : 0UL;
                    ulong totalClusters = dataSectors / sectorsPerCluster;
                    ulong freeClusters = 0;
                    ulong clusterIdx = 0;
                    byte[] fatSec = new byte[(int)partition.BlockSize];
                    int entriesPerSec = (int)partition.BlockSize / 4;

                    for (uint s = 0; s < fatSize32 && clusterIdx < totalClusters + 2UL; s++)
                    {
                        partition.ReadBlock((ulong)reservedSectors + s, 1UL, fatSec);
                        for (int e = 0; e < entriesPerSec && clusterIdx < totalClusters + 2UL; e++, clusterIdx++)
                        {
                            if (clusterIdx < 2UL)
                                continue;
                            uint val = BitConverter.ToUInt32(fatSec, e * 4) & 0x0FFFFFFFU;
                            if (val == 0U)
                                freeClusters++;
                        }
                    }

                    ulong clusterBytes = (ulong)bytesPerSector * (ulong)sectorsPerCluster;
                    freeMegabytes = (freeClusters * clusterBytes) / (1024UL * 1024UL);
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        public static string ExtractVolumeUuid(byte[] sector0, byte[] extSuperblock, string fs)
        {
            try
            {
                if (string.Equals(fs, "FAT32", StringComparison.OrdinalIgnoreCase) &&
                    sector0 != null && sector0.Length >= 71)
                {
                    uint serial = BitConverter.ToUInt32(sector0, 67);
                    if (serial != 0)
                        return ((serial >> 16) & 0xFFFFU).ToString("X4") + "-" + (serial & 0xFFFFU).ToString("X4");
                }
                else if ((string.Equals(fs, "FAT16", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(fs, "FAT12", StringComparison.OrdinalIgnoreCase)) &&
                         sector0 != null && sector0.Length >= 43)
                {
                    uint serial = BitConverter.ToUInt32(sector0, 39);
                    if (serial != 0)
                        return ((serial >> 16) & 0xFFFFU).ToString("X4") + "-" + (serial & 0xFFFFU).ToString("X4");
                }
                else if (string.Equals(fs, "EXT2/3/4", StringComparison.OrdinalIgnoreCase) &&
                         extSuperblock != null && extSuperblock.Length >= 120)
                {
                    bool anyNonZero = false;
                    for (int i = 104; i < 120; i++)
                    {
                        if (extSuperblock[i] != 0) { anyNonZero = true; break; }
                    }
                    if (anyNonZero)
                    {
                        return
                            HexByte(extSuperblock[104]) + HexByte(extSuperblock[105]) + HexByte(extSuperblock[106]) + HexByte(extSuperblock[107]) + "-" +
                            HexByte(extSuperblock[108]) + HexByte(extSuperblock[109]) + "-" +
                            HexByte(extSuperblock[110]) + HexByte(extSuperblock[111]) + "-" +
                            HexByte(extSuperblock[112]) + HexByte(extSuperblock[113]) + "-" +
                            HexByte(extSuperblock[114]) + HexByte(extSuperblock[115]) + HexByte(extSuperblock[116]) + HexByte(extSuperblock[117]) + HexByte(extSuperblock[118]) + HexByte(extSuperblock[119]);
                    }
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        private static string HexByte(byte b)
        {
            return b.ToString("x2");
        }

        public static string ProbePartitionFilesystem(Partition partition, out string volumeLabel)
        {
            return ProbePartitionFilesystem(partition, out volumeLabel, out _, out _, out _);
        }

        public static string ProbePartitionFilesystem(
            Partition partition,
            out string volumeLabel,
            out bool hasFreeSpaceInfo,
            out ulong freeMegabytes)
        {
            return ProbePartitionFilesystem(partition, out volumeLabel, out hasFreeSpaceInfo, out freeMegabytes, out _);
        }

        public static string ProbePartitionFilesystem(
            Partition partition,
            out string volumeLabel,
            out bool hasFreeSpaceInfo,
            out ulong freeMegabytes,
            out string volumeUuid)
        {
            volumeLabel = string.Empty;
            hasFreeSpaceInfo = false;
            freeMegabytes = 0;
            volumeUuid = string.Empty;
            if (partition == null || partition.BlockCount == 0 || partition.BlockSize < 512 || partition.BlockSize > 4096)
                return "Unknown";

            try
            {
                int blockBytes = (int)partition.BlockSize;
                byte[] sector0 = new byte[blockBytes];
                partition.ReadBlock(0UL, 1UL, sector0);

                byte[] extSb = null;
                ulong extLba = 1024UL / partition.BlockSize;
                int extOffset = (int)(1024UL % partition.BlockSize);
                if (partition.BlockCount > extLba + 1UL)
                {
                    byte[] rawExt = new byte[blockBytes];
                    partition.ReadBlock(extLba, 1UL, rawExt);
                    if (extOffset + 64 <= rawExt.Length)
                    {
                        extSb = new byte[512];
                        int copyLen = Math.Min(512, rawExt.Length - extOffset);
                        Array.Copy(rawExt, extOffset, extSb, 0, copyLen);
                    }
                }

                string fs = DetectFilesystemName(sector0, extSb);
                if (fs == "FAT32" || fs == "FAT16" || fs == "FAT12")
                {
                    volumeLabel = ExtractFatVolumeLabel(sector0);
                    volumeUuid = ExtractVolumeUuid(sector0, null, fs);
                    if (fs == "FAT32" && TryReadFat32FreeMegabytes(partition, sector0, out ulong fatFreeMb))
                    {
                        hasFreeSpaceInfo = true;
                        freeMegabytes = fatFreeMb;
                    }
                }
                else if (fs == "EXT2/3/4" && extSb != null)
                {
                    volumeUuid = ExtractVolumeUuid(null, extSb, fs);
                    if (TryReadExt4FreeMegabytes(extSb, out ulong extFreeMb))
                    {
                        hasFreeSpaceInfo = true;
                        freeMegabytes = extFreeMb;
                    }
                }
                else if ((fs == "Unknown" || fs == "Unformatted") && partition.BlockSize == 512UL && partition.BlockCount > 8UL)
                {
                    byte[] sec7 = new byte[512];
                    partition.ReadBlock(7UL, 1UL, sec7);
                    if (HasLinuxSwapSignature(sec7))
                        fs = "Linux Swap";
                }

                return fs;
            }
            catch
            {
                return "Unknown";
            }
        }

        public static bool HasIso9660Signature(IBlockDevice device)
        {
            if (device == null || device.BlockSize < 512 || device.BlockSize > 4096)
                return false;

            try
            {
                // ISO9660 Primary Volume Descriptor sits at byte offset 32768 (0x8000).
                ulong targetByteOffset = 32768UL;
                ulong lba = targetByteOffset / device.BlockSize;
                int offsetInBlock = (int)(targetByteOffset % device.BlockSize);
                if (device.BlockCount <= lba || offsetInBlock + 6 > (int)device.BlockSize)
                    return false;

                byte[] sector = new byte[(int)device.BlockSize];
                device.ReadBlock(lba, 1UL, sector);
                return sector[offsetInBlock + 1] == (byte)'C' &&
                       sector[offsetInBlock + 2] == (byte)'D' &&
                       sector[offsetInBlock + 3] == (byte)'0' &&
                       sector[offsetInBlock + 4] == (byte)'0' &&
                       sector[offsetInBlock + 5] == (byte)'1';
            }
            catch
            {
                return false;
            }
        }
    }
}
