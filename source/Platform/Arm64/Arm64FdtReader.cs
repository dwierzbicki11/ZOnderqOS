using System;

namespace ZonderqOS.Platform.Arm64
{
    /// <summary>
    /// Portable, bounds-checked Flattened Device Tree (FDT v17) parser.
    /// Operates purely on raw memory bytes so it can be unit-tested on the host
    /// and invoked safely on ARM64 via Limine.DTB.Response-&gt;Address.
    /// </summary>
    public sealed class Arm64FdtSummary
    {
        public bool Valid;
        public uint TotalSize;
        public uint Version;
        public string Model = string.Empty;
        public string Compatible = string.Empty;
        public int CpuNodeCount;
        public string PsciMethod = string.Empty;
        public bool HasBcm2711Pcie;
        public bool HasGenericEcam;
        public ulong EcamBaseAddress;
        public ulong EcamSize;
        public byte EcamStartBus;
        public byte EcamEndBus;
    }

    public static unsafe class Arm64FdtReader
    {
        public const uint FdtMagic = 0xD00DFEEDu;
        private const uint FdtBeginNode = 1u;
        private const uint FdtEndNode = 2u;
        private const uint FdtProp = 3u;
        private const uint FdtNop = 4u;
        private const uint FdtEnd = 9u;
        private const uint MaxSaneFdtSize = 16u * 1024u * 1024u;

