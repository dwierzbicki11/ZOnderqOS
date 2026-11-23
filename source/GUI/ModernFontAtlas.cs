using System;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Graphics.Fonts;

namespace ZonderqOS.GUI
{
    public enum ModernFontSize
    {
        Small = 0,      // 11px compact caption
        Body = 1,       // 13px standard UI text
        Subheading = 2, // 16px section title
        Heading = 3     // 20px window/page display heading
    }

    /// <summary>
    /// 2x2 supersampled grayscale anti-aliased glyph atlas and text renderer for ZonderqOS GUI 2.0.
    /// Features:
    ///   - Reads exact glyph dimensions and row stride ((psf.Width + 7) / 8) from PCScreenFont.DefaultFont
    ///     without clamping the source stride.
    ///   - When Cosmos 3.0.99 provides its high-resolution 16x32 PSF2 font, downsamples each glyph via
    ///     2x2 box filtering into a crisp 8x16 5-level grayscale anti-aliased atlas (0%, 25%, 50%, 75%, 100%).
    ///   - Pre-blends the 4 foreground/background AA tones once per color change (zero per-frame allocations).
    ///   - Automatic proportional advance widths computed from true glyph bounds.
    ///   - Preserves SmallTextRenderer (5x7 bitmap) as EmergencyBitmapFallback.
    /// </summary>
    public static class ModernFontAtlas
    {
        public static bool EmergencyBitmapFallback { get; set; } = false;

        private const int FirstChar = 32;
        private const int CharCount = 96;

        private static bool atlasInitialized;
        private static int glyphW = 8;
        private static int glyphH = 16;
        private static byte[] atlasCoverage; // values 0..4 (0%, 25%, 50%, 75%, 100%)
        private static byte[] advanceWidths;

        // Zero-allocation color blend cache for AA levels 1..4
        private static int cachedFgArgb = -1;
        private static int cachedBgArgb = -1;
        private static Color cachedLevel1;
        private static Color cachedLevel2;
        private static Color cachedLevel3;
        private static Color cachedLevel4;

        public static int BlendColorChannel(int bg, int fg, int alpha255)
        {
            int blended = (bg * (255 - alpha255) + fg * alpha255) / 255;
            return Math.Clamp(blended, 0, 255);
        }

        private static void EnsureAtlasInitialized()
        {
            if (atlasInitialized)
                return;

            atlasInitialized = true;
            BuildAntialiasedAtlas();
        }

        private static void EnsureBlendPalette(Color fg, Color bg)
        {
            int fgKey = fg.ToArgb();
            int bgKey = bg.ToArgb();
            if (fgKey == cachedFgArgb && bgKey == cachedBgArgb)
                return;

            cachedFgArgb = fgKey;
            cachedBgArgb = bgKey;
            cachedLevel1 = Color.FromArgb(
                BlendColorChannel(bg.R, fg.R, 64),
                BlendColorChannel(bg.G, fg.G, 64),
                BlendColorChannel(bg.B, fg.B, 64));
            cachedLevel2 = Color.FromArgb(
                BlendColorChannel(bg.R, fg.R, 128),
                BlendColorChannel(bg.G, fg.G, 128),
                BlendColorChannel(bg.B, fg.B, 128));
            cachedLevel3 = Color.FromArgb(
                BlendColorChannel(bg.R, fg.R, 192),
                BlendColorChannel(bg.G, fg.G, 192),
                BlendColorChannel(bg.B, fg.B, 192));
            cachedLevel4 = fg;
        }

        public static int LineHeight(ModernFontSize size)
        {
            if (EmergencyBitmapFallback)
                return 8;
            EnsureAtlasInitialized();
            switch (size)
            {
                case ModernFontSize.Small: return 11;
                case ModernFontSize.Body: return glyphH;
                case ModernFontSize.Subheading: return glyphH;
                case ModernFontSize.Heading: return glyphH + 2;
                default: return glyphH;
            }
        }

        public static int MeasureWidth(string text, ModernFontSize size)
        {
            if (string.IsNullOrEmpty(text))
                return 0;
            if (EmergencyBitmapFallback || size == ModernFontSize.Small)
                return SmallTextRenderer.Width(text);

            EnsureAtlasInitialized();
            if (advanceWidths == null)
                return SmallTextRenderer.Width(text);

            int extraSpacing = size == ModernFontSize.Heading ? 2 : 1;
            int total = 0;
            for (int i = 0; i < text.Length; i++)
            {
                int idx = NormalizeAsciiIndex(text[i]);
                total += advanceWidths[idx] + extraSpacing;
            }
            return Math.Max(0, total - extraSpacing);
        }

