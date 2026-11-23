using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Graphics.Fonts;

namespace ZonderqOS.GUI
{
    public enum ModernFontSize
    {
        Small = 0,      // 11px Noto Sans Regular (captions, badges, compact labels)
        Body = 1,       // 13px Noto Sans Regular (standard UI text, tables, buttons)
        Subheading = 2, // 16px Noto Sans SemiBold (window titles, section headers)
        Heading = 3     // 21px Noto Sans Bold (hero titles, KPI readouts, brand)
    }

    /// <summary>
    /// ZonderqOS Unified Typography Engine (Noto Sans SIL OFL 1.1 Pre-Baked Grayscale AA Atlas).
    /// Features:
    ///   - Loads Fonts.NotoSansAtlas.bin once into static memory (zero per-frame heap allocations).
    ///   - 4 proportional anti-aliased sizes: Small (11px), Body (13px), Subheading (16px), Heading (21px).
    ///   - Native glyphs for ASCII 32..126, full Polish diacritics (ąćęłńóśźżĄĆĘŁŃÓŚŹŻ), and UI symbols.
    ///   - 8-level pre-blended grayscale LUT cached per (foreground, background) color pair with
    ///     horizontal run-length coalescing for fast software framebuffer rendering.
    ///   - Automatic graceful fallback to 2x2 PSF2 supersampling or SmallTextRenderer (5x7 bitmap)
    ///     when EmergencyBitmapFallback is enabled or in minimal host tests without embedded resources.
    /// </summary>
    public static class ModernFontAtlas
    {
        public static bool EmergencyBitmapFallback { get; set; } = false;

        private const string EmbeddedAtlasResource = "Fonts.NotoSansAtlas.bin";
        private const int SizeCount = 4;

        private struct BakedSizeInfo
        {
            public ushort PixelSize;
            public ushort LineHeight;
            public ushort Ascent;
            public int GlyphTableOffset;
        }

        private static bool initialized;
        private static bool hasNotoAtlas;
        private static byte[] atlasBytes;
        private static int glyphCount;
        private static ushort[] codepoints;
        private static BakedSizeInfo[] sizeInfos;
        // Fast O(1) lookup for ASCII 0..127 -> glyph index (-1 if missing)
        private static short[] asciiMap;

        // Cached 8-level (0..7) pre-blended color palette for current (fg, bg) pair
        private static int cachedFgArgb = int.MinValue;
        private static int cachedBgArgb = int.MinValue;
        private static readonly Color[] BlendLut = new Color[8];

        // Reusable zero-allocation char buffer for numeric/time formatting
        private static readonly char[] ScratchChars = new char[32];

        public static bool IsNotoAtlasLoaded
        {
            get
            {
                EnsureInitialized();
                return hasNotoAtlas;
            }
        }

        public static int BlendColorChannel(int bg, int fg, int alpha255)
        {
            int blended = (bg * (255 - alpha255) + fg * alpha255 + 127) / 255;
            return Math.Clamp(blended, 0, 255);
        }

        private static void EnsureInitialized()
        {
            if (initialized)
                return;
            initialized = true;
            TryLoadNotoAtlas();
        }

