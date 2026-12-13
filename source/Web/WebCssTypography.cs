#nullable disable
using System;

namespace ZonderqOS.Web
{
    public enum CssWhiteSpace : byte
    {
        Normal,
        Nowrap,
        Pre,
        PreWrap,
        PreLine,
        BreakSpaces
    }

    public enum CssWordBreak : byte
    {
        Normal,
        BreakAll,
        KeepAll,
        BreakWord
    }

    public enum CssOverflowWrap : byte
    {
        Normal,
        BreakWord,
        Anywhere
    }

    [Flags]
    public enum CssTextDecorationFlags : byte
    {
        None = 0,
        Underline = 1,
        LineThrough = 2,
        Overline = 4
    }

    /// <summary>
    /// CSS typography parsers and allocation-free line-wrapping helpers for the web layout engine.
    /// </summary>
    public static class CssTypographyHelper
    {
        /// <summary>
        /// Parses CSS <c>font-weight</c> (<c>normal</c>=400, <c>bold</c>=700, <c>bolder</c>, <c>lighter</c>, 100..900).
        /// </summary>
        public static int ParseFontWeight(string value, int inheritedWeight = 400)
        {
            int fallback = ClampFontWeight(inheritedWeight > 0 ? inheritedWeight : 400);
            TrimAscii(value, out int start, out int len);
            if (len == 0)
                return fallback;

            if (EqualsAsciiIgnoreCase(value, start, len, "normal") ||
                EqualsAsciiIgnoreCase(value, start, len, "initial"))
                return 400;
            if (EqualsAsciiIgnoreCase(value, start, len, "bold"))
                return 700;
            if (EqualsAsciiIgnoreCase(value, start, len, "inherit"))
                return fallback;
            if (EqualsAsciiIgnoreCase(value, start, len, "bolder"))
            {
                if (fallback < 350) return 400;
                if (fallback < 550) return 700;
                return 900;
            }
            if (EqualsAsciiIgnoreCase(value, start, len, "lighter"))
            {
                if (fallback < 550) return 100;
                if (fallback < 750) return 400;
                return 700;
            }

            if (TryParseDouble(value, start, len, out double num) && num >= 1.0d && num <= 1000.0d)
                return ClampFontWeight((int)Math.Round(num, MidpointRounding.AwayFromZero));

            return fallback;
        }

        /// <summary>
        /// Parses CSS <c>line-height</c> to pixels (<c>normal</c> ~1.35x, unitless multiplier, px, em, rem, %).
        /// </summary>
        public static int ParseLineHeightPx(string value, int fontPx, int rootFontPx = 16)
        {
            int safeFontPx = fontPx > 0 ? fontPx : 16;
            int safeRootPx = rootFontPx > 0 ? rootFontPx : 16;
            int normalPx = (int)Math.Round(safeFontPx * 1.35d, MidpointRounding.AwayFromZero);

            TrimAscii(value, out int start, out int len);
            if (len == 0 ||
                EqualsAsciiIgnoreCase(value, start, len, "normal") ||
                EqualsAsciiIgnoreCase(value, start, len, "inherit") ||
                EqualsAsciiIgnoreCase(value, start, len, "initial") ||
                EqualsAsciiIgnoreCase(value, start, len, "unset"))
                return normalPx;

            SplitNumberAndUnit(value, start, len, out int numLen, out int unitStart, out int unitLen);
            if (!TryParseDouble(value, start, numLen, out double num) || num < 0.0d)
                return normalPx;

            if (unitLen == 0)
                return (int)Math.Round(num * safeFontPx, MidpointRounding.AwayFromZero);
            if (EqualsAsciiIgnoreCase(value, unitStart, unitLen, "px"))
                return (int)Math.Round(num, MidpointRounding.AwayFromZero);
            if (EqualsAsciiIgnoreCase(value, unitStart, unitLen, "em"))
                return (int)Math.Round(num * safeFontPx, MidpointRounding.AwayFromZero);
            if (EqualsAsciiIgnoreCase(value, unitStart, unitLen, "rem"))
                return (int)Math.Round(num * safeRootPx, MidpointRounding.AwayFromZero);
            if (unitLen == 1 && value[unitStart] == '%')
                return (int)Math.Round(num * safeFontPx / 100.0d, MidpointRounding.AwayFromZero);
            if (EqualsAsciiIgnoreCase(value, unitStart, unitLen, "pt"))
                return (int)Math.Round(num * (4.0d / 3.0d), MidpointRounding.AwayFromZero);
            if (EqualsAsciiIgnoreCase(value, unitStart, unitLen, "ex") ||
                EqualsAsciiIgnoreCase(value, unitStart, unitLen, "ch"))
                return (int)Math.Round(num * (safeFontPx * 0.5d), MidpointRounding.AwayFromZero);

            return normalPx;
        }

