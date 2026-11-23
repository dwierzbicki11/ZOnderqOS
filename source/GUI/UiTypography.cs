using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Graphics.Fonts;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// ZonderqOS Typography Engine 2.0 (backed by Noto Sans grayscale AA atlas).
    /// Hierarchy:
    ///   - DisplayHeading: 21px Bold (main dashboard headers & hero metrics)
    ///   - Heading / Subheading: 16px SemiBold (window titlebars & section headers)
    ///   - Body: 13px Regular (standard UI copy, rows, controls)
    ///   - Caption: 11px Regular (secondary metadata, badges, timestamps)
    /// Preserves SmallTextRenderer (5x7 bitmap) as EmergencyBitmapFallback.
    /// </summary>
    internal static class UiTypography
    {
        internal static void DisplayHeading(Canvas canvas, string text, int x, int y, int maxWidth,
            Color color, Color surfaceBg)
        {
            if (canvas == null || string.IsNullOrEmpty(text) || maxWidth <= 0)
                return;

            ModernFontAtlas.DrawTextClipped(canvas, text, x, y, maxWidth,
                ModernFontSize.Heading, color, surfaceBg);
        }

        internal static void Heading(Canvas canvas, string text, int x, int y, int maxWidth,
            Color color)
        {
            Heading(canvas, text, x, y, maxWidth, color, SystemTheme.WindowTitlebar);
        }

        internal static void Heading(Canvas canvas, string text, int x, int y, int maxWidth,
            Color color, Color surfaceBg)
        {
            if (canvas == null || string.IsNullOrEmpty(text) || maxWidth <= 0)
                return;

            if (!ModernFontAtlas.EmergencyBitmapFallback && ModernFontAtlas.IsNotoAtlasLoaded)
            {
                ModernFontAtlas.DrawTextClipped(canvas, text, x, y + 4, maxWidth,
                    ModernFontSize.Subheading, color, surfaceBg);
            }
            else if (TextHelper.GetTextWidth(text, PCScreenFont.DefaultFont) <= maxWidth)
            {
                canvas.DrawString(text, PCScreenFont.DefaultFont, color, x, y);
            }
            else
            {
                SmallTextRenderer.DrawClipped(canvas, text, x, y + 4, maxWidth, color);
            }
        }

        internal static void Subheading(Canvas canvas, string text, int x, int y, int maxWidth,
            Color color, Color surfaceBg)
        {
            if (canvas == null || string.IsNullOrEmpty(text) || maxWidth <= 0)
                return;

            ModernFontAtlas.DrawTextClipped(canvas, text, x, y, maxWidth,
                ModernFontSize.Subheading, color, surfaceBg);
        }

        internal static void Body(Canvas canvas, string text, int x, int y, int maxWidth,
            Color color, Color surfaceBg)
        {
            if (canvas == null || string.IsNullOrEmpty(text) || maxWidth <= 0)
                return;

            ModernFontAtlas.DrawTextClipped(canvas, text, x, y, maxWidth,
                ModernFontSize.Body, color, surfaceBg);
        }

        internal static void BodyCentered(Canvas canvas, string text, int x, int y, int width,
            Color color, Color surfaceBg)
        {
            if (canvas == null || string.IsNullOrEmpty(text) || width <= 0)
                return;

            ModernFontAtlas.DrawTextCentered(canvas, text, x, y, width,
                ModernFontSize.Body, color, surfaceBg);
        }

        internal static void Caption(Canvas canvas, string text, int x, int y, int maxWidth)
        {
            Caption(canvas, text, x, y, maxWidth, SystemTheme.MutedText, SystemTheme.Surface);
        }

        internal static void Caption(Canvas canvas, string text, int x, int y, int maxWidth,
            Color color, Color surfaceBg)
        {
            if (canvas == null || string.IsNullOrEmpty(text) || maxWidth <= 0)
                return;

            if (!ModernFontAtlas.EmergencyBitmapFallback && ModernFontAtlas.IsNotoAtlasLoaded)
                ModernFontAtlas.DrawTextClipped(canvas, text, x, y, maxWidth, ModernFontSize.Small, color, surfaceBg);
            else
                SmallTextRenderer.DrawClipped(canvas, text, x, y, maxWidth, color);
        }
    }
}