        private static void TryLoadNotoAtlas()
        {
            try
            {
                Assembly asm = typeof(ModernFontAtlas).Assembly;
                using (Stream stream = asm.GetManifestResourceStream(EmbeddedAtlasResource))
                {
                    if (stream == null || stream.Length < 64)
                        return;

                    byte[] data = new byte[stream.Length];
                    int offset = 0;
                    while (offset < data.Length)
                    {
                        int read = stream.Read(data, offset, data.Length - offset);
                        if (read <= 0)
                            break;
                        offset += read;
                    }
                    if (offset < 64)
                        return;

                    // Validate magic "ZQFA" and version 1
                    if (data[0] != (byte)'Z' || data[1] != (byte)'Q' || data[2] != (byte)'F' || data[3] != (byte)'A')
                        return;
                    ushort ver = ReadU16(data, 4);
                    ushort sCount = ReadU16(data, 6);
                    ushort gCount = ReadU16(data, 8);
                    uint totalBytes = ReadU32(data, 12);
                    if (ver != 1 || sCount < SizeCount || gCount < 95 || totalBytes > (uint)data.Length)
                        return;

                    ushort[] cps = new ushort[gCount];
                    short[] ascii = new short[128];
                    for (int i = 0; i < 128; i++)
                        ascii[i] = -1;

                    int cpOff = 16;
                    for (int i = 0; i < gCount; i++)
                    {
                        ushort cp = ReadU16(data, cpOff + i * 2);
                        cps[i] = cp;
                        if (cp < 128)
                            ascii[cp] = (short)i;
                    }

                    int shOff = cpOff + gCount * 2;
                    BakedSizeInfo[] infos = new BakedSizeInfo[sCount];
                    for (int s = 0; s < sCount; s++)
                    {
                        int off = shOff + s * 12;
                        infos[s] = new BakedSizeInfo
                        {
                            PixelSize = ReadU16(data, off),
                            LineHeight = ReadU16(data, off + 2),
                            Ascent = ReadU16(data, off + 4),
                            GlyphTableOffset = (int)ReadU32(data, off + 8)
                        };
                    }

                    atlasBytes = data;
                    glyphCount = gCount;
                    codepoints = cps;
                    asciiMap = ascii;
                    sizeInfos = infos;
                    hasNotoAtlas = true;
                }
            }
            catch
            {
                hasNotoAtlas = false;
            }
        }

        private static ushort ReadU16(byte[] b, int off) =>
            (ushort)(b[off] | (b[off + 1] << 8));

        private static uint ReadU32(byte[] b, int off) =>
            (uint)(b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24));

        private static void EnsureBlendPalette(Color fg, Color bg)
        {
            int fgKey = fg.ToArgb();
            int bgKey = bg.ToArgb();
            if (fgKey == cachedFgArgb && bgKey == cachedBgArgb)
                return;

            cachedFgArgb = fgKey;
            cachedBgArgb = bgKey;
            BlendLut[0] = bg;
            for (int lvl = 1; lvl <= 6; lvl++)
            {
                int a = (lvl * 255 + 3) / 7;
                BlendLut[lvl] = Color.FromArgb(
                    BlendColorChannel(bg.R, fg.R, a),
                    BlendColorChannel(bg.G, fg.G, a),
                    BlendColorChannel(bg.B, fg.B, a));
            }
            BlendLut[7] = fg;
        }

        private static int FindGlyphIndex(char ch)
        {
            if (ch < 128)
            {
                int idx = asciiMap[ch];
                return idx >= 0 ? idx : asciiMap['?'];
            }

            // Linear scan over the small extended table (Polish + UI symbols, ~26 entries)
            for (int i = 95; i < glyphCount; i++)
            {
                if (codepoints[i] == ch)
                    return i;
            }

            // Fallback mapping for uncommon punctuation
            if (ch == '\u2013' || ch == '\u2014')
                return asciiMap['-'];
            return asciiMap['?'];
        }

        private static int SizeSlot(ModernFontSize size)
        {
            int idx = (int)size;
            if (idx < 0) return 0;
            if (idx >= SizeCount) return SizeCount - 1;
            return idx;
        }

        public static int LineHeight(ModernFontSize size)
        {
            if (EmergencyBitmapFallback)
                return 8;
            EnsureInitialized();
            if (!hasNotoAtlas)
                return size == ModernFontSize.Small ? 10 : 16;
            return sizeInfos[SizeSlot(size)].LineHeight;
        }

        public static int MeasureWidth(string text, ModernFontSize size)
        {
            if (string.IsNullOrEmpty(text))
                return 0;
            if (EmergencyBitmapFallback)
                return SmallTextRenderer.Width(text);

            EnsureInitialized();
            if (!hasNotoAtlas)
                return SmallTextRenderer.Width(text);

            int tableOff = sizeInfos[SizeSlot(size)].GlyphTableOffset;
            int total = 0;
            for (int i = 0; i < text.Length; i++)
            {
                int gIdx = FindGlyphIndex(text[i]);
                if (gIdx < 0) continue;
                total += atlasBytes[tableOff + gIdx * 12 + 4];
            }
            return total;
        }

