#nullable disable
using System;
using System.Collections.Generic;

namespace ZonderqOS.Web
{
    /// <summary>CSS <c>position</c> property modes.</summary>
    public enum WebPositionMode : byte
    {
        Static = 0,
        Relative = 1,
        Absolute = 2,
        Fixed = 3,
        Sticky = 4
    }

    /// <summary>Resolved CSS positioning mode, inset offsets (px), and z-index for an element.</summary>
    public struct WebPositionOffsets
    {
        public int Top;
        public int Right;
        public int Bottom;
        public int Left;
        public int ZIndex;
        public bool HasTop;
        public bool HasRight;
        public bool HasBottom;
        public bool HasLeft;
        public bool HasZIndex;
        public WebPositionMode Mode;

        /// <summary>Effective z-index (<c>0</c> when <see cref="HasZIndex"/> is false / <c>auto</c>).</summary>
        public readonly int EffectiveZIndex => HasZIndex ? ZIndex : 0;

        /// <summary>True when this element establishes a new CSS stacking context via positioning.</summary>
        public readonly bool EstablishesStackingContext =>
            Mode == WebPositionMode.Fixed ||
            Mode == WebPositionMode.Sticky ||
            ((Mode == WebPositionMode.Relative || Mode == WebPositionMode.Absolute) && HasZIndex);
    }

    /// <summary>
    /// Represents a positioned element's emitted <c>WebBox</c> and <c>WebLine</c> ranges,
    /// its containing block bounds, sticky clamping bounds, stacking z-index, and child layers.
    /// </summary>
    public sealed class WebPositionedLayer
    {
        public int BoxStart;
        public int BoxEnd;
        public int LineStart;
        public int LineEnd;

        public int ZIndex;
        public bool HasZIndex;
        public WebPositionMode Mode;

        public int ContainingX;
        public int ContainingY;
        public int ContainingW;
        public int ContainingH;

        public int StickyTop;
        public int StickyBottom;
        public bool HasStickyTop;
        public bool HasStickyBottom;

        public int NormalY;
        public int BoxH;

        public readonly List<WebPositionedLayer> Children = new List<WebPositionedLayer>();

        /// <summary>Number of emitted boxes in this layer (<c>BoxEnd - BoxStart</c>, clamped to >= 0).</summary>
        public int BoxCount => BoxEnd > BoxStart ? BoxEnd - BoxStart : 0;

        /// <summary>Number of emitted lines in this layer (<c>LineEnd - LineStart</c>, clamped to >= 0).</summary>
        public int LineCount => LineEnd > LineStart ? LineEnd - LineStart : 0;

        /// <summary>Adds a child positioned layer if non-null.</summary>
        public void AddChild(WebPositionedLayer child)
        {
            if (child != null)
                Children.Add(child);
        }

        /// <summary>Resets all fields and clears child layers so the instance can be reused without allocations.</summary>
        public void Reset()
        {
            BoxStart = 0;
            BoxEnd = 0;
            LineStart = 0;
            LineEnd = 0;
            ZIndex = 0;
            HasZIndex = false;
            Mode = WebPositionMode.Static;
            ContainingX = 0;
            ContainingY = 0;
            ContainingW = 0;
            ContainingH = 0;
            StickyTop = 0;
            StickyBottom = 0;
            HasStickyTop = false;
            HasStickyBottom = false;
            NormalY = 0;
            BoxH = 0;
            Children.Clear();
        }
    }

    /// <summary>
    /// Low-allocation helpers for CSS <c>position</c> parsing, relative/absolute/sticky offset resolution,
    /// and stable stacking-context layer ordering.
    /// </summary>
    public static class WebPositionHelper
    {
        private const int InsertionSortThreshold = 64;
        private const int MergeRunSize = 16;
        private const int MaxStackingDepth = 256;

