#nullable disable
using System;

namespace ZonderqOS.Web
{
    /// <summary>Contextual metrics needed to resolve CSS lengths and percentages to pixels.</summary>
    public struct CssLengthContext
    {
        public float FontPx;
        public float RootFontPx;
        public int ViewportW;
        public int ViewportH;
        public int PercentBasis;

        public CssLengthContext(float fontPx, float rootFontPx, int viewportW, int viewportH, int percentBasis)
        {
            FontPx = fontPx;
            RootFontPx = rootFontPx;
            ViewportW = viewportW;
            ViewportH = viewportH;
            PercentBasis = percentBasis;
        }

        public static CssLengthContext Default => new CssLengthContext(16f, 16f, 1280, 720, -1);
    }

    /// <summary>CSS box-model length resolution, shorthand side expansion, and border-box sizing helpers.</summary>
    public static class CssBoxModelHelper
    {
        /// <summary>
        /// Resolves a CSS length value (auto, none, px, em, rem, pt, ex, ch, vw, vh, vmin, vmax, %,
        /// and calc/min/max/clamp expressions) into pixels, returning <paramref name="fallback"/> when
        /// the input is empty, auto/none, or cannot be resolved in the given context.
        /// </summary>
        public static int ResolveLength(string raw, CssLengthContext ctx, int fallback = 0)
        {
            if (string.IsNullOrEmpty(raw)) return fallback;
            return ResolveLengthSpan(raw.AsSpan(), ctx, fallback);
        }

        /// <summary>Attempts to resolve a CSS length into pixels; returns false for auto, none, or invalid values.</summary>
        public static bool TryResolveLength(string raw, CssLengthContext ctx, out int px)
        {
            px = 0;
            if (string.IsNullOrEmpty(raw)) return false;
            return TryResolveLengthSpan(raw.AsSpan(), ctx, out px);
        }

        /// <summary>
        /// Expands a 1-to-4 value CSS box shorthand (margin, padding, border-width) into
        /// top, right, bottom, and left pixel values without allocating split arrays.
        /// </summary>
        public static void ResolveBoxSides(string raw, CssLengthContext ctx, out int top, out int right, out int bottom, out int left)
        {
            top = 0;
            right = 0;
            bottom = 0;
            left = 0;
            if (string.IsNullOrEmpty(raw)) return;

            ReadOnlySpan<char> s = raw.AsSpan();
            int level = 0;
            int tokenStart = -1;
            int s0 = 0, l0 = 0, s1 = 0, l1 = 0, s2 = 0, l2 = 0, s3 = 0, l3 = 0;
            int count = 0;

            for (int i = 0; i <= s.Length; i++)
            {
                bool isEnd = i == s.Length;
                char c = isEnd ? ' ' : s[i];
                if (!isEnd)
                {
                    if (c == '(' || c == '[') level++;
                    else if ((c == ')' || c == ']') && level > 0) level--;
                }

                bool isWs = isEnd || (level == 0 && char.IsWhiteSpace(c));
                if (isWs)
                {
                    if (tokenStart >= 0)
                    {
                        int len = i - tokenStart;
                        switch (count)
                        {
                            case 0: s0 = tokenStart; l0 = len; break;
                            case 1: s1 = tokenStart; l1 = len; break;
                            case 2: s2 = tokenStart; l2 = len; break;
                            case 3: s3 = tokenStart; l3 = len; break;
                        }
                        count++;
                        tokenStart = -1;
                        if (count >= 4) break;
                    }
                }
                else if (tokenStart < 0)
                {
                    tokenStart = i;
                }
            }

            switch (count)
            {
                case 0:
                    return;
                case 1:
                {
                    int v0 = ResolveLengthSpan(s.Slice(s0, l0), ctx, 0);
                    top = v0; right = v0; bottom = v0; left = v0;
                    return;
                }
                case 2:
                {
                    int v0 = ResolveLengthSpan(s.Slice(s0, l0), ctx, 0);
                    int v1 = ResolveLengthSpan(s.Slice(s1, l1), ctx, 0);
                    top = v0; bottom = v0; right = v1; left = v1;
                    return;
                }
                case 3:
                    top = ResolveLengthSpan(s.Slice(s0, l0), ctx, 0);
                    right = ResolveLengthSpan(s.Slice(s1, l1), ctx, 0);
                    bottom = ResolveLengthSpan(s.Slice(s2, l2), ctx, 0);
                    left = right;
                    return;
                default:
                    top = ResolveLengthSpan(s.Slice(s0, l0), ctx, 0);
                    right = ResolveLengthSpan(s.Slice(s1, l1), ctx, 0);
                    bottom = ResolveLengthSpan(s.Slice(s2, l2), ctx, 0);
                    left = ResolveLengthSpan(s.Slice(s3, l3), ctx, 0);
                    return;
            }
        }