        public static Arm64FdtSummary Parse(byte* blob, uint maxAvailableBytes = MaxSaneFdtSize)
        {
            var summary = new Arm64FdtSummary();
            if (blob == null || maxAvailableBytes < 40u)
                return summary;

            uint magic = ReadBe32(blob, 0);
            if (magic != FdtMagic)
                return summary;

            uint totalSize = ReadBe32(blob, 4);
            uint offDtStruct = ReadBe32(blob, 8);
            uint offDtStrings = ReadBe32(blob, 12);
            uint version = ReadBe32(blob, 20);
            uint sizeDtStrings = ReadBe32(blob, 32);
            uint sizeDtStruct = ReadBe32(blob, 36);

            if (totalSize < 40u || totalSize > MaxSaneFdtSize || totalSize > maxAvailableBytes)
                return summary;
            if (offDtStruct >= totalSize || offDtStrings >= totalSize)
                return summary;
            if (sizeDtStruct == 0 || offDtStruct + sizeDtStruct > totalSize)
                return summary;
            if (offDtStrings + sizeDtStrings > totalSize)
                return summary;

            summary.Valid = true;
            summary.TotalSize = totalSize;
            summary.Version = version;

            uint pos = offDtStruct;
            uint structEnd = offDtStruct + sizeDtStruct;
            int depth = 0;

            // Track simple node ancestry flags up to depth 16
            bool inCpusNode = false;
            int cpusDepth = -1;
            bool inPsciNode = false;
            int psciDepth = -1;
            bool inCurrentNodeDisabled = false;
            bool currentNodeIsGenericEcam = false;
            bool currentNodeIsBcmPcie = false;
            ulong currentRegBase = 0;
            ulong currentRegSize = 0;
            bool currentHasReg = false;
            byte currentBusStart = 0;
            byte currentBusEnd = 255;
            bool currentHasBusRange = false;
            uint[] addrCellsStack = new uint[16];
            uint[] sizeCellsStack = new uint[16];
            for (int i = 0; i < 16; i++)
            {
                addrCellsStack[i] = 2u;
                sizeCellsStack[i] = 1u;
            }

            int tokenGuard = 0;
            while (pos + 4u <= structEnd && tokenGuard++ < 65536)
            {
                uint token = ReadBe32(blob, pos);
                pos += 4u;

                if (token == FdtNop)
                    continue;
                if (token == FdtEnd)
                    break;

                if (token == FdtBeginNode)
                {
                    uint nameStart = pos;
                    while (pos < structEnd && blob[pos] != 0)
                        pos++;
                    if (pos >= structEnd)
                        break;

                    uint nameLen = pos - nameStart;
                    string nodeName = ReadAscii(blob, nameStart, nameLen);
                    pos = Align4(pos + 1u);

                    depth++;
                    if (depth < 16)
                    {
                        addrCellsStack[depth] = depth > 0 ? addrCellsStack[depth - 1] : 2u;
                        sizeCellsStack[depth] = depth > 0 ? sizeCellsStack[depth - 1] : 1u;
                    }

                    inCurrentNodeDisabled = false;
                    currentNodeIsGenericEcam = false;
                    currentNodeIsBcmPcie = false;
                    currentHasReg = false;
                    currentRegBase = 0;
                    currentRegSize = 0;
                    currentHasBusRange = false;
                    currentBusStart = 0;
                    currentBusEnd = 255;

                    if (depth == 2 && nodeName == "cpus")
                    {
                        inCpusNode = true;
                        cpusDepth = depth;
                    }
                    else if (inCpusNode && depth == cpusDepth + 1 &&
                             (nodeName == "cpu" || nodeName.StartsWith("cpu@", StringComparison.Ordinal)))
                    {
                        summary.CpuNodeCount++;
                    }
                    else if (depth == 2 && (nodeName == "psci" || nodeName.StartsWith("psci@", StringComparison.Ordinal)))
                    {
                        inPsciNode = true;
                        psciDepth = depth;
                    }
                }
                else if (token == FdtEndNode)
                {
                    if (!inCurrentNodeDisabled)
                    {
                        if (currentNodeIsBcmPcie)
                            summary.HasBcm2711Pcie = true;

                        if (currentNodeIsGenericEcam && currentHasReg && !summary.HasGenericEcam)
                        {
                            summary.HasGenericEcam = true;
                            summary.EcamBaseAddress = currentRegBase;
                            summary.EcamSize = currentRegSize;
                            summary.EcamStartBus = currentHasBusRange ? currentBusStart : (byte)0;
                            summary.EcamEndBus = currentHasBusRange ? currentBusEnd : (byte)255;
                        }
                    }

                    if (inCpusNode && depth == cpusDepth)
                    {
                        inCpusNode = false;
                        cpusDepth = -1;
                    }
                    if (inPsciNode && depth == psciDepth)
                    {
                        inPsciNode = false;
                        psciDepth = -1;
                    }

                    inCurrentNodeDisabled = false;
                    currentNodeIsGenericEcam = false;
                    currentNodeIsBcmPcie = false;
                    if (depth > 0)
                        depth--;
                }
                else if (token == FdtProp)
                {
                    if (pos + 8u > structEnd)
                        break;
                    uint propLen = ReadBe32(blob, pos);
                    uint nameOff = ReadBe32(blob, pos + 4u);
                    pos += 8u;
                    if (pos + propLen > structEnd)
                        break;

                    string propName = ReadCString(blob, offDtStrings, sizeDtStrings, nameOff);
                    uint valOff = pos;
                    pos = Align4(pos + propLen);

                    if (propName == "#address-cells" && propLen == 4u && depth < 16)
                    {
                        uint cells = ReadBe32(blob, valOff);
                        if (cells >= 1u && cells <= 3u)
                            addrCellsStack[depth] = cells;
                    }
                    else if (propName == "#size-cells" && propLen == 4u && depth < 16)
                    {
                        uint cells = ReadBe32(blob, valOff);
                        if (cells >= 1u && cells <= 2u)
                            sizeCellsStack[depth] = cells;
                    }
                    else if (propName == "status" && propLen > 0)
                    {
                        string st = ReadFirstString(blob, valOff, propLen);
                        if (st == "disabled")
                            inCurrentNodeDisabled = true;
                    }
                    else if (depth == 1 && propName == "model" && propLen > 0)
                    {
                        summary.Model = ReadFirstString(blob, valOff, propLen);
                    }
                    else if (depth == 1 && propName == "compatible" && propLen > 0)
                    {
                        summary.Compatible = ReadStringList(blob, valOff, propLen);
                    }
                    else if (propName == "compatible" && propLen > 0)
                    {
                        if (StringListContains(blob, valOff, propLen, "arm,psci-0.2") ||
                            StringListContains(blob, valOff, propLen, "arm,psci-1.0"))
                        {
                            inPsciNode = true;
                            psciDepth = depth;
                        }
                        if (StringListContains(blob, valOff, propLen, "pci-host-ecam-generic"))
                            currentNodeIsGenericEcam = true;
                        if (StringListContains(blob, valOff, propLen, "brcm,bcm2711-pcie"))
                            currentNodeIsBcmPcie = true;
                    }
                    else if (inPsciNode && propName == "method" && propLen > 0)
                    {
                        summary.PsciMethod = ReadFirstString(blob, valOff, propLen);
                    }
                    else if (propName == "reg" && propLen >= 8u)
                    {
                        uint parentAddrCells = depth > 1 && depth - 1 < 16 ? addrCellsStack[depth - 1] : 2u;
                        uint parentSizeCells = depth > 1 && depth - 1 < 16 ? sizeCellsStack[depth - 1] : 2u;
                        uint needed = (parentAddrCells + parentSizeCells) * 4u;
                        if (propLen >= needed)
                        {
                            currentRegBase = ReadCells(blob, valOff, parentAddrCells);
                            currentRegSize = ReadCells(blob, valOff + parentAddrCells * 4u, parentSizeCells);
                            currentHasReg = true;
                        }
                    }
                    else if (propName == "bus-range" && propLen >= 8u)
                    {
                        uint startB = ReadBe32(blob, valOff);
                        uint endB = ReadBe32(blob, valOff + 4u);
                        if (startB <= 255u && endB <= 255u && startB <= endB)
                        {
                            currentBusStart = (byte)startB;
                            currentBusEnd = (byte)endB;
                            currentHasBusRange = true;
                        }
                    }
                }
                else
                {
                    break;
                }
            }

            return summary;
        }