        private static int MeasureSpanWidth(char[] chars, int length, ModernFontSize size)
        {
            if (length <= 0)
                return 0;
            int tableOff = sizeInfos[SizeSlot(size)].GlyphTableOffset;
            int total = 0;
            for (int i = 0; i < length; i++)
            {
                int gIdx = FindGlyphIndex(chars[i]);
                if (gIdx < 0) continue;
                total += atlasBytes[tableOff + gIdx * 12 + 4];
            }
            return total;
        }

        public static void DrawText(Canvas canvas, string text, int x, int y, ModernFontSize size, Color fg, Color bg)
        {
            if (canvas == null || string.IsNullOrEmpty(text))
                return;

            if (EmergencyBitmapFallback)
            {
                SmallTextRenderer.Draw(canvas, text, x, y, fg);
                return;
            }

            DrawTextClipped(canvas, text, x, y, int.MaxValue / 2, size, fg, bg);
        }

        public static void DrawTextCentered(Canvas canvas, string text, int x, int y, int width,
            ModernFontSize size, Color fg, Color bg)
        {
            if (canvas == null || string.IsNullOrEmpty(text) || width <= 4)
                return;

            int tw = MeasureWidth(text, size);
            int drawX = tw < width ? x + (width - tw) / 2 : x;
            DrawTextClipped(canvas, text, drawX, y, width, size, fg, bg);
        }

        public static void DrawTextRight(Canvas canvas, string text, int rightX, int y, int maxWidth,
            ModernFontSize size, Color fg, Color bg)
        {
            if (canvas == null || string.IsNullOrEmpty(text) || maxWidth <= 4)
                return;

            int tw = MeasureWidth(text, size);
            int drawW = Math.Min(tw, maxWidth);
            int drawX = rightX - drawW;
            DrawTextClipped(canvas, text, drawX, y, maxWidth, size, fg, bg);
        }

        public static void DrawTextClipped(Canvas canvas, string text, int x, int y, int maxWidth,
            ModernFontSize size, Color fg, Color bg)
        {
            if (canvas == null || string.IsNullOrEmpty(text) || maxWidth <= 2)
                return;

            if (EmergencyBitmapFallback)
            {
                SmallTextRenderer.DrawClipped(canvas, text, x, y, maxWidth, fg);
                return;
            }

            EnsureInitialized();
            if (!hasNotoAtlas)
            {
                SmallTextRenderer.DrawClipped(canvas, text, x, y + 2, maxWidth, fg);
                return;
            }

            int slot = SizeSlot(size);
            int lineH = sizeInfos[slot].LineHeight;
            if (x >= canvas.Width || y >= canvas.Height || (long)x + maxWidth <= 0 || (long)y + lineH <= 0)
                return;

            EnsureBlendPalette(fg, bg);
            int tableOff = sizeInfos[slot].GlyphTableOffset;
            int cursorX = x;
            int limitX = x + maxWidth;

            for (int i = 0; i < text.Length; i++)
            {
                int gIdx = FindGlyphIndex(text[i]);
                if (gIdx < 0)
                    continue;

                int mOff = tableOff + gIdx * 12;
                int adv = atlasBytes[mOff + 4];
                if (cursorX + adv > limitX)
                {
                    // Draw compact ellipsis if space remains and string is clipped
                    if (i + 1 < text.Length && limitX - cursorX >= 6)
                    {
                        int dotIdx = asciiMap['.'];
                        if (dotIdx >= 0)
                        {
                            int dm = tableOff + dotIdx * 12;
                            int dAdv = atlasBytes[dm + 4];
                            for (int d = 0; d < 2 && cursorX + dAdv <= limitX; d++)
                            {
                                DrawBakedGlyph(canvas, dm, cursorX, y, limitX);
                                cursorX += dAdv;
                            }
                        }
                    }
                    break;
                }

                DrawBakedGlyph(canvas, mOff, cursorX, y, limitX);
                cursorX += adv;
            }
        }

