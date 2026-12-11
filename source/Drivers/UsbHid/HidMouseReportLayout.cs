using System;

namespace ZonderqOS.Drivers.UsbHid
{
    /// <summary>
    /// Where the fields of a HID mouse report sit, found by walking the report
    /// descriptor (HID 1.11 section 6.2.2). Pure logic: no Cosmos types, so it
    /// is unit-tested on the host. The parser only understands what a pointer
    /// needs: buttons (usage page 9), X/Y/Wheel (Generic Desktop 0x30/0x31/0x38)
    /// and the horizontal wheel (Consumer AC Pan 0x0C:0x238), inside the first
    /// Mouse or Pointer application collection that carries X and Y.
    /// </summary>
    public sealed class HidMouseReportLayout
    {
        public const int MaxBytesParsed = 4096;

        /// <summary>True when the descriptor describes a usable relative mouse.</summary>
        public bool Valid;
        /// <summary>True when reports are prefixed by a report id byte.</summary>
        public bool UsesReportId;
        /// <summary>The report id of the mouse report (0 when unused).</summary>
        public int ReportId;

        public int ButtonsBit = -1;  public int ButtonCount;
        public int XBit = -1;        public int XSize;      public bool XSigned;
        public int YBit = -1;        public int YSize;      public bool YSigned;
        public int WheelBit = -1;    public int WheelSize;  public bool WheelSigned;
        public int PanBit = -1;      public int PanSize;    public bool PanSigned;
        /// <summary>X/Y are absolute (a tablet): not handled as a relative mouse.</summary>
        public bool Absolute;
        /// <summary>Total input report size in bits (without the id byte).</summary>
        public int ReportBits;
        /// <summary>Minimum number of report bytes (id byte included) that holds every mapped field.</summary>
        public int MinReportBytes;

        private struct Field
        {
            public int Bit, Size; public bool Signed;
        }

        private sealed class ReportState
        {
            public int Id;
            public int BitPos;
            public int ButtonsBit = -1, ButtonCount;
            public Field X, Y, Wheel, Pan;
            public bool HasX, HasY, HasWheel, HasPan, Absolute;
        }

        /// <summary>Parses <paramref name="d"/>; never throws. The result is invalid when no mouse report is found.</summary>
        public static HidMouseReportLayout Parse(ReadOnlySpan<byte> d)
        {
            HidMouseReportLayout result = new HidMouseReportLayout();
            try
            {
                ParseCore(d, result);
            }
            catch
            {
                result.Valid = false;
            }
            return result;
        }

