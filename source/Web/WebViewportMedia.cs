#nullable disable
using System;

namespace ZonderqOS.Web
{
    /// <summary>
    /// Parsed responsive viewport configuration from <c>&lt;meta name="viewport" ...&gt;</c>
    /// and current layout viewport dimensions.
    /// </summary>
    public sealed class WebViewportInfo
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public float InitialScale { get; set; } = 1.0f;
        public float MinScale { get; set; } = 0.1f;
        public float MaxScale { get; set; } = 10.0f;
        public bool UserScalable { get; set; } = true;

        public bool IsPortrait => Height > Width;
        public bool IsLandscape => Width >= Height;

        public WebViewportInfo()
        {
        }

        public WebViewportInfo(int width, int height)
        {
            Width = width > 0 ? width : 0;
            Height = height > 0 ? height : 0;
        }

        /// <summary>
        /// Parses a <c>&lt;meta name="viewport" content="..."&gt;</c> attribute string into
        /// a <see cref="WebViewportInfo"/> using zero-allocation span scanning.
        /// </summary>
        public static WebViewportInfo ParseMetaViewport(string content, int defaultW, int defaultH)
        {
            int safeW = defaultW > 0 ? defaultW : 0;
            int safeH = defaultH > 0 ? defaultH : 0;
            var info = new WebViewportInfo(safeW, safeH);

            if (string.IsNullOrWhiteSpace(content))
                return info;

            ReadOnlySpan<char> span = content.AsSpan();
            int i = 0;
            while (i < span.Length)
            {
                int sep = i;
                while (sep < span.Length && span[sep] != ',' && span[sep] != ';')
                    sep++;

                ReadOnlySpan<char> entry = span.Slice(i, sep - i).Trim();
                i = sep + 1;
                if (entry.IsEmpty)
                    continue;

                int eq = entry.IndexOf('=');
                if (eq <= 0)
                    continue;

                ReadOnlySpan<char> key = entry.Slice(0, eq).Trim();
                ReadOnlySpan<char> val = entry.Slice(eq + 1).Trim();
                if (val.IsEmpty)
                    continue;

                if (key.Equals("width".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (val.Equals("device-width".AsSpan(), StringComparison.OrdinalIgnoreCase))
                        info.Width = safeW;
                    else if (val.Equals("device-height".AsSpan(), StringComparison.OrdinalIgnoreCase))
                        info.Width = safeH;
                    else if (TryParseViewportDimension(val, out int w))
                        info.Width = w;
                }
                else if (key.Equals("height".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (val.Equals("device-height".AsSpan(), StringComparison.OrdinalIgnoreCase))
                        info.Height = safeH;
                    else if (val.Equals("device-width".AsSpan(), StringComparison.OrdinalIgnoreCase))
                        info.Height = safeW;
                    else if (TryParseViewportDimension(val, out int h))
                        info.Height = h;
                }
                else if (key.Equals("initial-scale".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (WebMediaEvaluator.TryParseNumber(val, out float s) && s > 0f)
                        info.InitialScale = ClampScale(s);
                }
                else if (key.Equals("minimum-scale".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (WebMediaEvaluator.TryParseNumber(val, out float s) && s > 0f)
                        info.MinScale = ClampScale(s);
                }
                else if (key.Equals("maximum-scale".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (WebMediaEvaluator.TryParseNumber(val, out float s) && s > 0f)
                        info.MaxScale = ClampScale(s);
                }
                else if (key.Equals("user-scalable".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (val.Equals("no".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        val.Equals("false".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        val.Equals("0".AsSpan(), StringComparison.Ordinal))
                    {
                        info.UserScalable = false;
                    }
                    else if (val.Equals("yes".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                             val.Equals("true".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                             val.Equals("1".AsSpan(), StringComparison.Ordinal))
                    {
                        info.UserScalable = true;
                    }
                }
            }

            if (info.MaxScale < info.MinScale)
                info.MaxScale = info.MinScale;
            if (info.InitialScale < info.MinScale)
                info.InitialScale = info.MinScale;
            else if (info.InitialScale > info.MaxScale)
                info.InitialScale = info.MaxScale;

            return info;
        }

        private static bool TryParseViewportDimension(ReadOnlySpan<char> val, out int px)
        {
            px = 0;
            if (val.EndsWith("px".AsSpan(), StringComparison.OrdinalIgnoreCase))
                val = val.Slice(0, val.Length - 2).TrimEnd();

            if (!WebMediaEvaluator.TryParseNumber(val, out float f) || f <= 0f)
                return false;

            if (f < 1f) f = 1f;
            else if (f > 10000f) f = 10000f;
            px = (int)Math.Round(f);
            return true;
        }

        private static float ClampScale(float scale)
        {
            if (scale < 0.1f) return 0.1f;
            if (scale > 10.0f) return 10.0f;
            return scale;
        }
    }

    /// <summary>
    /// Zero-allocation span-based evaluator for CSS <c>@media</c> query lists (Level 3 and Level 4
    /// range syntax) and viewport resize relayout heuristics.
    /// </summary>
    public static class WebMediaEvaluator
    {
        private const float DefaultFontPx = 16.0f;
        private const float Epsilon = 0.001f;

        private enum RangeOp : byte
        {
            None = 0,
            Less = 1,
            LessOrEqual = 2,
            Equal = 3,
            Greater = 4,
            GreaterOrEqual = 5
        }

        /// <summary>
        /// Determines whether a window resize from (<paramref name="prevW"/>, <paramref name="prevH"/>)
        /// to (<paramref name="newW"/>, <paramref name="newH"/>) requires a full document relayout
        /// rather than a simple scroll/viewport re-clamp.
        /// </summary>
        public static bool NeedsRelayout(
            int prevW,
            int prevH,
            int newW,
            int newH,
            bool hasViewportUnits,
            bool hasMediaQueries)
        {
            if (prevW == newW && prevH == newH)
                return false;
            if (prevW != newW)
                return true;
            return hasViewportUnits || hasMediaQueries;
        }

        /// <summary>Evaluates a <c>@media</c> query string against the given viewport dimensions.</summary>
        public static bool Evaluate(string mediaQuery, int viewportW, int viewportH)
        {
            if (string.IsNullOrWhiteSpace(mediaQuery))
                return true;
            return Evaluate(mediaQuery.AsSpan(), viewportW, viewportH);
        }

        /// <summary>Evaluates a <c>@media</c> query string against a <see cref="WebViewportInfo"/>.</summary>
        public static bool Evaluate(string mediaQuery, WebViewportInfo viewport)
        {
            int vw = viewport != null ? viewport.Width : 1280;
            int vh = viewport != null ? viewport.Height : 720;
            return Evaluate(mediaQuery, vw, vh);
        }

        /// <summary>Evaluates a <c>@media</c> query span without heap allocations.</summary>
        public static bool Evaluate(ReadOnlySpan<char> mediaQuery, int viewportW, int viewportH)
        {
            int vw = viewportW > 0 ? viewportW : 0;
            int vh = viewportH > 0 ? viewportH : 0;

            ReadOnlySpan<char> q = mediaQuery.Trim();
            if (q.IsEmpty)
                return true;

            if (q.Length >= 6 && q.Slice(0, 6).Equals("@media".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                if (q.Length == 6)
                    return true;
                char next = q[6];
                if (char.IsWhiteSpace(next) || next == '(' || next == ',')
                {
                    q = q.Slice(6).Trim();
                    if (q.IsEmpty)
                        return true;
                }
            }

            int depth = 0;
            int start = 0;
            for (int i = 0; i <= q.Length; i++)
            {
                bool isEnd = i == q.Length;
                if (!isEnd)
                {
                    char c = q[i];
                    if (c == '(') { depth++; continue; }
                    if (c == ')') { if (depth > 0) depth--; continue; }
                    if (c != ',' || depth != 0) continue;
                }

                ReadOnlySpan<char> part = q.Slice(start, i - start).Trim();
                if (!part.IsEmpty && EvaluateSingleQuery(part, vw, vh))
                    return true;
                start = i + 1;
            }

            return false;
        }

        private static bool EvaluateSingleQuery(ReadOnlySpan<char> q, int vw, int vh)
        {
            int pos = 0;
            bool negateAll = false;
            bool hadOnly = false;

            if (TryConsumeKeyword(q, ref pos, "not".AsSpan(), allowParenFollow: true))
            {
                negateAll = true;
                SkipWhitespace(q, ref pos);
                if (pos >= q.Length) return false;
            }
            else if (TryConsumeKeyword(q, ref pos, "only".AsSpan(), allowParenFollow: false))
            {
                hadOnly = true;
                SkipWhitespace(q, ref pos);
                if (pos >= q.Length) return false;
            }

            if (q[pos] == '(' || (!hadOnly && PeekKeyword(q, pos, "not".AsSpan(), allowParenFollow: true)))
            {
                if (hadOnly)
                    return false;
                if (!TryEvalOr(q, ref pos, vw, vh, out bool cond))
                    return false;
                SkipWhitespace(q, ref pos);
                if (pos < q.Length)
                    return false;
                return negateAll ? !cond : cond;
            }

            ReadOnlySpan<char> mediaType = ReadIdentifier(q, ref pos);
            if (mediaType.IsEmpty ||
                mediaType.Equals("and".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                mediaType.Equals("or".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bool typeMatches =
                mediaType.Equals("screen".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                mediaType.Equals("all".AsSpan(), StringComparison.OrdinalIgnoreCase);

            SkipWhitespace(q, ref pos);
            if (pos >= q.Length)
                return negateAll ? !typeMatches : typeMatches;

            if (!TryConsumeKeyword(q, ref pos, "and".AsSpan(), allowParenFollow: true))
                return false;

            SkipWhitespace(q, ref pos);
            if (pos >= q.Length)
                return false;

            if (!TryEvalOr(q, ref pos, vw, vh, out bool rest))
                return false;

            SkipWhitespace(q, ref pos);
            if (pos < q.Length)
                return false;

            bool result = typeMatches && rest;
            return negateAll ? !result : result;
        }

        private static bool TryEvalOr(ReadOnlySpan<char> q, ref int pos, int vw, int vh, out bool result)
        {
            if (!TryEvalAnd(q, ref pos, vw, vh, out result))
                return false;

            while (true)
            {
                int saved = pos;
                SkipWhitespace(q, ref pos);
                if (TryConsumeKeyword(q, ref pos, "or".AsSpan(), allowParenFollow: true))
                {
                    SkipWhitespace(q, ref pos);
                    if (!TryEvalAnd(q, ref pos, vw, vh, out bool rhs))
                        return false;
                    result = result || rhs;
                }
                else
                {
                    pos = saved;
                    break;
                }
            }

            return true;
        }

        private static bool TryEvalAnd(ReadOnlySpan<char> q, ref int pos, int vw, int vh, out bool result)
        {
            if (!TryEvalPrimary(q, ref pos, vw, vh, out result))
                return false;

            while (true)
            {
                int saved = pos;
                SkipWhitespace(q, ref pos);
                if (TryConsumeKeyword(q, ref pos, "and".AsSpan(), allowParenFollow: true))
                {
                    SkipWhitespace(q, ref pos);
                    if (!TryEvalPrimary(q, ref pos, vw, vh, out bool rhs))
                        return false;
                    result = result && rhs;
                }
                else
                {
                    pos = saved;
                    break;
                }
            }

            return true;
        }

        private static bool TryEvalPrimary(ReadOnlySpan<char> q, ref int pos, int vw, int vh, out bool result)
        {
            result = false;
            SkipWhitespace(q, ref pos);
            if (pos >= q.Length)
                return false;

            bool negate = false;
            if (TryConsumeKeyword(q, ref pos, "not".AsSpan(), allowParenFollow: true))
            {
                negate = true;
                SkipWhitespace(q, ref pos);
                if (pos >= q.Length)
                    return false;
            }

            if (q[pos] != '(')
                return false;

            int closeIdx = FindMatchingParen(q, pos);
            if (closeIdx < 0)
                return false;

            ReadOnlySpan<char> inner = q.Slice(pos + 1, closeIdx - pos - 1).Trim();
            pos = closeIdx + 1;

            if (inner.IsEmpty)
                return false;

            bool innerResult;
            if (inner[0] == '(' || PeekKeyword(inner, 0, "not".AsSpan(), allowParenFollow: true))
            {
                int innerPos = 0;
                if (!TryEvalOr(inner, ref innerPos, vw, vh, out innerResult))
                    return false;
                SkipWhitespace(inner, ref innerPos);
                if (innerPos < inner.Length)
                    return false;
            }
            else
            {
                innerResult = EvaluateFeature(inner, vw, vh);
            }

            result = negate ? !innerResult : innerResult;
            return true;
        }

        private static bool EvaluateFeature(ReadOnlySpan<char> feature, int vw, int vh)
        {
            if (TryFindRangeOperator(feature, 0, out int op1Start, out int op1Len, out RangeOp op1))
                return EvaluateRangeFeature(feature, op1Start, op1Len, op1, vw, vh);

            int colon = feature.IndexOf(':');
            if (colon < 0)
                return EvaluateBooleanFeature(feature, vw, vh);

            ReadOnlySpan<char> name = feature.Slice(0, colon).Trim();
            ReadOnlySpan<char> val = feature.Slice(colon + 1).Trim();
            if (name.IsEmpty || val.IsEmpty)
                return false;

            if (name.Equals("min-width".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return TryParseLengthPx(val, vw, vh, out float px) && vw + Epsilon >= px;

            if (name.Equals("max-width".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return TryParseLengthPx(val, vw, vh, out float px) && vw - Epsilon <= px;

            if (name.Equals("width".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return TryParseLengthPx(val, vw, vh, out float px) && Math.Abs(vw - px) <= Epsilon;

            if (name.Equals("min-height".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return TryParseLengthPx(val, vw, vh, out float px) && vh + Epsilon >= px;

            if (name.Equals("max-height".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return TryParseLengthPx(val, vw, vh, out float px) && vh - Epsilon <= px;

            if (name.Equals("height".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return TryParseLengthPx(val, vw, vh, out float px) && Math.Abs(vh - px) <= Epsilon;

            if (name.Equals("orientation".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                if (val.Equals("portrait".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return vh > vw;
                if (val.Equals("landscape".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return vw >= vh;
                return false;
            }

            if (name.Equals("prefers-color-scheme".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                if (val.Equals("light".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return true;
                if (val.Equals("dark".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return false;
                return false;
            }

            if (name.Equals("min-aspect-ratio".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return vh > 0 && TryParseRatio(val, out float r) && ((float)vw / vh) + 0.0001f >= r;

            if (name.Equals("max-aspect-ratio".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return vh > 0 && TryParseRatio(val, out float r) && ((float)vw / vh) - 0.0001f <= r;

            if (name.Equals("aspect-ratio".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return vh > 0 && TryParseRatio(val, out float r) && Math.Abs(((float)vw / vh) - r) <= 0.001f;

            if (name.Equals("forced-colors".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("inverted-colors".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return val.Equals("none".AsSpan(), StringComparison.OrdinalIgnoreCase);
            }

            if (name.Equals("prefers-reduced-motion".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return val.Equals("no-preference".AsSpan(), StringComparison.OrdinalIgnoreCase);

            if (name.Equals("hover".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("any-hover".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return val.Equals("hover".AsSpan(), StringComparison.OrdinalIgnoreCase);
            }

            if (name.Equals("pointer".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("any-pointer".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return val.Equals("fine".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                       val.Equals("coarse".AsSpan(), StringComparison.OrdinalIgnoreCase);
            }

            if (name.Equals("min-resolution".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("-webkit-min-device-pixel-ratio".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return TryParseResolutionDppx(val, out float dppx) && 1.0f + Epsilon >= dppx;
            }

            if (name.Equals("max-resolution".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("-webkit-max-device-pixel-ratio".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return TryParseResolutionDppx(val, out float dppx) && 1.0f - Epsilon <= dppx;
            }

            return false;
        }

        private static bool EvaluateBooleanFeature(ReadOnlySpan<char> name, int vw, int vh)
        {
            if (name.Equals("width".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return vw > 0;
            if (name.Equals("height".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return vh > 0;
            if (name.Equals("color".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("orientation".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("prefers-color-scheme".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("hover".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("any-hover".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("pointer".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("any-pointer".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        private static bool EvaluateRangeFeature(
            ReadOnlySpan<char> feature,
            int op1Start,
            int op1Len,
            RangeOp op1,
            int vw,
            int vh)
        {
            ReadOnlySpan<char> left = feature.Slice(0, op1Start).Trim();
            int restStart = op1Start + op1Len;
            if (left.IsEmpty || restStart >= feature.Length)
                return false;

            if (TryFindRangeOperator(feature, restStart, out int op2Start, out int op2Len, out RangeOp op2))
            {
                ReadOnlySpan<char> mid = feature.Slice(restStart, op2Start - restStart).Trim();
                ReadOnlySpan<char> right = feature.Slice(op2Start + op2Len).Trim();
                if (mid.IsEmpty || right.IsEmpty)
                    return false;

                // Level 4 interval ranges require operators pointing the same direction.
                bool bothAsc = (op1 == RangeOp.Less || op1 == RangeOp.LessOrEqual) &&
                               (op2 == RangeOp.Less || op2 == RangeOp.LessOrEqual);
                bool bothDesc = (op1 == RangeOp.Greater || op1 == RangeOp.GreaterOrEqual) &&
                                (op2 == RangeOp.Greater || op2 == RangeOp.GreaterOrEqual);
                if (!bothAsc && !bothDesc)
                    return false;

                if (!TryResolveFeatureAndValue(mid, left, vw, vh, out float actual, out float v1))
                    return false;
                if (!TryResolveFeatureAndValue(mid, right, vw, vh, out _, out float v2))
                    return false;

                return CompareFloat(v1, op1, actual) && CompareFloat(actual, op2, v2);
            }
            else
            {
                ReadOnlySpan<char> right = feature.Slice(restStart).Trim();
                if (right.IsEmpty)
                    return false;

                if (TryResolveFeatureAndValue(left, right, vw, vh, out float actual, out float val))
                    return CompareFloat(actual, op1, val);

                if (TryResolveFeatureAndValue(right, left, vw, vh, out actual, out val))
                    return CompareFloat(val, op1, actual);

                return false;
            }
        }

        private static bool TryResolveFeatureAndValue(
            ReadOnlySpan<char> featureName,
            ReadOnlySpan<char> rawValue,
            int vw,
            int vh,
            out float actual,
            out float target)
        {
            actual = 0f;
            target = 0f;

            if (featureName.Equals("width".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                actual = vw;
                return TryParseLengthPx(rawValue, vw, vh, out target);
            }

            if (featureName.Equals("height".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                actual = vh;
                return TryParseLengthPx(rawValue, vw, vh, out target);
            }

            if (featureName.Equals("aspect-ratio".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                if (vh <= 0) return false;
                actual = (float)vw / vh;
                return TryParseRatio(rawValue, out target);
            }

            return false;
        }

        private static bool CompareFloat(float lhs, RangeOp op, float rhs)
        {
            switch (op)
            {
                case RangeOp.Less: return lhs < rhs - Epsilon;
                case RangeOp.LessOrEqual: return lhs <= rhs + Epsilon;
                case RangeOp.Equal: return Math.Abs(lhs - rhs) <= Epsilon;
                case RangeOp.Greater: return lhs > rhs + Epsilon;
                case RangeOp.GreaterOrEqual: return lhs >= rhs - Epsilon;
                default: return false;
            }
        }

        private static bool TryFindRangeOperator(
            ReadOnlySpan<char> s,
            int startIndex,
            out int opStart,
            out int opLen,
            out RangeOp op)
        {
            for (int i = startIndex; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '<')
                {
                    opStart = i;
                    if (i + 1 < s.Length && s[i + 1] == '=')
                    {
                        opLen = 2;
                        op = RangeOp.LessOrEqual;
                    }
                    else
                    {
                        opLen = 1;
                        op = RangeOp.Less;
                    }
                    return true;
                }
                if (c == '>')
                {
                    opStart = i;
                    if (i + 1 < s.Length && s[i + 1] == '=')
                    {
                        opLen = 2;
                        op = RangeOp.GreaterOrEqual;
                    }
                    else
                    {
                        opLen = 1;
                        op = RangeOp.Greater;
                    }
                    return true;
                }
                if (c == '=')
                {
                    opStart = i;
                    opLen = 1;
                    op = RangeOp.Equal;
                    return true;
                }
            }

            opStart = -1;
            opLen = 0;
            op = RangeOp.None;
            return false;
        }

        private static bool TryParseLengthPx(ReadOnlySpan<char> s, int vw, int vh, out float px)
        {
            px = 0f;
            s = s.Trim();
            if (s.IsEmpty)
                return false;

            int unitStart = s.Length;
            while (unitStart > 0 && (char.IsLetter(s[unitStart - 1]) || s[unitStart - 1] == '%'))
                unitStart--;

            ReadOnlySpan<char> numSpan = s.Slice(0, unitStart).Trim();
            ReadOnlySpan<char> unit = s.Slice(unitStart);
            if (!TryParseNumber(numSpan, out float n))
                return false;

            if (unit.IsEmpty)
            {
                if (n == 0f) { px = 0f; return true; }
                return false;
            }

            if (unit.Equals("px".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n; return true; }
            if (unit.Equals("em".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                unit.Equals("rem".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                unit.Equals("pc".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                px = n * DefaultFontPx;
                return true;
            }
            if (unit.Equals("pt".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n * (96f / 72f); return true; }
            if (unit.Equals("in".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n * 96f; return true; }
            if (unit.Equals("cm".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n * (96f / 2.54f); return true; }
            if (unit.Equals("mm".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n * (96f / 25.4f); return true; }
            if (unit.Equals("q".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n * (96f / 101.6f); return true; }
            if (unit.Equals("ex".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                unit.Equals("ch".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                px = n * (DefaultFontPx * 0.5f);
                return true;
            }
            if (unit.Equals("vw".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n * vw / 100f; return true; }
            if (unit.Equals("vh".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n * vh / 100f; return true; }
            if (unit.Equals("vmin".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n * Math.Min(vw, vh) / 100f; return true; }
            if (unit.Equals("vmax".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n * Math.Max(vw, vh) / 100f; return true; }

            return false;
        }

        private static bool TryParseRatio(ReadOnlySpan<char> s, out float ratio)
        {
            ratio = 0f;
            s = s.Trim();
            int slash = s.IndexOf('/');
            if (slash < 0)
                return TryParseNumber(s, out ratio) && ratio > 0f;

            ReadOnlySpan<char> numSpan = s.Slice(0, slash).Trim();
            ReadOnlySpan<char> denSpan = s.Slice(slash + 1).Trim();
            if (!TryParseNumber(numSpan, out float num) || !TryParseNumber(denSpan, out float den))
                return false;
            if (num <= 0f || den <= 0f)
                return false;
            ratio = num / den;
            return true;
        }

        private static bool TryParseResolutionDppx(ReadOnlySpan<char> s, out float dppx)
        {
            dppx = 1.0f;
            s = s.Trim();
            if (s.IsEmpty)
                return false;

            int unitStart = s.Length;
            while (unitStart > 0 && char.IsLetter(s[unitStart - 1]))
                unitStart--;

            ReadOnlySpan<char> numSpan = s.Slice(0, unitStart).Trim();
            ReadOnlySpan<char> unit = s.Slice(unitStart);
            if (!TryParseNumber(numSpan, out float n) || n < 0f)
                return false;

            if (unit.IsEmpty ||
                unit.Equals("dppx".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                unit.Equals("x".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                dppx = n;
                return true;
            }
            if (unit.Equals("dpi".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                dppx = n / 96f;
                return true;
            }
            if (unit.Equals("dpcm".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                dppx = n * 2.54f / 96f;
                return true;
            }
            return false;
        }

        internal static bool TryParseNumber(ReadOnlySpan<char> s, out float value)
        {
            value = 0f;
            s = s.Trim();
            if (s.IsEmpty)
                return false;

            int i = 0;
            bool neg = false;
            if (s[0] == '-' || s[0] == '+')
            {
                neg = s[0] == '-';
                i = 1;
            }

            double whole = 0;
            double frac = 0;
            double scale = 1;
            bool digits = false;
            bool dot = false;

            for (; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '0' && c <= '9')
                {
                    digits = true;
                    if (dot)
                    {
                        scale *= 0.1;
                        frac += (c - '0') * scale;
                    }
                    else
                    {
                        whole = whole * 10 + (c - '0');
                    }
                }
                else if (c == '.' && !dot)
                {
                    dot = true;
                }
                else
                {
                    return false;
                }
            }

            if (!digits)
                return false;

            value = (float)((whole + frac) * (neg ? -1.0 : 1.0));
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static void SkipWhitespace(ReadOnlySpan<char> s, ref int pos)
        {
            while (pos < s.Length && char.IsWhiteSpace(s[pos]))
                pos++;
        }

        private static bool PeekKeyword(ReadOnlySpan<char> s, int pos, ReadOnlySpan<char> kw, bool allowParenFollow)
        {
            if (pos + kw.Length > s.Length)
                return false;
            if (!s.Slice(pos, kw.Length).Equals(kw, StringComparison.OrdinalIgnoreCase))
                return false;
            if (pos + kw.Length == s.Length)
                return true;
            char next = s[pos + kw.Length];
            return char.IsWhiteSpace(next) || (allowParenFollow && next == '(');
        }

        private static bool TryConsumeKeyword(ReadOnlySpan<char> s, ref int pos, ReadOnlySpan<char> kw, bool allowParenFollow)
        {
            if (!PeekKeyword(s, pos, kw, allowParenFollow))
                return false;
            pos += kw.Length;
            return true;
        }

        private static ReadOnlySpan<char> ReadIdentifier(ReadOnlySpan<char> s, ref int pos)
        {
            int start = pos;
            while (pos < s.Length && IsIdentChar(s[pos]))
                pos++;
            return s.Slice(start, pos - start);
        }

        private static bool IsIdentChar(char c)
            => (c >= 'a' && c <= 'z') ||
               (c >= 'A' && c <= 'Z') ||
               (c >= '0' && c <= '9') ||
               c == '-' || c == '_';

        private static int FindMatchingParen(ReadOnlySpan<char> s, int openIdx)
        {
            int depth = 0;
            for (int i = openIdx; i < s.Length; i++)
            {
                if (s[i] == '(') depth++;
                else if (s[i] == ')')
                {
                    depth--;
                    if (depth == 0)
                        return i;
                }
            }
            return -1;
        }
    }
}
