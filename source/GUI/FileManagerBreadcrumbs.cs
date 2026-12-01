using System;

namespace ZonderqOS.GUI
{
    public readonly struct BreadcrumbSegment
    {
        public readonly string Label;
        public readonly string FullPath;
        public readonly bool IsEllipsis;

        public BreadcrumbSegment(string label, string fullPath, bool isEllipsis)
        {
            Label = label ?? string.Empty;
            FullPath = fullPath ?? "/";
            IsEllipsis = isEllipsis;
        }
    }

    public static class FileManagerBreadcrumbs
    {
        public const int MaxSegments = 24;

        public static int BuildSegments(string path, BreadcrumbSegment[] buffer)
        {
            if (buffer == null || buffer.Length == 0)
                return 0;

            buffer[0] = new BreadcrumbSegment("Root", "/", false);
            int count = 1;

            if (string.IsNullOrWhiteSpace(path))
                return count;

            string normalized = path.IndexOf('\\') >= 0 ? path.Replace('\\', '/') : path;
            int len = normalized.Length;
            int pos = 0;

            while (pos < len && count < buffer.Length)
            {
                while (pos < len && normalized[pos] == '/')
                    pos++;
                if (pos >= len)
                    break;

                int segStart = pos;
                while (pos < len && normalized[pos] != '/')
                    pos++;

                int segLen = pos - segStart;
                if (segLen <= 0)
                    continue;

                string label = normalized.Substring(segStart, segLen);
                string parent = buffer[count - 1].FullPath;
                string full = parent == "/" ? ("/" + label) : (parent + "/" + label);
                buffer[count++] = new BreadcrumbSegment(label, full, false);
            }

            return count;
        }

        public static int MeasurePillWidth(string label, int charWidth, int pillPadding, int minWidth, int maxWidth)
        {
            int len = string.IsNullOrEmpty(label) ? 1 : label.Length;
            int raw = len * Math.Max(4, charWidth) + Math.Max(4, pillPadding * 2);
            if (raw < minWidth)
                raw = minWidth;
            if (maxWidth > 0 && raw > maxWidth)
                raw = maxWidth;
            return raw;
        }

        public static int ComputeVisibleLayout(
            BreadcrumbSegment[] segments,
            int count,
            int availableWidth,
            int charWidth,
            int pillPadding,
            int sepWidth,
            BreadcrumbSegment[] visibleOut,
            int[] xOut,
            int[] widthOut)
        {
            if (segments == null || visibleOut == null || xOut == null || widthOut == null ||
                count <= 0 || availableWidth <= 24)
                return 0;

            int cap = Math.Min(visibleOut.Length, Math.Min(xOut.Length, widthOut.Length));
            if (cap <= 0)
                return 0;

            int clampedCount = Math.Min(count, segments.Length);
            int maxPillW = Math.Max(44, Math.Min(156, availableWidth));

            // Fast path: check if all segments fit directly.
            int totalW = 0;
            for (int i = 0; i < clampedCount; i++)
            {
                if (i > 0)
                    totalW += sepWidth;
                totalW += MeasurePillWidth(segments[i].Label, charWidth, pillPadding, 34, maxPillW);
            }

            if (totalW <= availableWidth && clampedCount <= cap)
            {
                int cx = 0;
                for (int i = 0; i < clampedCount; i++)
                {
                    int w = MeasurePillWidth(segments[i].Label, charWidth, pillPadding, 34, maxPillW);
                    visibleOut[i] = segments[i];
                    xOut[i] = cx;
                    widthOut[i] = w;
                    cx += w + sepWidth;
                }
                return clampedCount;
            }

            // Truncated path: always keep Root + "..." + as many trailing segments as fit.
            if (clampedCount == 1 || cap == 1)
            {
                int w = Math.Min(availableWidth, MeasurePillWidth(segments[0].Label, charWidth, pillPadding, 30, maxPillW));
                visibleOut[0] = segments[0];
                xOut[0] = 0;
                widthOut[0] = w;
                return 1;
            }

            int rootW = MeasurePillWidth(segments[0].Label, charWidth, pillPadding, 34, Math.Min(72, availableWidth / 3));
            int ellipsisW = MeasurePillWidth("...", charWidth, pillPadding - 2, 24, 34);
            int lastIdx = clampedCount - 1;
            int used = rootW + sepWidth + ellipsisW;

            // Always try to fit the last segment; add preceding segments while room remains.
            int tailStart = lastIdx;
            int tailWidth = MeasurePillWidth(segments[lastIdx].Label, charWidth, pillPadding, 38, Math.Max(38, availableWidth - used - sepWidth));
            if (used + sepWidth + tailWidth > availableWidth)
            {
                // Very narrow: only show the current folder pill clamped to availableWidth.
                int onlyW = Math.Min(availableWidth, MeasurePillWidth(segments[lastIdx].Label, charWidth, pillPadding, 28, availableWidth));
                visibleOut[0] = segments[lastIdx];
                xOut[0] = 0;
                widthOut[0] = onlyW;
                return 1;
            }

            used += sepWidth + tailWidth;
            int slotsUsed = 3; // Root + "..." + last
            while (tailStart > 1 && slotsUsed < cap)
            {
                int prevW = MeasurePillWidth(segments[tailStart - 1].Label, charWidth, pillPadding, 34, maxPillW);
                if (used + sepWidth + prevW > availableWidth)
                    break;
                used += sepWidth + prevW;
                tailStart--;
                slotsUsed++;
            }

            int outCount = 0;
            int drawX = 0;

            visibleOut[outCount] = segments[0];
            xOut[outCount] = drawX;
            widthOut[outCount] = rootW;
            drawX += rootW + sepWidth;
            outCount++;

            if (tailStart > 1 && outCount < cap)
            {
                string parentPath = segments[tailStart - 1].FullPath;
                visibleOut[outCount] = new BreadcrumbSegment("...", parentPath, true);
                xOut[outCount] = drawX;
                widthOut[outCount] = ellipsisW;
                drawX += ellipsisW + sepWidth;
                outCount++;
            }

            for (int i = tailStart; i < clampedCount && outCount < cap; i++)
            {
                int rem = Math.Max(28, availableWidth - drawX);
                int w = MeasurePillWidth(segments[i].Label, charWidth, pillPadding, 34, Math.Min(maxPillW, rem));
                visibleOut[outCount] = segments[i];
                xOut[outCount] = drawX;
                widthOut[outCount] = w;
                drawX += w + sepWidth;
                outCount++;
            }

            return outCount;
        }
    }
}