        public static void DrawText(Canvas canvas, string text, int x, int y, ModernFontSize size, Color fg, Color bg)
        {
            if (canvas == null || string.IsNullOrEmpty(text))
                return;

            if (EmergencyBitmapFallback || size == ModernFontSize.Small)
            {
                SmallTextRenderer.Draw(canvas, text, x, y, fg);
                return;
            }

            DrawTextClipped(canvas, text, x, y, int.MaxValue / 2, size, fg, bg);
        }

        public static void DrawTextClipped(Canvas canvas, string text, int x, int y, int maxWidth,
            ModernFontSize size, Color fg, Color bg)
        {
            if (canvas == null || string.IsNullOrEmpty(text) || maxWidth <= 4)
                return;

            if (EmergencyBitmapFallback || size == ModernFontSize.Small)
            {
                SmallTextRenderer.DrawClipped(canvas, text, x, y, maxWidth, fg);
                return;
            }

            EnsureAtlasInitialized();
            if (atlasCoverage == null || advanceWidths == null)
            {
                SmallTextRenderer.DrawClipped(canvas, text, x, y + 4, maxWidth, fg);
                return;
            }

            int lineH = LineHeight(size);
            if (x >= canvas.Width || y >= canvas.Height || (long)x + maxWidth <= 0 || (long)y + lineH <= 0)
                return;

            EnsureBlendPalette(fg, bg);
            int extraSpacing = size == ModernFontSize.Heading ? 2 : 1;
            int cursorX = x;
            int limitX = x + maxWidth;

            for (int i = 0; i < text.Length; i++)
            {
                int idx = NormalizeAsciiIndex(text[i]);
                int adv = advanceWidths[idx] + extraSpacing;
                if (cursorX + adv > limitX)
                    break;

                if (cursorX + glyphW >= 0 && cursorX < canvas.Width)
                {
                    DrawGlyph(canvas, idx, cursorX, y);
                }
                cursorX += adv;
            }
        }

        private static void DrawGlyph(Canvas canvas, int glyphIndex, int x, int y)
        {
            if (glyphIndex == 0) // space
                return;

            int baseOffset = glyphIndex * (glyphW * glyphH);
            int firstRow = y < 0 ? Math.Min(glyphH, -y) : 0;
            int lastRow = y + glyphH > canvas.Height ? Math.Max(0, (int)canvas.Height - y) : glyphH;

            for (int row = firstRow; row < lastRow; row++)
            {
                int rowOffset = baseOffset + row * glyphW;
                int py = y + row;
                int col = 0;
                while (col < glyphW)
                {
                    byte cov = atlasCoverage[rowOffset + col];
                    if (cov == 0)
                    {
                        col++;
                        continue;
                    }

                    int runStart = col++;
                    while (col < glyphW && atlasCoverage[rowOffset + col] == cov)
                        col++;

                    int px = x + runStart;
                    int runLen = col - runStart;
                    if (px < 0)
                    {
                        runLen += px;
                        px = 0;
                    }
                    if (px + runLen > canvas.Width)
                        runLen = (int)canvas.Width - px;
                    if (runLen <= 0)
                        continue;

                    Color c = cov >= 4 ? cachedLevel4
                            : (cov == 3 ? cachedLevel3
                            : (cov == 2 ? cachedLevel2 : cachedLevel1));
                    canvas.DrawFilledRectangle(c, px, py, runLen, 1);
                }
            }
        }

        private static int NormalizeAsciiIndex(char ch)
        {
            if (ch >= 32 && ch < 128)
                return ch - FirstChar;
            switch (ch)
            {
                case 'ą': return 'a' - FirstChar;
                case 'Ą': return 'A' - FirstChar;
                case 'ć': return 'c' - FirstChar;
                case 'Ć': return 'C' - FirstChar;
                case 'ę': return 'e' - FirstChar;
                case 'Ę': return 'E' - FirstChar;
                case 'ł': return 'l' - FirstChar;
                case 'Ł': return 'L' - FirstChar;
                case 'ń': return 'n' - FirstChar;
                case 'Ń': return 'N' - FirstChar;
                case 'ó': return 'o' - FirstChar;
                case 'Ó': return 'O' - FirstChar;
                case 'ś': return 's' - FirstChar;
                case 'Ś': return 'S' - FirstChar;
                case 'ź': case 'ż': return 'z' - FirstChar;
                case 'Ź': case 'Ż': return 'Z' - FirstChar;
                case '–': case '—': case '•': return '-' - FirstChar;
                default: return '?' - FirstChar;
            }
        }