        /// <summary>
        /// Computes the outer border-box width from a specified CSS width, box-sizing mode,
        /// padding, border widths, and min/max constraints. Returns -1 when <paramref name="specifiedW"/> is negative (auto).
        /// </summary>
        public static int ComputeBorderBoxWidth(
            int specifiedW, bool borderBox,
            int padL, int padR, int borderL, int borderR,
            int minW, int maxW)
            => ComputeBorderBoxDimension(specifiedW, borderBox, padL, padR, borderL, borderR, minW, maxW);

        /// <summary>
        /// Computes the outer border-box height from a specified CSS height, box-sizing mode,
        /// padding, border widths, and min/max constraints. Returns -1 when <paramref name="specifiedH"/> is negative (auto).
        /// </summary>
        public static int ComputeBorderBoxHeight(
            int specifiedH, bool borderBox,
            int padT, int padB, int borderT, int borderB,
            int minH, int maxH)
            => ComputeBorderBoxDimension(specifiedH, borderBox, padT, padB, borderT, borderB, minH, maxH);

        /// <summary>
        /// Clamps a dimension to non-negative bounds; negative <paramref name="minVal"/> or
        /// <paramref name="maxVal"/> indicates an unset constraint, and <paramref name="minVal"/> takes precedence over <paramref name="maxVal"/>.
        /// </summary>
        public static int ClampDimension(int value, int minVal, int maxVal)
        {
            if (value < 0) value = 0;
            if (maxVal >= 0 && value > maxVal) value = maxVal;
            if (minVal >= 0 && value < minVal) value = minVal;
            return value;
        }

        private static int ComputeBorderBoxDimension(
            int specified, bool borderBox,
            int padStart, int padEnd, int borderStart, int borderEnd,
            int minVal, int maxVal)
        {
            if (specified < 0) return -1;
            int extras = Math.Max(0, padStart) + Math.Max(0, padEnd) + Math.Max(0, borderStart) + Math.Max(0, borderEnd);
            if (borderBox)
            {
                int clamped = ClampDimension(specified, minVal, maxVal);
                return Math.Max(clamped, extras);
            }
            int content = ClampDimension(specified, minVal, maxVal);
            return content + extras;
        }

        private static int ResolveLengthSpan(ReadOnlySpan<char> raw, CssLengthContext ctx, int fallback)
            => TryResolveLengthSpan(raw, ctx, out int px) ? px : fallback;

        private static bool TryResolveLengthSpan(ReadOnlySpan<char> raw, CssLengthContext ctx, out int px)
        {
            px = 0;
            ReadOnlySpan<char> v = raw.Trim();
            if (v.IsEmpty) return false;
            if (v.Equals("auto".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                v.Equals("none".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return false;

            float fontPx = ctx.FontPx > 0f ? ctx.FontPx : 16f;
            float rootPx = ctx.RootFontPx > 0f ? ctx.RootFontPx : 16f;
            int vw = ctx.ViewportW == 0 ? 1280 : ctx.ViewportW;
            int vh = ctx.ViewportH == 0 ? 720 : ctx.ViewportH;
            return CssLen.TryPx(v, fontPx, rootPx, ctx.PercentBasis, vw, vh, out px);
        }
    }
}
