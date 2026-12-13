using System;
using System.IO;

namespace ZonderqOS.Storage
{
    // Uses partition-relative logical sectors and has no access to a write API.
    internal sealed class DiskDoctor
    {
        internal delegate void ReadSector(ulong sector, byte[] buffer);

        internal const int MaximumBitmapBytes = 8 * 1024 * 1024;
        private const int MaximumDirectoryDepth = 64;
        private const uint FatMask = 0x0FFFFFFF;
        private const uint BadCluster = 0x0FFFFFF7;
        private const uint EndOfChain = 0x0FFFFFF8;
        private const int Unseen = 0, InChain = 1, Reachable = 2, Orphan = 3;

        private readonly ReadSector read;
        private readonly Action<string> output;
        private readonly bool readData;
        private readonly byte[] fat, sector, other;
        private readonly ulong blocks;
        private uint reserved, total, fatSize, sectorsPerCluster, clusters, lastCluster, root;
        private int copies, activeFat;
        private bool mirrored, incomplete;
        private byte[] clusterMap;
        private uint incomingLinksOffset;
        private ulong cachedFatSector = ulong.MaxValue, cachedDirectorySector = ulong.MaxValue;
        private ulong issues, warnings, free, bad, orphaned, files, directories, payloadSectors;
        private uint knownFree = uint.MaxValue, visited;
        private int lastProgress = -1;

        internal DiskDoctor(int sectorSize, ulong blocks, ReadSector read, Action<string> output, bool readData)
        {
            // The BPB/FSInfo offsets and the FAT32 sector-size contract require a
            // real logical block size. Fail before allocating sector buffers that
            // later reads would index out of range on a malformed caller value.
            if (sectorSize < 512 || sectorSize > 4096 || (sectorSize & (sectorSize - 1)) != 0)
                throw new ArgumentOutOfRangeException(nameof(sectorSize), sectorSize,
                    "sector size must be a power of two between 512 and 4096 bytes");
            if (blocks == 0)
                throw new ArgumentOutOfRangeException(nameof(blocks), blocks, "partition must contain at least one block");
            this.read = read ?? throw new ArgumentNullException(nameof(read));
            this.output = output ?? throw new ArgumentNullException(nameof(output));
            this.readData = readData;
            this.blocks = blocks;
            fat = new byte[sectorSize];
            sector = new byte[sectorSize];
            other = new byte[sectorSize];
        }

        internal bool Run(bool infoOnly)
        {
            try
            {
                if (!ReadGeometry())
                    return Finish(false);
                if (infoOnly)
                    return Finish(true);

                incomingLinksOffset = (lastCluster + 4) / 4;
                uint bitmapBytes = incomingLinksOffset + (lastCluster + 8) / 8;
                if (bitmapBytes > MaximumBitmapBytes)
                {
                    Issue("SCAN_LIMIT", $"cluster map requires {bitmapBytes} bytes, limit {MaximumBitmapBytes}");
                    return Finish(false);
                }

                clusterMap = new byte[bitmapBytes];
                output($"Progress 0% | directory and chain scan | cluster map {bitmapBytes} bytes");
                ScanDirectory(root, 0, 0);
                output("Progress 50% | FAT allocation scan");
                ScanAllocation();
                if (knownFree != uint.MaxValue && knownFree != free)
                    Warn("FSINFO_FREE", $"stored={knownFree}, counted={free}");
                output($"Allocation | free={free} ({free * sectorsPerCluster * (ulong)sector.Length} bytes) | bad={bad} | orphaned={orphaned}");
                output($"Directory tree | files={files} | directories={directories} | payload sectors read={payloadSectors}");
                if (!incomplete)
                    output("Progress 100%");
                return Finish(!incomplete);
            }
            catch (IOException ex)
            {
                Issue("READ_IO", ex.Message);
                return Finish(false);
            }
            catch (Exception ex)
            {
                // Storage layers are not obliged to surface every failure as
                // IOException, and malformed geometry must never escape the
                // read-only scan. Fail closed as an incomplete scan instead.
                Issue("SCAN_ERROR", ex.GetType().Name + ": " + ex.Message);
                return Finish(false);
            }
            finally
            {
                clusterMap = null;
            }
        }