        /// <summary>
        /// Parses a CSS <c>position</c> keyword (<c>static</c>, <c>relative</c>, <c>absolute</c>,
        /// <c>fixed</c>, <c>sticky</c>, <c>-webkit-sticky</c>), returning <see cref="WebPositionMode.Static"/>
        /// for null, empty, or unrecognized values.
        /// </summary>
        public static WebPositionMode ParsePositionMode(string value)
        {
            if (string.IsNullOrEmpty(value))
                return WebPositionMode.Static;

            ReadOnlySpan<char> s = value.AsSpan().Trim();
            if (s.IsEmpty)
                return WebPositionMode.Static;

            if (s.Equals("relative".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return WebPositionMode.Relative;
            if (s.Equals("absolute".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return WebPositionMode.Absolute;
            if (s.Equals("fixed".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return WebPositionMode.Fixed;
            if (s.Equals("sticky".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                s.Equals("-webkit-sticky".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return WebPositionMode.Sticky;

            return WebPositionMode.Static;
        }

        /// <summary>
        /// Parses a CSS <c>z-index</c> integer value without heap allocations.
        /// Returns false for <c>auto</c>, keywords, or invalid numbers.
        /// </summary>
        public static bool TryParseZIndex(string value, out int zIndex)
        {
            zIndex = 0;
            if (string.IsNullOrEmpty(value))
                return false;

            ReadOnlySpan<char> s = value.AsSpan().Trim();
            if (s.IsEmpty)
                return false;

            bool negative = false;
            int idx = 0;
            if (s[0] == '-')
            {
                negative = true;
                idx = 1;
            }
            else if (s[0] == '+')
            {
                idx = 1;
            }

            if (idx >= s.Length)
                return false;

            long acc = 0;
            for (; idx < s.Length; idx++)
            {
                char c = s[idx];
                if (c < '0' || c > '9')
                    return false;
                acc = acc * 10 + (c - '0');
                if (negative)
                {
                    if (-acc <= int.MinValue)
                    {
                        zIndex = int.MinValue;
                        return true;
                    }
                }
                else if (acc >= int.MaxValue)
                {
                    zIndex = int.MaxValue;
                    return true;
                }
            }

            zIndex = negative ? (int)-acc : (int)acc;
            return true;
        }

        /// <summary>
        /// Resolves CSS <c>position: relative</c> visual displacement (<paramref name="dx"/>, <paramref name="dy"/>).
        /// Per CSS 2.1 §9.4.3 (LTR), <c>left</c> takes precedence over <c>right</c> and <c>top</c> over <c>bottom</c>.
        /// </summary>
        public static void ResolveRelativeOffset(
            WebPositionOffsets off,
            int containingW,
            int containingH,
            out int dx,
            out int dy)
        {
            _ = containingW;
            _ = containingH;

            if (off.HasLeft)
                dx = off.Left;
            else if (off.HasRight)
                dx = -off.Right;
            else
                dx = 0;

            if (off.HasTop)
                dy = off.Top;
            else if (off.HasBottom)
                dy = -off.Bottom;
            else
                dy = 0;
        }

        /// <summary>
        /// Resolves position and size for an absolutely or fixed positioned box relative to its containing block
        /// (<paramref name="cbX"/>, <paramref name="cbY"/>, <paramref name="cbW"/>, <paramref name="cbH"/>).
        /// When opposite insets are both set, the box stretches across the containing block; otherwise
        /// <paramref name="intrinsicW"/> / <paramref name="intrinsicH"/> supplies the auto dimension.
        /// </summary>
        public static void ResolveAbsoluteBox(
            WebPositionOffsets off,
            int cbX,
            int cbY,
            int cbW,
            int cbH,
            int intrinsicW,
            int intrinsicH,
            out int x,
            out int y,
            out int w,
            out int h)
        {
            int safeCbW = cbW > 0 ? cbW : 0;
            int safeCbH = cbH > 0 ? cbH : 0;
            int safeIntW = intrinsicW > 0 ? intrinsicW : 0;
            int safeIntH = intrinsicH > 0 ? intrinsicH : 0;

            if (off.HasLeft && off.HasRight)
            {
                x = cbX + off.Left;
                int spanW = safeCbW - off.Left - off.Right;
                w = spanW > 0 ? spanW : 0;
            }
            else if (off.HasLeft)
            {
                x = cbX + off.Left;
                w = safeIntW;
            }
            else if (off.HasRight)
            {
                w = safeIntW;
                x = cbX + safeCbW - off.Right - w;
            }
            else
            {
                x = cbX;
                w = safeIntW;
            }

            if (off.HasTop && off.HasBottom)
            {
                y = cbY + off.Top;
                int spanH = safeCbH - off.Top - off.Bottom;
                h = spanH > 0 ? spanH : 0;
            }
            else if (off.HasTop)
            {
                y = cbY + off.Top;
                h = safeIntH;
            }
            else if (off.HasBottom)
            {
                h = safeIntH;
                y = cbY + safeCbH - off.Bottom - h;
            }
            else
            {
                y = cbY;
                h = safeIntH;
            }
        }

        /// <summary>
        /// Computes the effective Y coordinate for a <c>position: sticky</c> box given its normal-flow
        /// <paramref name="normalY"/>, current viewport scroll offset <paramref name="scrollY"/> and height
        /// <paramref name="viewportH"/>, and containing block vertical bounds [<paramref name="cbTop"/>, <paramref name="cbBottom"/>].
        /// </summary>
        public static int ResolveStickyY(
            int normalY,
            int scrollY,
            int viewportH,
            int cbTop,
            int cbBottom,
            int boxH,
            WebPositionOffsets off)
        {
            if (!off.HasTop && !off.HasBottom)
                return normalY;

            int safeBoxH = boxH > 0 ? boxH : 0;
            int safeViewportH = viewportH > 0 ? viewportH : 0;
            int safeCbBottom = cbBottom >= cbTop ? cbBottom : cbTop;

            int y = normalY;

            if (off.HasTop)
            {
                int topLimit = scrollY + off.Top;
                int maxY = safeCbBottom - safeBoxH;
                if (normalY > maxY) maxY = normalY;
                if (y < topLimit)
                    y = topLimit < maxY ? topLimit : maxY;
            }

            if (off.HasBottom)
            {
                int bottomLimit = scrollY + safeViewportH - off.Bottom - safeBoxH;
                if (!off.HasTop || (scrollY + off.Top <= bottomLimit))
                {
                    int minY = normalY < cbTop ? normalY : cbTop;
                    if (y > bottomLimit)
                        y = bottomLimit > minY ? bottomLimit : minY;
                }
            }

            return y;
        }

        /// <summary>
        /// Sorts positioned layers in CSS stacking order (negative z-index, then auto/0, then positive z-index)
        /// using a stable sort that preserves DOM order on ties, and recursively sorts child layers.
        /// Uses zero heap allocations for typical layer counts (&lt;= 64).
        /// </summary>
        public static void SortLayersByStackingOrder(List<WebPositionedLayer> layers)
        {
            SortLayersRecursive(layers, 0);
        }

        private static void SortLayersRecursive(List<WebPositionedLayer> layers, int depth)
        {
            if (layers == null || depth >= MaxStackingDepth)
                return;

            int count = layers.Count;
            if (count > 1 && !IsAlreadySorted(layers, count))
            {
                if (count <= InsertionSortThreshold)
                    InsertionSort(layers, 0, count);
                else
                    MergeSort(layers, count);
            }

            int nextDepth = depth + 1;
            if (nextDepth >= MaxStackingDepth)
                return;

            for (int i = 0; i < count; i++)
            {
                WebPositionedLayer layer = layers[i];
                if (layer != null && layer.Children != null && layer.Children.Count > 0)
                    SortLayersRecursive(layer.Children, nextDepth);
            }
        }

        private static bool IsAlreadySorted(List<WebPositionedLayer> layers, int count)
        {
            int prevZ = GetLayerZIndex(layers[0]);
            for (int i = 1; i < count; i++)
            {
                int curZ = GetLayerZIndex(layers[i]);
                if (curZ < prevZ)
                    return false;
                prevZ = curZ;
            }
            return true;
        }

        private static void InsertionSort(List<WebPositionedLayer> layers, int start, int end)
        {
            for (int i = start + 1; i < end; i++)
            {
                WebPositionedLayer key = layers[i];
                int keyZ = GetLayerZIndex(key);
                int j = i - 1;
                while (j >= start && GetLayerZIndex(layers[j]) > keyZ)
                {
                    layers[j + 1] = layers[j];
                    j--;
                }
                layers[j + 1] = key;
            }
        }

        private static void MergeSort(List<WebPositionedLayer> layers, int count)
        {
            for (int start = 0; start < count; start += MergeRunSize)
            {
                int end = start + MergeRunSize;
                if (end > count) end = count;
                InsertionSort(layers, start, end);
            }

            WebPositionedLayer[] src = new WebPositionedLayer[count];
            WebPositionedLayer[] dst = new WebPositionedLayer[count];
            for (int i = 0; i < count; i++)
                src[i] = layers[i];

            for (int width = MergeRunSize; width < count; width <<= 1)
            {
                int step = width << 1;
                for (int left = 0; left < count; left += step)
                {
                    int mid = left + width;
                    if (mid > count) mid = count;
                    int right = left + step;
                    if (right > count) right = count;

                    if (mid >= right || GetLayerZIndex(src[mid - 1]) <= GetLayerZIndex(src[mid]))
                    {
                        for (int k = left; k < right; k++)
                            dst[k] = src[k];
                        continue;
                    }

                    int i = left;
                    int j = mid;
                    int outIdx = left;
                    while (i < mid && j < right)
                    {
                        if (GetLayerZIndex(src[i]) <= GetLayerZIndex(src[j]))
                            dst[outIdx++] = src[i++];
                        else
                            dst[outIdx++] = src[j++];
                    }
                    while (i < mid)
                        dst[outIdx++] = src[i++];
                    while (j < right)
                        dst[outIdx++] = src[j++];
                }

                WebPositionedLayer[] swap = src;
                src = dst;
                dst = swap;
            }

            for (int i = 0; i < count; i++)
                layers[i] = src[i];
        }

        private static int GetLayerZIndex(WebPositionedLayer layer)
        {
            return layer != null ? layer.ZIndex : 0;
        }
    }
}