        public static Arm64FdtSummary ParseBytes(byte[] data)
        {
            if (data == null || data.Length < 40)
                return new Arm64FdtSummary();

            fixed (byte* ptr = data)
            {
                return Parse(ptr, (uint)data.Length);
            }
        }

        private static uint ReadBe32(byte* b, uint offset)
        {
            return ((uint)b[offset] << 24)
                 | ((uint)b[offset + 1] << 16)
                 | ((uint)b[offset + 2] << 8)
                 | b[offset + 3];
        }

        private static ulong ReadCells(byte* b, uint offset, uint cells)
        {
            if (cells == 1u)
                return ReadBe32(b, offset);
            if (cells == 2u)
                return ((ulong)ReadBe32(b, offset) << 32) | ReadBe32(b, offset + 4u);
            // 3-cell PCI address: skip flags cell 0, read 64-bit address in cells 1..2
            return ((ulong)ReadBe32(b, offset + 4u) << 32) | ReadBe32(b, offset + 8u);
        }

        private static uint Align4(uint v) => (v + 3u) & ~3u;

        private static string ReadCString(byte* b, uint stringsBase, uint stringsSize, uint nameOff)
        {
            if (nameOff >= stringsSize)
                return string.Empty;
            uint start = stringsBase + nameOff;
            uint maxEnd = stringsBase + stringsSize;
            uint p = start;
            while (p < maxEnd && b[p] != 0 && (p - start) < 128u)
                p++;
            return ReadAscii(b, start, p - start);
        }

        private static string ReadFirstString(byte* b, uint offset, uint maxLen)
        {
            uint len = 0;
            while (len < maxLen && b[offset + len] != 0 && len < 256u)
                len++;
            return ReadAscii(b, offset, len);
        }

        private static string ReadStringList(byte* b, uint offset, uint maxLen)
        {
            if (maxLen == 0)
                return string.Empty;
            char[] buf = new char[Math.Min(256, (int)maxLen)];
            int outIdx = 0;
            bool needComma = false;
            uint i = 0;
            while (i < maxLen && outIdx < buf.Length)
            {
                byte c = b[offset + i++];
                if (c == 0)
                {
                    needComma = outIdx > 0;
                    continue;
                }
                if (needComma)
                {
                    if (outIdx + 2 > buf.Length) break;
                    buf[outIdx++] = ',';
                    buf[outIdx++] = ' ';
                    needComma = false;
                }
                buf[outIdx++] = c >= 32 && c < 127 ? (char)c : '?';
            }
            return new string(buf, 0, outIdx);
        }

        private static bool StringListContains(byte* b, uint offset, uint maxLen, string needle)
        {
            uint i = 0;
            while (i < maxLen)
            {
                uint start = i;
                while (i < maxLen && b[offset + i] != 0)
                    i++;
                uint len = i - start;
                if (len == (uint)needle.Length)
                {
                    bool match = true;
                    for (uint k = 0; k < len; k++)
                    {
                        if (b[offset + start + k] != (byte)needle[(int)k])
                        {
                            match = false;
                            break;
                        }
                    }
                    if (match)
                        return true;
                }
                i++;
            }
            return false;
        }

        private static string ReadAscii(byte* b, uint offset, uint len)
        {
            if (len == 0)
                return string.Empty;
            int n = (int)Math.Min(len, 256u);
            char[] chars = new char[n];
            for (int i = 0; i < n; i++)
            {
                byte c = b[offset + (uint)i];
                chars[i] = c >= 32 && c < 127 ? (char)c : '?';
            }
            return new string(chars);
        }
    }
}