        private bool ReadGeometry()
        {
            Read(0, sector, "boot sector");
            uint bytesPerSector = U16(sector, 11);
            sectorsPerCluster = sector[13];
            reserved = U16(sector, 14);
            copies = sector[16];
            total = U32(sector, 32);
            fatSize = U32(sector, 36);
            root = U32(sector, 44);
            uint flags = U16(sector, 40);
            uint fsInfo = U16(sector, 48);
            uint backup = U16(sector, 50);
            mirrored = (flags & 0x80) == 0;
            activeFat = mirrored ? 0 : (int)(flags & 15);

            if (sector[510] != 0x55 || sector[511] != 0xAA)
                Issue("BOOT_SIGNATURE", "invalid 0x55AA signature");

            ulong dataStart = DataStart;
            if (bytesPerSector != sector.Length || sectorsPerCluster == 0 || sectorsPerCluster > 128 ||
                (sectorsPerCluster & (sectorsPerCluster - 1)) != 0 ||
                U16(sector, 17) != 0 || U16(sector, 19) != 0 || U16(sector, 22) != 0 ||
                U16(sector, 42) != 0 || reserved == 0 || copies == 0 || activeFat >= copies ||
                fatSize == 0 || dataStart >= total || total > blocks)
            {
                Issue("BPB_GEOMETRY", "invalid or unsupported FAT32 geometry");
                return false;
            }

            clusters = (uint)((total - dataStart) / sectorsPerCluster);
            lastCluster = clusters + 1;
            if (clusters == 0 || lastCluster >= 0x0FFFFFF0 ||
                (ulong)fatSize * (uint)(sector.Length / 4) <= lastCluster)
            {
                Issue("BPB_CAPACITY", "cluster range exceeds FAT capacity or FAT32 limits");
                return false;
            }

            if (clusters < 65525)
                Warn("BPB_SMALL_FAT32", "cluster count below the FAT32 threshold");
            if (!IsCluster(root))
            {
                Issue("BPB_ROOT", $"root cluster {root} outside data area");
                return false;
            }

            output($"FAT32 | UUID {FilesystemSignatureProbe.ExtractVolumeUuid(sector, null, "FAT32")} | sectors={total} | bytes/sector={sector.Length}");
            output($"Clusters={clusters} | sectors/cluster={sectorsPerCluster} | root={root} | FAT copies={copies} | active FAT={activeFat} | mirrored={mirrored}");

            byte media = sector[21];
            if (backup != 0 && backup != 0xFFFF)
            {
                if (backup >= reserved)
                    Issue("BACKUP_BOOT", "backup boot sector outside reserved area");
                else
                {
                    Read(backup, other, "backup boot sector");
                    if (other[510] != 0x55 || other[511] != 0xAA ||
                        !sector.AsSpan(11, 53).SequenceEqual(other.AsSpan(11, 53)))
                        Issue("BACKUP_BOOT", "backup BPB or signature differs from primary");
                }
            }

            ReadFsInfo(fsInfo);
            if (FatEntry(0) != (0x0FFFFF00U | media) || (FatEntry(1) & 0x03FFFFFF) != 0x03FFFFFF)
                Issue("FAT_RESERVED", "invalid FAT reserved entries 0 or 1");
            uint status = FatEntry(1);
            if ((status & 0x08000000) == 0)
                Warn("FAT_DIRTY", "volume was not cleanly unmounted");
            if ((status & 0x04000000) == 0)
                Warn("FAT_IO_FLAG", "volume recorded a read or write failure");
            return true;
        }

        private void ReadFsInfo(uint lba)
        {
            if (lba == 0xFFFF)
                return;
            if (lba == 0 || lba >= reserved)
            {
                Issue("FSINFO_LOCATION", "FSInfo outside reserved area");
                return;
            }

            Read(lba, other, "FSInfo");
            if (U32(other, 0) != 0x41615252 || U32(other, 484) != 0x61417272 ||
                U32(other, 508) != 0xAA550000)
            {
                Issue("FSINFO_SIGNATURE", "invalid FSInfo signatures");
                return;
            }

            knownFree = U32(other, 488);
            uint next = U32(other, 492);
            output($"FSInfo | free={Hint(knownFree)} | next={Hint(next)}");
            if (knownFree != uint.MaxValue && knownFree > clusters)
                Issue("FSINFO_RANGE", "stored free count exceeds cluster count");
            if (next != uint.MaxValue && !IsCluster(next))
                Issue("FSINFO_RANGE", $"next allocation hint {next} outside data area");
        }