        private static void ParseCore(ReadOnlySpan<byte> d, HidMouseReportLayout result)
        {
            int usagePage = 0, reportSize = 0, reportCount = 0, reportId = 0;
            int logicalMin = 0;
            bool anyReportId = false;
            Span<int> usages = stackalloc int[16];
            int usageCount = 0;
            int usageMin = -1, usageMax = -1;

            // collection tracking: depth, and the depth at which the mouse application collection opened.
            int depth = 0;
            int mouseDepth = -1;
            Span<int> collectionUsagePage = stackalloc int[16];
            Span<int> collectionUsage = stackalloc int[16];

            ReportState[] states = new ReportState[8];
            int stateCount = 0;
            ReportState current = null;

            int i = 0;
            int limit = Math.Min(d.Length, MaxBytesParsed);
            while (i < limit)
            {
                int prefix = d[i];
                if (prefix == 0xFE) // long item: skip
                {
                    if (i + 1 >= limit) break;
                    i += 3 + d[i + 1];
                    continue;
                }

                int size = prefix & 3;
                if (size == 3) size = 4;
                int type = (prefix >> 2) & 3;
                int tag = prefix >> 4;
                if (i + 1 + size > limit) break;

                int unsignedValue = 0;
                for (int b = 0; b < size; b++)
                    unsignedValue |= d[i + 1 + b] << (8 * b);
                int signedValue = unsignedValue;
                if (size == 1) signedValue = (sbyte)unsignedValue;
                else if (size == 2) signedValue = (short)unsignedValue;
                i += 1 + size;

                if (type == 1) // global
                {
                    switch (tag)
                    {
                        case 0: usagePage = unsignedValue; break;
                        case 1: logicalMin = signedValue; break;
                        case 7: reportSize = unsignedValue; break;
                        case 8:
                            reportId = unsignedValue;
                            anyReportId = true;
                            break;
                        case 9: reportCount = unsignedValue; break;
                    }
                }
                else if (type == 2) // local
                {
                    switch (tag)
                    {
                        case 0:
                            if (usageCount < usages.Length)
                                usages[usageCount++] = size == 4 ? unsignedValue : ((usagePage << 16) | unsignedValue);
                            break;
                        case 1: usageMin = unsignedValue; break;
                        case 2: usageMax = unsignedValue; break;
                    }
                }
                else if (type == 0) // main
                {
                    if (tag == 10) // Collection
                    {
                        if (depth < collectionUsage.Length)
                        {
                            collectionUsagePage[depth] = usagePage;
                            collectionUsage[depth] = usageCount > 0 ? (usages[0] & 0xFFFF) : 0;
                        }
                        // Application collection (0x01) with Generic Desktop Mouse (2) or Pointer (1)
                        if (unsignedValue == 0x01 && mouseDepth < 0 && usagePage == 1 && usageCount > 0 &&
                            ((usages[0] & 0xFFFF) == 2 || (usages[0] & 0xFFFF) == 1) && result.ReportBits == 0)
                            mouseDepth = depth;
                        depth++;
                        usageCount = 0; usageMin = usageMax = -1;
                    }
                    else if (tag == 12) // End collection
                    {
                        if (depth > 0) depth--;
                        if (depth == mouseDepth) mouseDepth = -2; // closed: only the first mouse collection counts
                        usageCount = 0; usageMin = usageMax = -1;
                    }
                    else if (tag == 8) // Input
                    {
                        bool constant = (unsignedValue & 1) != 0;
                        bool isVariable = (unsignedValue & 2) != 0;
                        bool relative = (unsignedValue & 4) != 0;
                        int total = reportCount * reportSize;

                        if (current == null || current.Id != reportId)
                        {
                            current = null;
                            for (int s = 0; s < stateCount; s++)
                                if (states[s].Id == reportId) { current = states[s]; break; }
                            if (current == null && stateCount < states.Length)
                            {
                                current = new ReportState { Id = reportId };
                                states[stateCount++] = current;
                            }
                        }

                        if (current != null && !constant && isVariable && mouseDepth >= 0 && reportSize > 0 && reportSize <= 16)
                        {
                            if (usagePage == 9)
                            {
                                if (current.ButtonsBit < 0)
                                {
                                    current.ButtonsBit = current.BitPos;
                                    current.ButtonCount = Math.Min(reportCount * reportSize, 8);
                                }
                            }
                            else
                            {
                                for (int f = 0; f < reportCount; f++)
                                {
                                    int usage = -1;
                                    if (usageCount > 0)
                                        usage = f < usageCount ? usages[f] : usages[usageCount - 1];
                                    else if (usageMin >= 0 && usageMax >= usageMin)
                                        usage = (usagePage << 16) | Math.Min(usageMin + f, usageMax);
                                    if (usage < 0) continue;
                                    int page = usage >> 16;
                                    if (page == 0) page = usagePage;
                                    int id = usage & 0xFFFF;
                                    Field field = new Field { Bit = current.BitPos + f * reportSize, Size = reportSize, Signed = logicalMin < 0 };
                                    if (page == 1 && id == 0x30) { current.X = field; current.HasX = true; if (!relative) current.Absolute = true; }
                                    else if (page == 1 && id == 0x31) { current.Y = field; current.HasY = true; }
                                    else if (page == 1 && id == 0x38) { current.Wheel = field; current.HasWheel = true; }
                                    else if (page == 0x0C && id == 0x238) { current.Pan = field; current.HasPan = true; }
                                }
                            }
                        }
                        if (current != null)
                            current.BitPos += total;
                        usageCount = 0; usageMin = usageMax = -1;
                    }
                    else // Output / Feature
                    {
                        usageCount = 0; usageMin = usageMax = -1;
                    }
                }
            }

            // First report that carries X and Y.
            for (int s = 0; s < stateCount; s++)
            {
                ReportState st = states[s];
                if (!st.HasX || !st.HasY)
                    continue;
                result.UsesReportId = anyReportId;
                result.ReportId = st.Id;
                result.ButtonsBit = st.ButtonsBit; result.ButtonCount = st.ButtonCount;
                result.XBit = st.X.Bit; result.XSize = st.X.Size; result.XSigned = st.X.Signed;
                result.YBit = st.Y.Bit; result.YSize = st.Y.Size; result.YSigned = st.Y.Signed;
                if (st.HasWheel) { result.WheelBit = st.Wheel.Bit; result.WheelSize = st.Wheel.Size; result.WheelSigned = st.Wheel.Signed; }
                if (st.HasPan) { result.PanBit = st.Pan.Bit; result.PanSize = st.Pan.Size; result.PanSigned = st.Pan.Signed; }
                result.Absolute = st.Absolute;
                result.ReportBits = st.BitPos;
                int maxBit = 0;
                if (st.ButtonsBit >= 0) maxBit = Math.Max(maxBit, st.ButtonsBit + st.ButtonCount);
                maxBit = Math.Max(maxBit, st.X.Bit + st.X.Size);
                maxBit = Math.Max(maxBit, st.Y.Bit + st.Y.Size);
                if (st.HasWheel) maxBit = Math.Max(maxBit, st.Wheel.Bit + st.Wheel.Size);
                if (st.HasPan) maxBit = Math.Max(maxBit, st.Pan.Bit + st.Pan.Size);
                result.MinReportBytes = (maxBit + 7) / 8 + (anyReportId ? 1 : 0);
                result.Valid = !result.Absolute;
                return;
            }
        }

        /// <summary>Reads a little-endian bit field from a report (the id byte, if any, already skipped by the caller's offset).</summary>
        public static int ReadField(ReadOnlySpan<byte> report, int bitOffset, int size, bool isSigned)
        {
            if (size <= 0 || size > 24 || bitOffset < 0 || (bitOffset + size + 7) / 8 > report.Length)
                return 0;
            int value = 0;
            for (int b = 0; b < size; b++)
            {
                int bit = bitOffset + b;
                if ((report[bit >> 3] & (1 << (bit & 7))) != 0)
                    value |= 1 << b;
            }
            if (isSigned && (value & (1 << (size - 1))) != 0)
                value |= -1 << size;
            return value;
        }
    }
}
