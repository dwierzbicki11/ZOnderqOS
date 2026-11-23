using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Graphics.Fonts;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// ZonderqOS Typography Engine 2.0.
    /// Provides grayscale anti-aliased multi-size text rendering via ModernFontAtlas
    /// while preserving full backward compatibility with SmallTextRenderer (5x7 emergency
    /// and compact fallback) and PCScreenFont.DefaultFont.
    /// Zero heap allocations during rendering.
    /// </summary>
    internal static class UiTypography
    {
        internal static void Heading(Canvas canvas, string text, int x, int y, int maxWidth,
            Color color)
        {
            if (canvas == null || string.IsNullOrEmpty(text) || maxWidth <= 0)
                return;

            // Use anti-aliased ModernFontAtlas when it fits; fall back to compact
            // 5x7 SmallTextRenderer on tiny viewports.
            if (!ModernFontAtlas.EmergencyBitmapFallback &&
                ModernFontAtlas.MeasureWidth(text, ModernFontSize.Subheading) <= maxWidth)
            {
                ModernFontAtlas.DrawTextClipped(canvas, text, x, y + 6, maxWidth,
                    ModernFontSize.Subheading, color, SystemTheme.Surface);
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

        internal static void Caption(Canvas canvas, string text, int x, int y,
            int maxWidth)
        {
            if (canvas != null && maxWidth > 0)
                SmallTextRenderer.DrawClipped(canvas, text, x, y, maxWidth, UiPalette.TextMuted);
        }
    }
}