        /// <summary>
        /// Parses CSS <c>letter-spacing</c> to pixels (<c>normal</c>=0, px, em, rem, pt, or unitless 0).
        /// </summary>
        public static int ParseLetterSpacingPx(string value, int fontPx)
        {
            int safeFontPx = fontPx > 0 ? fontPx : 16;

            TrimAscii(value, out int start, out int len);
            if (len == 0 ||
                EqualsAsciiIgnoreCase(value, start, len, "normal") ||
                EqualsAsciiIgnoreCase(value, start, len, "inherit") ||
                EqualsAsciiIgnoreCase(value, start, len, "initial") ||
                EqualsAsciiIgnoreCase(value, start, len, "unset"))
                return 0;

            SplitNumberAndUnit(value, start, len, out int numLen, out int unitStart, out int unitLen);
            if (!TryParseDouble(value, start, numLen, out double num))
                return 0;

            if (unitLen == 0)
                return 0;
            if (EqualsAsciiIgnoreCase(value, unitStart, unitLen, "px"))
                return (int)Math.Round(num, MidpointRounding.AwayFromZero);
            if (EqualsAsciiIgnoreCase(value, unitStart, unitLen, "em"))
                return (int)Math.Round(num * safeFontPx, MidpointRounding.AwayFromZero);
            if (EqualsAsciiIgnoreCase(value, unitStart, unitLen, "rem"))
                return (int)Math.Round(num * 16.0d, MidpointRounding.AwayFromZero);
            if (EqualsAsciiIgnoreCase(value, unitStart, unitLen, "pt"))
                return (int)Math.Round(num * (4.0d / 3.0d), MidpointRounding.AwayFromZero);
            if (EqualsAsciiIgnoreCase(value, unitStart, unitLen, "ex") ||
                EqualsAsciiIgnoreCase(value, unitStart, unitLen, "ch"))
                return (int)Math.Round(num * (safeFontPx * 0.5d), MidpointRounding.AwayFromZero);

            return 0;
        }

        public static CssWhiteSpace ParseWhiteSpace(string value)
        {
            TrimAscii(value, out int start, out int len);
            if (len == 0)
                return CssWhiteSpace.Normal;

            if (EqualsAsciiIgnoreCase(value, start, len, "normal")) return CssWhiteSpace.Normal;
            if (EqualsAsciiIgnoreCase(value, start, len, "nowrap")) return CssWhiteSpace.Nowrap;
            if (EqualsAsciiIgnoreCase(value, start, len, "pre")) return CssWhiteSpace.Pre;
            if (EqualsAsciiIgnoreCase(value, start, len, "pre-wrap")) return CssWhiteSpace.PreWrap;
            if (EqualsAsciiIgnoreCase(value, start, len, "pre-line")) return CssWhiteSpace.PreLine;
            if (EqualsAsciiIgnoreCase(value, start, len, "break-spaces")) return CssWhiteSpace.BreakSpaces;

            return CssWhiteSpace.Normal;
        }

        public static CssWordBreak ParseWordBreak(string value)
        {
            TrimAscii(value, out int start, out int len);
            if (len == 0)
                return CssWordBreak.Normal;

            if (EqualsAsciiIgnoreCase(value, start, len, "normal")) return CssWordBreak.Normal;
            if (EqualsAsciiIgnoreCase(value, start, len, "break-all")) return CssWordBreak.BreakAll;
            if (EqualsAsciiIgnoreCase(value, start, len, "keep-all")) return CssWordBreak.KeepAll;
            if (EqualsAsciiIgnoreCase(value, start, len, "break-word")) return CssWordBreak.BreakWord;

            return CssWordBreak.Normal;
        }