        private void ScanAllocation()
        {
            uint perSector = (uint)sector.Length / 4;
            ulong differingSectors = 0;
            lastProgress = 50;
            for (uint first = 0; first <= lastCluster; first += perSector)
            {
                uint count = Math.Min(perSector, lastCluster - first + 1);
                ulong index = first / perSector;
                Read(FatStart(activeFat) + index, sector, "active FAT");
                for (int copy = 1; mirrored && copy < copies; copy++)
                {
                    Read(FatStart(copy) + index, other, "FAT mirror");
                    for (int i = 0; i < count; i++)
                    {
                        if (((U32(sector, i * 4) ^ U32(other, i * 4)) & FatMask) == 0)
                            continue;
                        differingSectors++;
                        Issue("FAT_MIRROR", "copy", (ulong)copy, "sector", index);
                        break;
                    }
                }

                for (uint i = first == 0 ? 2U : 0U; i < count; i++)
                {
                    uint cluster = first + i;
                    uint value = U32(sector, (int)i * 4) & FatMask;
                    if (IsCluster(value))
                        CheckIncomingLink(cluster, value);
                    if (value == 0)
                        free++;
                    else if (value == BadCluster)
                        bad++;
                    else if (State(cluster) == Unseen)
                        WalkChain(cluster, Orphan, 0);
                }

                ulong completed = (ulong)first + count;
                Progress(50 + (int)(49UL * (completed >= 2 ? completed - 2 : 0UL) / clusters));
            }

            if (orphaned != 0)
                Issue(incomplete ? "UNREACHED_CLUSTERS" : "ORPHAN_CLUSTERS", $"count={orphaned}");
            output($"FAT comparison | differing sectors={differingSectors} | mirroring={(mirrored ? "enabled" : "disabled")}");
        }

        // A temporary state distinguishes a cycle in this chain from an earlier owner.
        // Rewalk the claimed prefix to finalize it without keeping a per-file cluster list.
        private uint WalkChain(uint start, int finalState, uint fileSize)
        {
            uint current = start;
            uint walked = 0;
            ulong remaining = fileSize;
            while (true)
            {
                if (!IsCluster(current))
                {
                    Issue("CHAIN_LINK", "chain", start, "invalid target", current);
                    break;
                }

                int state = State(current);
                if (state != Unseen)
                {
                    if (state == InChain)
                        Issue("CHAIN_LOOP", "chain", start, "cluster", current);
                    else if (state == Reachable || finalState == Reachable)
                        Issue("CHAIN_SHARED", "chain", start, "cluster", current);
                    break;
                }

                uint next = FatEntry(current);
                if (next == 0 || next == BadCluster)
                {
                    Issue(next == 0 ? "CHAIN_FREE" : "CHAIN_BAD", "chain", start, "cluster", current);
                    break;
                }

                SetState(current, InChain);
                walked++;
                if (finalState == Reachable)
                {
                    visited++;
                    Progress((int)(49UL * visited / clusters));
                }

                if (readData && remaining != 0)
                {
                    ulong lba = ClusterStart(current);
                    for (uint i = 0; i < sectorsPerCluster && remaining != 0; i++)
                    {
                        Read(lba + i, other, "file payload");
                        payloadSectors++;
                        remaining -= Math.Min(remaining, (ulong)sector.Length);
                    }
                }

                if (next >= EndOfChain)
                    break;
                current = next;
            }

            current = start;
            for (uint i = 0; i < walked; i++)
            {
                if (!IsCluster(current) || State(current) != InChain)
                {
                    incomplete = true;
                    Issue("SCAN_CHANGED", "chain", start, "cluster", current);
                    return i;
                }

                SetState(current, finalState);
                current = FatEntry(current);
            }

            if (finalState == Orphan)
                orphaned += walked;
            return walked;
        }