        /// <summary>
        /// Zero-allocation unsigned integer rendering using Noto Sans AA glyphs.
        /// </summary>
        public static int DrawUInt(Canvas canvas, ulong value, string suffix, int x, int y,
            ModernFontSize size, Color fg, Color bg)
        {
            if (canvas == null)
                return 0;

            if (EmergencyBitmapFallback || !IsNotoAtlasLoaded)
            {
                SmallTextRenderer.DrawUInt(canvas, value, x, y, fg);
                int w = SmallTextRenderer.WidthUInt(value);
                if (!string.IsNullOrEmpty(suffix))
                {
                    SmallTextRenderer.Draw(canvas, suffix, x + w, y, fg);
                    w += SmallTextRenderer.Width(suffix);
                }
                return w;
            }

            int len = 0;
            if (value == 0)
            {
                ScratchChars[len++] = '0';
            }
            else
            {
                ulong tmp = value;
                while (tmp > 0 && len < 22)
                {
                    ScratchChars[len++] = (char)('0' + (tmp % 10));
                    tmp /= 10;
                }
                for (int l = 0, r = len - 1; l < r; l++, r--)
                {
                    char c = ScratchChars[l];
                    ScratchChars[l] = ScratchChars[r];
                    ScratchChars[r] = c;
                }
            }

            if (!string.IsNullOrEmpty(suffix))
            {
                for (int i = 0; i < suffix.Length && len < ScratchChars.Length; i++)
                    ScratchChars[len++] = suffix[i];
            }

            return DrawCharBuffer(canvas, ScratchChars, len, x, y, int.MaxValue / 2, size, fg, bg);
        }

        /// <summary>
        /// Zero-allocation HH:MM or HH:MM:SS clock renderer using Noto Sans AA glyphs.
        /// </summary>
        public static void DrawTimeCentered(Canvas canvas, int hour, int minute, int second, bool showSeconds,
            int x, int y, int width, ModernFontSize size, Color fg, Color bg)
        {
            if (canvas == null || width <= 4)
                return;

            if (EmergencyBitmapFallback || !IsNotoAtlasLoaded)
            {
                SmallTextRenderer.DrawTime(canvas, hour, minute, second, showSeconds, x + 6, y, fg);
                return;
            }

            int h = Math.Clamp(hour, 0, 99);
            int m = Math.Clamp(minute, 0, 59);
            int s = Math.Clamp(second, 0, 59);

            int len = 0;
            ScratchChars[len++] = (char)('0' + (h / 10));
            ScratchChars[len++] = (char)('0' + (h % 10));
            ScratchChars[len++] = ':';
            ScratchChars[len++] = (char)('0' + (m / 10));
            ScratchChars[len++] = (char)('0' + (m % 10));
            if (showSeconds)
            {
                ScratchChars[len++] = ':';
                ScratchChars[len++] = (char)('0' + (s / 10));
                ScratchChars[len++] = (char)('0' + (s % 10));
            }

            int tw = MeasureSpanWidth(ScratchChars, len, size);
            int drawX = tw < width ? x + (width - tw) / 2 : x;
            DrawCharBuffer(canvas, ScratchChars, len, drawX, y, width, size, fg, bg);
        }