        public static CssOverflowWrap ParseOverflowWrap(string value)
        {
            TrimAscii(value, out int start, out int len);
            if (len == 0)
                return CssOverflowWrap.Normal;

            if (EqualsAsciiIgnoreCase(value, start, len, "normal")) return CssOverflowWrap.Normal;
            if (EqualsAsciiIgnoreCase(value, start, len, "break-word")) return CssOverflowWrap.BreakWord;
            if (EqualsAsciiIgnoreCase(value, start, len, "anywhere")) return CssOverflowWrap.Anywhere;

            return CssOverflowWrap.Normal;
        }

        public static CssTextDecorationFlags ParseTextDecoration(string value)
        {
            if (string.IsNullOrEmpty(value))
                return CssTextDecorationFlags.None;

            CssTextDecorationFlags flags = CssTextDecorationFlags.None;
            bool sawNone = false;
            int i = 0;
            int n = value.Length;
            while (i < n)
            {
                while (i < n && IsAsciiWhitespace(value[i])) i++;
                if (i >= n) break;
                int tokStart = i;
                while (i < n && !IsAsciiWhitespace(value[i])) i++;
                int tokLen = i - tokStart;

                if (EqualsAsciiIgnoreCase(value, tokStart, tokLen, "none"))
                    sawNone = true;
                else if (EqualsAsciiIgnoreCase(value, tokStart, tokLen, "underline"))
                    flags |= CssTextDecorationFlags.Underline;
                else if (EqualsAsciiIgnoreCase(value, tokStart, tokLen, "line-through"))
                    flags |= CssTextDecorationFlags.LineThrough;
                else if (EqualsAsciiIgnoreCase(value, tokStart, tokLen, "overline"))
                    flags |= CssTextDecorationFlags.Overline;
            }

            return sawNone ? CssTextDecorationFlags.None : flags;
        }

        /// <summary>
        /// Finds the end index (&gt; <paramref name="start"/>) where <paramref name="text"/> should break
        /// to fit within <paramref name="maxWidth"/>, respecting Polish diacritics, word boundaries,
        /// <paramref name="wordBreak"/>, and <paramref name="overflowWrap"/> without per-character string allocations.
        /// </summary>
        public static int FindWrapBreakIndex(
            string text,
            int start,
            int maxWidth,
            int letterSpacing,
            Func<string, int, int, int> measureSlice,
            CssWordBreak wordBreak,
            CssOverflowWrap overflowWrap)
        {
            if (string.IsNullOrEmpty(text))
                return 0;
            if (start < 0)
                start = 0;
            int totalLen = text.Length;
            if (start >= totalLen)
                return totalLen;
            if (measureSlice == null)
                return totalLen;

            // Stop at an explicit newline if present.
            int lineEnd = totalLen;
            for (int k = start; k < totalLen; k++)
            {
                char ch = text[k];
                if (ch == '\n' || ch == '\r')
                {
                    lineEnd = k;
                    break;
                }
            }

            if (lineEnd == start)
                return ConsumeNewline(text, start, totalLen);

            int remLen = lineEnd - start;
            if (maxWidth > 0 && MeasureWithSpacing(text, start, remLen, letterSpacing, measureSlice) <= maxWidth)
                return lineEnd < totalLen ? ConsumeNewline(text, lineEnd, totalLen) : totalLen;

            int fitEnd = start;
            if (maxWidth > 0)
            {
                int lo = 1;
                int hi = remLen - 1;
                int bestLen = 0;
                while (lo <= hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    if (MeasureWithSpacing(text, start, mid, letterSpacing, measureSlice) <= maxWidth)
                    {
                        bestLen = mid;
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid - 1;
                    }
                }
                fitEnd = start + bestLen;
                while (fitEnd > start && fitEnd < lineEnd && IsContinuationChar(text[fitEnd]))
                    fitEnd--;
            }

            if (wordBreak == CssWordBreak.BreakAll)
            {
                int br = fitEnd > start ? fitEnd : NextClusterEnd(text, start, lineEnd);
                br = SkipBreakableSpaces(text, br, lineEnd);
                return br == lineEnd && lineEnd < totalLen ? ConsumeNewline(text, lineEnd, totalLen) : br;
            }

            // If a breakable space begins right at fitEnd, the preceding word(s) fit completely.
            if (fitEnd > start && fitEnd < lineEnd && IsBreakableSpace(text[fitEnd]))
            {
                int br = SkipBreakableSpaces(text, fitEnd, lineEnd);
                return br == lineEnd && lineEnd < totalLen ? ConsumeNewline(text, lineEnd, totalLen) : br;
            }

            // Search backward for the last valid word/punctuation break boundary <= fitEnd.
            for (int i = fitEnd; i > start; i--)
            {
                if (i < lineEnd && IsContinuationChar(text[i]))
                    continue;
                if (IsBreakOpportunity(text, start, i, lineEnd, wordBreak))
                {
                    int br = SkipBreakableSpaces(text, i, lineEnd);
                    return br == lineEnd && lineEnd < totalLen ? ConsumeNewline(text, lineEnd, totalLen) : br;
                }
            }

            // No break opportunity fit in maxWidth: either force-break mid-word or let the word overflow.
            bool allowMidWord = wordBreak == CssWordBreak.BreakWord ||
                                overflowWrap == CssOverflowWrap.BreakWord ||
                                overflowWrap == CssOverflowWrap.Anywhere;
            if (allowMidWord)
            {
                int br = fitEnd > start ? fitEnd : NextClusterEnd(text, start, lineEnd);
                return br == lineEnd && lineEnd < totalLen ? ConsumeNewline(text, lineEnd, totalLen) : br;
            }

            // overflow-wrap: normal (with word-break: normal/keep-all): advance to the next word boundary.
            int scanStart = fitEnd > start ? fitEnd : start + 1;
            for (int i = scanStart; i < lineEnd; i++)
            {
                if (IsContinuationChar(text[i]))
                    continue;
                if (IsBreakOpportunity(text, start, i, lineEnd, wordBreak))
                {
                    int br = SkipBreakableSpaces(text, i, lineEnd);
                    return br == lineEnd && lineEnd < totalLen ? ConsumeNewline(text, lineEnd, totalLen) : br;
                }
            }

            return lineEnd < totalLen ? ConsumeNewline(text, lineEnd, totalLen) : totalLen;
        }