        private void ScanDirectory(uint start, uint parent, int depth)
        {
            if (depth >= MaximumDirectoryDepth)
            {
                incomplete = true;
                Issue("DIRECTORY_DEPTH", "directory", start, "depth", (ulong)depth);
                return;
            }

            uint length = WalkChain(start, Reachable, 0);
            directories++;
            uint cluster = start;
            int entries = 0;
            int longOrdinal = -1;
            byte longChecksum = 0;
            for (uint c = 0; c < length; c++, cluster = FatEntry(cluster))
            {
                if (!IsCluster(cluster) || State(cluster) != Reachable)
                {
                    incomplete = true;
                    Issue("SCAN_CHANGED", "directory", start, "cluster", cluster);
                    return;
                }

                ulong lba = ClusterStart(cluster);
                for (uint s = 0; s < sectorsPerCluster; s++)
                {
                    ulong address = lba + s;
                    for (int offset = 0; offset < sector.Length; offset += 32)
                    {
                        if (cachedDirectorySector != address)
                        {
                            Read(address, sector, "directory");
                            cachedDirectorySector = address;
                        }

                        byte first = sector[offset];
                        if (first == 0 || first == 0xE5)
                        {
                            if (longOrdinal >= 0)
                                Issue("DIRECTORY_LFN", "sector", address, "offset", (ulong)offset);
                            longOrdinal = -1;
                            if (first == 0)
                            {
                                if (parent != 0 && entries < 2)
                                    Issue("DIRECTORY_DOT", "directory", start, "missing dot entries", 2UL - (ulong)entries);
                                return;
                            }
                            entries = Math.Min(2, entries + 1);
                            continue;
                        }

                        byte attr = sector[offset + 11];
                        if (attr == 0x0F)
                        {
                            int ordinal = first & 31;
                            if ((first & 0x40) != 0)
                            {
                                if (longOrdinal >= 0)
                                    Issue("DIRECTORY_LFN", "sector", address, "offset", (ulong)offset);
                                longOrdinal = ordinal;
                                longChecksum = sector[offset + 13];
                            }

                            if (ordinal == 0 || ordinal > 20 || ordinal != longOrdinal || (first & 0xA0) != 0 ||
                                sector[offset + 12] != 0 || U16(sector, offset + 26) != 0 ||
                                longChecksum != sector[offset + 13])
                            {
                                Issue("DIRECTORY_LFN", "sector", address, "offset", (ulong)offset);
                                longOrdinal = -1;
                            }
                            else
                                longOrdinal--;
                            entries = Math.Min(2, entries + 1);
                            continue;
                        }

                        if (longOrdinal >= 0 && (longOrdinal != 0 || longChecksum != ShortChecksum(sector, offset)))
                            Issue("DIRECTORY_LFN", "sector", address, "offset", (ulong)offset);
                        longOrdinal = -1;

                        uint child = ((uint)U16(sector, offset + 20) << 16) | U16(sector, offset + 26);
                        uint size = U32(sector, offset + 28);
                        bool directory = (attr & 16) != 0;
                        bool label = (attr & 8) != 0;
                        bool dot = IsDot(sector, offset, out bool dotDot);
                        int entryIndex = entries < 2 ? entries : 2;
                        if (entries < 2)
                            entries++;
                        if ((attr & 0xC0) != 0 || (label && directory) || (child & ~FatMask) != 0)
                            Issue("DIRECTORY_ENTRY", "sector", address, "offset", (ulong)offset);
                        child &= FatMask;

                        if (dot || (parent != 0 && entryIndex < 2))
                        {
                            uint expected = entryIndex == 0 ? start : parent == root ? 0 : parent;
                            if (parent == 0 || entryIndex >= 2 || !dot || dotDot != (entryIndex == 1) ||
                                !directory || label || size != 0 || child != expected)
                                Issue("DIRECTORY_DOT", "sector", address, "offset", (ulong)offset);
                            if (dot)
                                continue;
                        }

                        if (label && !directory)
                        {
                            if (parent != 0 || child != 0 || size != 0)
                                Issue("DIRECTORY_LABEL", "sector", address, "offset", (ulong)offset);
                            continue;
                        }

                        if (!ValidShortName(sector, offset) || (directory && size != 0))
                            Issue("DIRECTORY_ENTRY", "sector", address, "offset", (ulong)offset);

                        if (directory)
                            ScanDirectory(child, start, depth + 1);
                        else
                        {
                            files++;
                            uint actual = child == 0 && size == 0 ? 0 : WalkChain(child, Reachable, size);
                            uint bytesPerCluster = sectorsPerCluster * (uint)sector.Length;
                            ulong expected = ((ulong)size + bytesPerCluster - 1) / bytesPerCluster;
                            if (actual != expected)
                                Issue("FILE_LENGTH", "sector", address, "offset", (ulong)offset);
                        }
                    }
                }
            }

            if (longOrdinal >= 0)
                Issue("DIRECTORY_LFN", "directory", start, "unfinished LFN ordinal", (ulong)longOrdinal);
        }