        private static bool SampleSourceBit(byte[] rawFont, int charBase, int bytesPerRow, int srcW, int srcH, int r, int c)
        {
            if (r < 0 || r >= srcH || c < 0 || c >= srcW)
                return false;
            int idx = charBase + r * bytesPerRow + (c >> 3);
            if ((uint)idx >= (uint)rawFont.Length)
                return false;
            return (rawFont[idx] & (1 << (7 - (c & 7)))) != 0;
        }

        private static void BuildAntialiasedAtlas()
        {
            byte[] rawFont = null;
            int srcW = 0;
            int srcH = 0;
            try
            {
                PCScreenFont psf = PCScreenFont.DefaultFont;
                if (psf != null && psf.Data != null && psf.Width > 0 && psf.Height > 0)
                {
                    rawFont = psf.Data;
                    srcW = psf.Width;
                    srcH = psf.Height;
                }
            }
            catch
            {
                rawFont = null;
            }

            if (rawFont == null || srcW <= 0 || srcH <= 0)
            {
                atlasCoverage = null;
                advanceWidths = null;
                return;
            }

            int bytesPerRow = (srcW + 7) / 8;
            int charStride = srcH * bytesPerRow;

            // True 2x2 supersampling when Cosmos provides its 16x32 PSF2 font!
            bool downsample2x = (srcW >= 16 && srcH >= 28);
            int dstW = downsample2x ? (srcW / 2) : srcW;
            int dstH = downsample2x ? (srcH / 2) : srcH;

            glyphW = dstW;
            glyphH = dstH;

            byte[] atlas = new byte[CharCount * dstW * dstH];
            byte[] adv = new byte[CharCount];
            byte[,] tempCov = new byte[dstH, dstW];

            for (int i = 0; i < CharCount; i++)
            {
                int chCode = FirstChar + i;
                int charBase = chCode * charStride;
                Array.Clear(tempCov, 0, tempCov.Length);

                int minCol = dstW;
                int maxCol = -1;

                if (charBase + charStride <= rawFont.Length)
                {
                    if (downsample2x)
                    {
                        for (int r = 0; r < dstH; r++)
                        {
                            int sr = r * 2;
                            for (int c = 0; c < dstW; c++)
                            {
                                int sc = c * 2;
                                int hits = 0;
                                if (SampleSourceBit(rawFont, charBase, bytesPerRow, srcW, srcH, sr, sc)) hits++;
                                if (SampleSourceBit(rawFont, charBase, bytesPerRow, srcW, srcH, sr, sc + 1)) hits++;
                                if (SampleSourceBit(rawFont, charBase, bytesPerRow, srcW, srcH, sr + 1, sc)) hits++;
                                if (SampleSourceBit(rawFont, charBase, bytesPerRow, srcW, srcH, sr + 1, sc + 1)) hits++;
                                tempCov[r, c] = (byte)hits;
                                if (hits > 0)
                                {
                                    if (c < minCol) minCol = c;
                                    if (c > maxCol) maxCol = c;
                                }
                            }
                        }
                    }
                    else
                    {
                        for (int r = 0; r < dstH; r++)
                        {
                            for (int c = 0; c < dstW; c++)
                            {
                                bool lit = SampleSourceBit(rawFont, charBase, bytesPerRow, srcW, srcH, r, c);
                                if (lit)
                                {
                                    tempCov[r, c] = 4;
                                    if (c < minCol) minCol = c;
                                    if (c > maxCol) maxCol = c;
                                }
                            }
                        }
                    }
                }

                int shiftLeft = (i > 0 && maxCol >= 0 && minCol > 0) ? minCol : 0;
                int effectiveWidth = (i == 0 || maxCol < 0)
                    ? Math.Max(4, dstW / 2)
                    : Math.Max(3, (maxCol - shiftLeft) + 1);
                adv[i] = (byte)Math.Min(dstW, effectiveWidth);

                int glyphBase = i * (dstW * dstH);
                for (int r = 0; r < dstH; r++)
                {
                    for (int c = 0; c < dstW; c++)
                    {
                        int srcC = c + shiftLeft;
                        atlas[glyphBase + r * dstW + c] = srcC < dstW ? tempCov[r, srcC] : (byte)0;
                    }
                }
            }

            atlasCoverage = atlas;
            advanceWidths = adv;
        }
    }
}