        private static int ConsumeNewline(string text, int index, int totalLen)
        {
            if (index >= totalLen)
                return totalLen;
            if (text[index] == '\r' && index + 1 < totalLen && text[index + 1] == '\n')
                return index + 2;
            if (text[index] == '\r' || text[index] == '\n')
                return index + 1;
            return index;
        }

        private static int SkipBreakableSpaces(string text, int index, int limit)
        {
            while (index < limit && IsBreakableSpace(text[index]))
                index++;
            return index;
        }

        private static int NextClusterEnd(string text, int start, int limit)
        {
            if (start >= limit)
                return limit;
            int idx = start + 1;
            while (idx < limit && IsContinuationChar(text[idx]))
                idx++;
            return idx;
        }

        private static bool IsBreakOpportunity(string text, int start, int index, int limit, CssWordBreak wordBreak)
        {
            if (index <= start || index >= limit)
                return false;

            char prev = text[index - 1];
            char curr = text[index];

            // Break after breakable whitespace (note: NBSP \u00A0 is excluded).
            if (IsBreakableSpace(prev))
                return true;

            // Break after hyphen/dash joining two word characters (e.g. "biało-czerwony").
            if ((prev == '-' || prev == '\u2010' || prev == '\u2013' || prev == '\u2014') &&
                index - 2 >= start &&
                IsWordChar(text[index - 2]) &&
                IsWordChar(curr))
                return true;

            // CJK ideographs/kana/hangul break between characters unless word-break: keep-all.
            if (wordBreak != CssWordBreak.KeepAll && IsCjk(prev) && IsCjk(curr))
                return true;

            return false;
        }

        private static int MeasureWithSpacing(
            string text,
            int start,
            int sliceLen,
            int letterSpacing,
            Func<string, int, int, int> measureSlice)
        {
            int w = measureSlice(text, start, sliceLen);
            if (letterSpacing != 0 && sliceLen > 1)
            {
                int gaps = CountCharacterGaps(text, start, sliceLen);
                if (gaps > 0)
                    w += gaps * letterSpacing;
            }
            return w < 0 ? 0 : w;
        }

        private static int CountCharacterGaps(string text, int start, int sliceLen)
        {
            int clusters = 0;
            int end = start + sliceLen;
            for (int i = start; i < end; i++)
            {
                if (!IsContinuationChar(text[i]))
                    clusters++;
            }
            return clusters > 1 ? clusters - 1 : 0;
        }