        private static bool IsDot(byte[] data, int offset, out bool dotDot)
        {
            dotDot = data[offset + 1] == '.';
            if (data[offset] != '.')
                return false;
            for (int i = dotDot ? 2 : 1; i < 11; i++)
                if (data[offset + i] != ' ')
                    return false;
            return true;
        }

        private static bool ValidShortName(byte[] data, int offset)
        {
            if (data[offset] == ' ')
                return false;
            bool padding = false;
            for (int i = 0; i < 11; i++)
            {
                if (i == 8)
                    padding = false;
                byte b = data[offset + i];
                if (b == ' ')
                {
                    padding = true;
                    continue;
                }
                if (padding || (b < 32 && (i != 0 || b != 5)) || b == 127 ||
                    "\"*+,./:;<=>?[\\]|".IndexOf((char)b) >= 0)
                    return false;
            }
            return true;
        }

        private static byte ShortChecksum(byte[] data, int offset)
        {
            byte sum = 0;
            for (int i = 0; i < 11; i++)
                sum = unchecked((byte)(((sum & 1) << 7) + (sum >> 1) + data[offset + i]));
            return sum;
        }

        private uint FatEntry(uint cluster)
        {
            uint perSector = (uint)fat.Length / 4;
            ulong lba = FatStart(activeFat) + cluster / perSector;
            if (cachedFatSector != lba)
            {
                Read(lba, fat, "active FAT");
                cachedFatSector = lba;
            }
            return U32(fat, (int)(cluster % perSector) * 4) & FatMask;
        }

        private void Read(ulong lba, byte[] buffer, string area)
        {
            if (lba >= blocks)
                throw new IOException($"{area} at partition LBA {lba} is outside the partition");
            try
            {
                read(lba, buffer);
            }
            catch (Exception ex)
            {
                throw new IOException($"{area} at partition LBA {lba}: {ex.Message}", ex);
            }
        }

        private ulong FatStart(int copy) => reserved + (ulong)copy * fatSize;
        private ulong DataStart => FatStart(copies);
        private ulong ClusterStart(uint cluster) => DataStart + (ulong)(cluster - 2) * sectorsPerCluster;
        private bool IsCluster(uint cluster) => cluster >= 2 && cluster <= lastCluster;

        private int State(uint cluster) => (clusterMap[cluster / 4] >> ((int)(cluster % 4) * 2)) & 3;

        private void SetState(uint cluster, int state)
        {
            int shift = (int)(cluster % 4) * 2;
            uint index = cluster / 4;
            clusterMap[index] = (byte)((clusterMap[index] & ~(3 << shift)) | (state << shift));
        }

        private void CheckIncomingLink(uint source, uint target)
        {
            uint index = incomingLinksOffset + target / 8;
            int bit = 1 << (int)(target % 8);
            if ((clusterMap[index] & bit) != 0)
                Issue("FAT_SHARED_TARGET", "source cluster", source, "target cluster", target);
            clusterMap[index] |= (byte)bit;
        }

        private void Progress(int percent)
        {
            if (percent / 5 <= lastProgress / 5)
                return;
            lastProgress = percent;
            output($"Progress {percent}%");
        }

        private void Issue(string code, string first, ulong a, string second, ulong b)
        {
            if (++issues <= 40)
                output($"ERROR {code} | {first}={a} | {second}={b}");
        }

        private void Issue(string code, string detail)
        {
            if (++issues <= 40)
                output($"ERROR {code} | {detail}");
        }

        private void Warn(string code, string detail)
        {
            warnings++;
            output($"WARN {code} | {detail}");
        }

        private bool Finish(bool complete)
        {
            output($"Disk Doctor | {(complete ? "complete" : "incomplete")} | errors={issues} | warnings={warnings} | omitted error details={(issues > 40 ? issues - 40 : 0)}");
            return complete && issues == 0;
        }

        private static string Hint(uint value) => value == uint.MaxValue ? "unknown" : value.ToString();
        private static ushort U16(byte[] buffer, int offset) => BitConverter.ToUInt16(buffer, offset);
        private static uint U32(byte[] buffer, int offset) => BitConverter.ToUInt32(buffer, offset);
    }
}