        /// <summary>
        /// Zero-allocation DD.MM date renderer using Noto Sans AA glyphs.
        /// </summary>
        public static void DrawDateCentered(Canvas canvas, int day, int month,
            int x, int y, int width, ModernFontSize size, Color fg, Color bg)
        {
            if (canvas == null || width <= 4)
                return;

            if (EmergencyBitmapFallback || !IsNotoAtlasLoaded)
            {
                SmallTextRenderer.DrawUInt2(canvas, (ulong)Math.Max(0, day), x + 8, y, fg);
                SmallTextRenderer.DrawSingleChar(canvas, '.', x + 20, y, fg);
                SmallTextRenderer.DrawUInt2(canvas, (ulong)Math.Max(0, month), x + 26, y, fg);
                return;
            }

            int d = Math.Clamp(day, 0, 99);
            int mo = Math.Clamp(month, 0, 99);
            ScratchChars[0] = (char)('0' + (d / 10));
            ScratchChars[1] = (char)('0' + (d % 10));
            ScratchChars[2] = '.';
            ScratchChars[3] = (char)('0' + (mo / 10));
            ScratchChars[4] = (char)('0' + (mo % 10));
            int tw = MeasureSpanWidth(ScratchChars, 5, size);
            int drawX = tw < width ? x + (width - tw) / 2 : x;
            DrawCharBuffer(canvas, ScratchChars, 5, drawX, y, width, size, fg, bg);
        }

        private static int DrawCharBuffer(Canvas canvas, char[] chars, int len, int x, int y, int maxWidth,
            ModernFontSize size, Color fg, Color bg)
        {
            EnsureBlendPalette(fg, bg);
            int tableOff = sizeInfos[SizeSlot(size)].GlyphTableOffset;
            int cursorX = x;
            int limitX = x + maxWidth;
            for (int i = 0; i < len; i++)
            {
                int gIdx = FindGlyphIndex(chars[i]);
                if (gIdx < 0) continue;
                int mOff = tableOff + gIdx * 12;
                int adv = atlasBytes[mOff + 4];
                if (cursorX + adv > limitX)
                    break;
                DrawBakedGlyph(canvas, mOff, cursorX, y, limitX);
                cursorX += adv;
            }
            return cursorX - x;
        }

        private static void DrawBakedGlyph(Canvas canvas, int metricOffset, int originX, int originY, int clipRightX)
        {
            int gw = atlasBytes[metricOffset + 2];
            int gh = atlasBytes[metricOffset + 3];
            if (gw == 0 || gh == 0)
                return;

            int bx = (sbyte)atlasBytes[metricOffset];
            int by = (sbyte)atlasBytes[metricOffset + 1];
            int pixOff = (int)ReadU32(atlasBytes, metricOffset + 8);
            if (pixOff <= 0 || pixOff >= atlasBytes.Length)
                return;

            int drawX = originX + bx;
            int drawY = originY + by;
            int maxScreenX = Math.Min((int)canvas.Width, clipRightX);
            if (drawX >= maxScreenX || drawX + gw <= 0 || drawY >= canvas.Height || drawY + gh <= 0)
                return;

            int firstRow = drawY < 0 ? -drawY : 0;
            int lastRow = drawY + gh > canvas.Height ? (int)canvas.Height - drawY : gh;

            for (int r = firstRow; r < lastRow; r++)
            {
                int py = drawY + r;
                int rowPixIndex = r * gw;
                int col = 0;
                while (col < gw)
                {
                    int pIdx = rowPixIndex + col;
                    byte packed = atlasBytes[pixOff + (pIdx >> 1)];
                    int cov = (pIdx & 1) == 0 ? (packed >> 4) : (packed & 0x0F);
                    if (cov == 0)
                    {
                        col++;
                        continue;
                    }
                    if (cov > 7) cov = 7;

                    int runStart = col++;
                    while (col < gw)
                    {
                        int nIdx = rowPixIndex + col;
                        byte nPacked = atlasBytes[pixOff + (nIdx >> 1)];
                        int nCov = (nIdx & 1) == 0 ? (nPacked >> 4) : (nPacked & 0x0F);
                        if (nCov > 7) nCov = 7;
                        if (nCov != cov)
                            break;
                        col++;
                    }

                    int px = drawX + runStart;
                    int runLen = col - runStart;
                    if (px < 0)
                    {
                        runLen += px;
                        px = 0;
                    }
                    if (px + runLen > maxScreenX)
                        runLen = maxScreenX - px;
                    if (runLen <= 0)
                        continue;

                    canvas.DrawFilledRectangle(BlendLut[cov], px, py, runLen, 1);
                }
            }
        }
    }
}