        private static bool IsContinuationChar(char c)
        {
            if (char.IsLowSurrogate(c))
                return true;
            return (c >= '\u0300' && c <= '\u036F') ||
                   (c >= '\u1AB0' && c <= '\u1AFF') ||
                   (c >= '\u1DC0' && c <= '\u1DFF') ||
                   (c >= '\u20D0' && c <= '\u20FF') ||
                   (c >= '\uFE20' && c <= '\uFE2F');
        }

        private static bool IsBreakableSpace(char c)
        {
            if (c == ' ' || c == '\t' || c == '\f')
                return true;
            if (c >= '\u2000' && c <= '\u200A')
                return true;
            return c == '\u205F' || c == '\u3000';
        }

        private static bool IsWordChar(char c)
        {
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_')
                return true;
            if (IsPolishLetter(c))
                return true;
            return c != '\u00A0' && char.IsLetterOrDigit(c);
        }

        private static bool IsPolishLetter(char c)
        {
            switch (c)
            {
                case 'ą': case 'ć': case 'ę': case 'ł': case 'ń': case 'ó': case 'ś': case 'ź': case 'ż':
                case 'Ą': case 'Ć': case 'Ę': case 'Ł': case 'Ń': case 'Ó': case 'Ś': case 'Ź': case 'Ż':
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsCjk(char c)
        {
            return (c >= '\u4E00' && c <= '\u9FFF') ||
                   (c >= '\u3400' && c <= '\u4DBF') ||
                   (c >= '\u3040' && c <= '\u309F') ||
                   (c >= '\u30A0' && c <= '\u30FF') ||
                   (c >= '\uAC00' && c <= '\uD7AF');
        }

        private static int ClampFontWeight(int weight)
        {
            if (weight < 100) return 100;
            if (weight > 900) return 900;
            return weight;
        }

        private static bool IsAsciiWhitespace(char c) =>
            c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\f';

        private static bool IsAsciiLetter(char c) =>
            (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

        private static void TrimAscii(string s, out int start, out int length)
        {
            if (string.IsNullOrEmpty(s))
            {
                start = 0;
                length = 0;
                return;
            }
            int l = 0;
            int r = s.Length - 1;
            while (l <= r && IsAsciiWhitespace(s[l])) l++;
            while (r >= l && IsAsciiWhitespace(s[r])) r--;
            start = l;
            length = r >= l ? (r - l + 1) : 0;
        }

        private static bool EqualsAsciiIgnoreCase(string s, int start, int length, string lowerLiteral)
        {
            if (length != lowerLiteral.Length)
                return false;
            for (int i = 0; i < length; i++)
            {
                char c = s[start + i];
                if (c >= 'A' && c <= 'Z')
                    c = (char)(c + ('a' - 'A'));
                if (c != lowerLiteral[i])
                    return false;
            }
            return true;
        }

        private static void SplitNumberAndUnit(string s, int start, int length, out int numLen, out int unitStart, out int unitLen)
        {
            int end = start + length;
            int u = end;
            if (u > start && s[u - 1] == '%')
            {
                u--;
            }
            else
            {
                while (u > start && IsAsciiLetter(s[u - 1]))
                    u--;
            }
            numLen = u - start;
            unitStart = u;
            unitLen = end - u;
        }

        private static bool TryParseDouble(string s, int start, int length, out double value)
        {
            value = 0.0d;
            if (length <= 0)
                return false;

            int i = start;
            int end = start + length;
            bool neg = false;
            if (s[i] == '-' || s[i] == '+')
            {
                neg = s[i] == '-';
                i++;
            }

            double whole = 0.0d;
            double frac = 0.0d;
            double scale = 1.0d;
            bool hasDigits = false;
            bool hasDot = false;
            bool hasFracDigits = false;

            for (; i < end; i++)
            {
                char c = s[i];
                if (c >= '0' && c <= '9')
                {
                    hasDigits = true;
                    if (hasDot)
                    {
                        hasFracDigits = true;
                        scale *= 0.1d;
                        frac += (c - '0') * scale;
                    }
                    else
                    {
                        whole = whole * 10.0d + (c - '0');
                    }
                }
                else if (c == '.' && !hasDot)
                {
                    hasDot = true;
                }
                else
                {
                    return false;
                }
            }

            if (!hasDigits || (hasDot && !hasFracDigits))
                return false;

            value = (whole + frac) * (neg ? -1.0d : 1.0d);
            return true;
        }
    }
}
