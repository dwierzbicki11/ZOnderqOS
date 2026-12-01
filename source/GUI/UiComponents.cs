using System;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// Zero-allocation chart and progress math helpers for software Canvas rendering.
    /// </summary>
    public static class UiChartMath
    {
        public static int ClampPercent(int value)
        {
            return value < 0 ? 0 : (value > 100 ? 100 : value);
        }

        public static int ComputePlotY(int plotTop, int plotHeight, int value, int maxValue)
        {
            int max = Math.Max(1, maxValue);
            int clamped = value < 0 ? 0 : (value > max ? max : value);
            int span = Math.Max(1, plotHeight - 1);
            return plotTop + span - (int)((long)clamped * span / max);
        }

        public static int ComputeFillWidth(int trackWidth, int value, int maxValue)
        {
            if (trackWidth <= 0)
                return 0;
            int max = Math.Max(1, maxValue);
            int clamped = value < 0 ? 0 : (value > max ? max : value);
            int fill = (int)((long)clamped * trackWidth / max);
            return fill < 0 ? 0 : (fill > trackWidth ? trackWidth : fill);
        }
    }

    /// <summary>
    /// ZonderqOS V4 Shared Application Design System.
    /// Provides reusable, strictly zero-allocation UI components across all 44 applications:
    /// DashboardCard, MetricCard, SectionHeader/AppBanner, NavigationSidebar, Toolbar,
    /// DataTable, StatusIndicator, ProgressBar, SearchField, TabBar, EmptyState, ChartPanel, GameHudBar.
    /// </summary>
    public static class UiComponents
    {
        // =========================================================================
        // 1. App Banner & Section Headers
        // =========================================================================

        public static void DrawAppBanner(Canvas canvas, int x, int y, int width, int height,
            IconType icon, string title, string subtitle, Color accentBar)
        {
            if (canvas == null || width < 48 || height < 36)
                return;

            Color bg = SystemTheme.PanelSurface;
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius, bg, SystemTheme.Border);
            canvas.DrawFilledRectangle(accentBar, x + 12, y + 1, Math.Max(8, width - 24), 2);

            int badgeSize = height >= 50 ? 32 : 24;
            int badgeY = y + (height - badgeSize) / 2;
            IconManager.DrawBadge(canvas, icon, x + 12, badgeY, badgeSize, height >= 50 ? 8 : 6);

            int textX = x + 12 + badgeSize + 12;
            int textW = Math.Max(40, width - (textX - x) - 14);
            if (string.IsNullOrEmpty(subtitle) || height < 46)
            {
                UiTypography.Subheading(canvas, title ?? string.Empty, textX, y + (height - 18) / 2,
                    textW, SystemTheme.PrimaryText, bg);
            }
            else
            {
                UiTypography.Subheading(canvas, title ?? string.Empty, textX, y + 7,
                    textW, SystemTheme.PrimaryText, bg);
                ModernFontAtlas.DrawTextClipped(canvas, subtitle, textX, y + 30,
                    textW, ModernFontSize.Small, SystemTheme.MutedText, bg);
            }
        }

        public static void DrawSectionTitle(Canvas canvas, int x, int y, int width, string title, Color surfaceBg)
        {
            if (canvas == null || width < 32)
                return;

            ModernFontAtlas.DrawTextClipped(canvas, title ?? string.Empty, x, y, width,
                ModernFontSize.Small, SystemTheme.Accent, surfaceBg);
            canvas.DrawLine(SystemTheme.Border, x, y + 16, x + width, y + 16);
        }

        // =========================================================================
        // 2. DashboardCard & MetricCard
        // =========================================================================

        public static void DrawDashboardCard(Canvas canvas, int x, int y, int width, int height,
            string title, Color accentStripe)
        {
            if (canvas == null || width < 40 || height < 32)
                return;

            Color bg = SystemTheme.PanelSurface;
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius, bg, SystemTheme.Border);
            if (width > 24)
                canvas.DrawFilledRectangle(accentStripe, x + 10, y + 1, width - 20, 2);

            if (!string.IsNullOrEmpty(title))
            {
                ModernFontAtlas.DrawTextClipped(canvas, title, x + 12, y + 9,
                    Math.Max(20, width - 24), ModernFontSize.Small, SystemTheme.MutedText, bg);
                if (height >= 44)
                    canvas.DrawLine(SystemTheme.Border, x + 10, y + 26, x + width - 10, y + 26);
            }
        }

        public static void DrawMetricCard(Canvas canvas, int x, int y, int width, int height,
            string label, string value, string subtitle, Color accentStripe)
        {
            if (canvas == null || width < 48 || height < 40)
                return;

            Color bg = SystemTheme.PanelSurface;
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius, bg, SystemTheme.Border);
            if (width > 20)
                UiPainter.RoundedFill(canvas, x + 8, y + 2, width - 16, 2, 1, accentStripe);

            ModernFontAtlas.DrawTextClipped(canvas, label ?? string.Empty, x + 10, y + 8,
                Math.Max(16, width - 20), ModernFontSize.Small, SystemTheme.MutedText, bg);

            ModernFontSize valSize = height >= 64 ? ModernFontSize.Subheading : ModernFontSize.Body;
            ModernFontAtlas.DrawTextClipped(canvas, value ?? string.Empty, x + 10, y + 23,
                Math.Max(16, width - 20), valSize, SystemTheme.PrimaryText, bg);

            if (height >= 56 && !string.IsNullOrEmpty(subtitle))
            {
                ModernFontAtlas.DrawTextClipped(canvas, subtitle, x + 10, y + height - 18,
                    Math.Max(16, width - 20), ModernFontSize.Small, SystemTheme.MutedText, bg);
            }
        }

        public static void DrawMetricCardNum(Canvas canvas, int x, int y, int width, int height,
            string label, ulong value, string suffix, string subtitle, Color accentStripe, int progressPct = -1)
        {
            if (canvas == null || width < 48 || height < 40)
                return;

            Color bg = SystemTheme.PanelSurface;
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius, bg, SystemTheme.Border);
            if (width > 20)
                UiPainter.RoundedFill(canvas, x + 8, y + 2, width - 16, 2, 1, accentStripe);

            ModernFontAtlas.DrawTextClipped(canvas, label ?? string.Empty, x + 10, y + 8,
                Math.Max(16, width - 20), ModernFontSize.Small, SystemTheme.MutedText, bg);

            ModernFontSize valSize = height >= 66 ? ModernFontSize.Subheading : ModernFontSize.Body;
            ModernFontAtlas.DrawUInt(canvas, value, suffix ?? string.Empty, x + 10, y + 23,
                valSize, SystemTheme.PrimaryText, bg);

            if (progressPct >= 0 && height >= 62)
            {
                DrawProgressBar(canvas, x + 10, y + height - 14, Math.Max(20, width - 20), 6,
                    progressPct, 100, accentStripe);
            }
            else if (height >= 56 && !string.IsNullOrEmpty(subtitle))
            {
                ModernFontAtlas.DrawTextClipped(canvas, subtitle, x + 10, y + height - 18,
                    Math.Max(16, width - 20), ModernFontSize.Small, SystemTheme.MutedText, bg);
            }
        }

        // =========================================================================
        // 3. NavigationSidebar & Toolbar
        // =========================================================================

        public static void DrawSidebarItem(Canvas canvas, int x, int y, int width, int height,
            IconType icon, string label, bool active, bool hovered)
        {
            if (canvas == null || width < 32 || height < 24)
                return;

            Color bg = active
                ? SystemTheme.SurfaceSelected
                : (hovered ? SystemTheme.PanelHover : SystemTheme.SidebarSurface);
            Color border = active
                ? SystemTheme.AccentBorder
                : (hovered ? SystemTheme.Border : SystemTheme.SidebarSurface);

            if (active || hovered)
                UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.ButtonRadius, bg, border);
            if (active)
                UiPainter.RoundedFill(canvas, x + 3, y + 6, 3, Math.Max(4, height - 12), 1, SystemTheme.Accent);

            int badgeSize = Math.Min(22, Math.Max(16, height - 12));
            int badgeY = y + (height - badgeSize) / 2;
            IconManager.DrawBadge(canvas, icon, x + 10, badgeY, badgeSize, 5);

            int textX = x + 10 + badgeSize + 8;
            int textW = width - (textX - x) - 6;
            if (textW > 12)
            {
                ModernFontAtlas.DrawTextClipped(canvas, label ?? string.Empty,
                    textX, y + Math.Max(2, (height - 14) / 2), textW, ModernFontSize.Small,
                    active ? SystemTheme.PrimaryText : SystemTheme.SecondaryText, bg);
            }
        }

        public static void DrawToolbarStrip(Canvas canvas, int x, int y, int width, int height)
        {
            if (canvas == null || width < 20 || height < 20)
                return;

            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius,
                SystemTheme.PanelSurface, SystemTheme.Border);
        }

        // =========================================================================
        // 4. ProgressBar, SearchField, StatusBadge, EmptyState
        // =========================================================================

        public static void DrawProgressBar(Canvas canvas, int x, int y, int width, int height,
            int value, int maxValue, Color fillColor)
        {
            if (canvas == null || width < 10 || height < 4)
                return;

            int radius = Math.Min(4, height / 2);
            UiPainter.RoundedPanel(canvas, x, y, width, height, radius,
                SystemTheme.InputBackground, SystemTheme.Border);
            int innerW = Math.Max(0, width - 2);
            int fillW = UiChartMath.ComputeFillWidth(innerW, value, maxValue);
            if (fillW > 0 && height > 2)
                UiPainter.RoundedFill(canvas, x + 1, y + 1, fillW, height - 2, Math.Max(1, radius - 1), fillColor);
        }

        public static void DrawSearchField(Canvas canvas, int x, int y, int width, int height,
            string query, string placeholder, bool focused)
        {
            if (canvas == null || width < 48 || height < 22)
                return;

            Color bg = SystemTheme.InputBackground;
            bool hasText = !string.IsNullOrEmpty(query);
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.ButtonRadius,
                bg, focused || hasText ? SystemTheme.AccentBorder : SystemTheme.Border);

            int iconSize = Math.Min(16, Math.Max(12, height - 10));
            IconManager.DrawTinted(canvas, IconType.Search, x + 8, y + (height - iconSize) / 2,
                iconSize, iconSize, focused || hasText ? SystemTheme.Accent : SystemTheme.MutedText, bg);

            int textX = x + 12 + iconSize;
            int textW = Math.Max(16, width - (textX - x) - 10);
            int textY = y + Math.Max(2, (height - 14) / 2);
            ModernFontAtlas.DrawTextClipped(canvas, hasText ? query : (placeholder ?? "Search..."),
                textX, textY, textW, ModernFontSize.Small,
                hasText ? SystemTheme.PrimaryText : SystemTheme.MutedText, bg);

            if (focused)
            {
                int caretOffset = hasText ? ModernFontAtlas.MeasureWidth(query, ModernFontSize.Small) + 2 : 0;
                int caretX = textX + Math.Min(caretOffset, textW - 2);
                canvas.DrawFilledRectangle(SystemTheme.Accent, caretX, y + 6, 2, Math.Max(8, height - 12));
            }
        }

        public static void DrawStatusBadge(Canvas canvas, int x, int y, int width, int height,
            string text, Color accentColor)
        {
            if (canvas == null || width < 28 || height < 18)
                return;

            Color bg = SystemTheme.ButtonBackground;
            UiPainter.RoundedPanel(canvas, x, y, width, height, Math.Min(height / 2, 8), bg, SystemTheme.Border);
            UiPainter.RoundedFill(canvas, x + 7, y + (height - 6) / 2, 6, 6, 3, accentColor);
            ModernFontAtlas.DrawTextClipped(canvas, text ?? string.Empty, x + 17, y + Math.Max(1, (height - 14) / 2),
                Math.Max(10, width - 22), ModernFontSize.Small, accentColor, bg);
        }

        public static void DrawEmptyState(Canvas canvas, int x, int y, int width, int height,
            IconType icon, string title, string description)
        {
            if (canvas == null || width < 100 || height < 64)
                return;

            Color bg = SystemTheme.PanelSurface;
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius, bg, SystemTheme.Border);
            int badgeSize = 36;
            int bx = x + (width - badgeSize) / 2;
            int by = y + Math.Max(10, height / 2 - 38);
            IconManager.DrawBadge(canvas, icon, bx, by, badgeSize, 10);
            ModernFontAtlas.DrawTextCentered(canvas, title ?? string.Empty, x + 12, by + badgeSize + 8,
                width - 24, ModernFontSize.Body, SystemTheme.PrimaryText, bg);
            if (!string.IsNullOrEmpty(description) && height >= 92)
            {
                ModernFontAtlas.DrawTextCentered(canvas, description, x + 12, by + badgeSize + 28,
                    width - 24, ModernFontSize.Small, SystemTheme.MutedText, bg);
            }
        }

        // =========================================================================
        // 5. DataTable Helpers
        // =========================================================================

        public static void DrawTableFrame(Canvas canvas, int x, int y, int width, int height, int headerHeight = 28)
        {
            if (canvas == null || width < 40 || height < headerHeight + 8)
                return;

            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius,
                SystemTheme.Surface, SystemTheme.Border);
            UiPainter.RoundedTop(canvas, x + 1, y + 1, width - 2, headerHeight,
                UiMetrics.TileRadius - 1, SystemTheme.WindowTitlebar);
            canvas.DrawLine(SystemTheme.Border, x + 1, y + headerHeight + 1, x + width - 2, y + headerHeight + 1);
        }

        public static Color DrawTableRowSurface(Canvas canvas, int x, int y, int width, int height,
            int rowIndex, bool selected, bool hovered)
        {
            Color bg = selected
                ? SystemTheme.SurfaceSelected
                : (hovered ? SystemTheme.PanelHover : ((rowIndex & 1) != 0 ? SystemTheme.PanelSurface : SystemTheme.Surface));

            canvas.DrawFilledRectangle(bg, x + 2, y + 1, Math.Max(1, width - 4), Math.Max(1, height - 2));
            if (selected)
                UiPainter.RoundedFill(canvas, x + 3, y + 4, 3, Math.Max(4, height - 8), 1, SystemTheme.Accent);
            return bg;
        }

        // =========================================================================
        // 6. ChartPanel & Sparkline (Lightweight Software Area+Line Charts)
        // =========================================================================

        public static void DrawChartGrid(Canvas canvas, int x, int y, int width, int height,
            Color lineColor, bool showAxisLabels, string topLabel = "100%", string midLabel = "50%", string bottomLabel = "0%",
            string liveBadge = null)
        {
            if (canvas == null || width < 32 || height < 24)
                return;

            Color chartBg = SystemTheme.ChartBackground;
            Color chartGrid = SystemTheme.ChartGrid;
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius, chartBg, SystemTheme.Border);

            for (int i = 1; i < 4; i++)
                canvas.DrawLine(chartGrid, x + 2, y + (i * height) / 4, x + width - 2, y + (i * height) / 4);
            int vDivs = width >= 260 ? 6 : 4;
            for (int i = 1; i < vDivs; i++)
                canvas.DrawLine(chartGrid, x + (i * width) / vDivs, y + 2, x + (i * width) / vDivs, y + height - 2);

            if (showAxisLabels && height >= 64)
            {
                ModernFontAtlas.DrawText(canvas, topLabel, x + 6, y + 4, ModernFontSize.Small, SystemTheme.MutedText, chartBg);
                if (height >= 110)
                    ModernFontAtlas.DrawText(canvas, midLabel, x + 6, y + height / 2 - 6, ModernFontSize.Small, SystemTheme.MutedText, chartBg);
                ModernFontAtlas.DrawText(canvas, bottomLabel, x + 6, y + height - 16, ModernFontSize.Small, SystemTheme.MutedText, chartBg);
            }

            if (!string.IsNullOrEmpty(liveBadge) && width >= 140 && height >= 48)
            {
                int bw = Math.Min(width - 64, Math.Max(52, ModernFontAtlas.MeasureWidth(liveBadge, ModernFontSize.Small) + 18));
                int bx = x + width - bw - 6;
                int by = y + 5;
                UiPainter.RoundedPanel(canvas, bx, by, bw, 20, 6, SystemTheme.PanelSurface, lineColor);
                ModernFontAtlas.DrawTextCentered(canvas, liveBadge, bx + 4, by + 3, bw - 8, ModernFontSize.Small, lineColor, SystemTheme.PanelSurface);
            }
        }

        /// <summary>
        /// Zero-allocation ring-buffer area+line chart renderer (no delegate/closure allocations).
        /// </summary>
        public static void DrawChartRing(Canvas canvas, int x, int y, int width, int height,
            int[] ring, int count, int writeIndex, Color lineColor, int maxValue = 100)
        {
            if (canvas == null || ring == null || ring.Length == 0 || count < 2 || width < 16 || height < 12)
                return;

            int cap = ring.Length;
            int clampedCount = count > cap ? cap : count;
            int start = (writeIndex - clampedCount + cap) % cap;

            Color chartBg = SystemTheme.ChartBackground;
            Color fillShade = Color.FromArgb(
                ModernFontAtlas.BlendColorChannel(chartBg.R, lineColor.R, 58),
                ModernFontAtlas.BlendColorChannel(chartBg.G, lineColor.G, 58),
                ModernFontAtlas.BlendColorChannel(chartBg.B, lineColor.B, 58));

            int plotTop = y + 3;
            int plotH = Math.Max(4, height - 6);
            int plotBottom = plotTop + plotH - 1;
            int denom = Math.Max(1, cap - 1);
            int offset = Math.Max(0, cap - clampedCount);

            int prevX = x + 2 + (offset * (width - 4)) / denom;
            int prevY = UiChartMath.ComputePlotY(plotTop, plotH, ring[start], maxValue);

            for (int i = 1; i < clampedCount; i++)
            {
                int idx = (start + i) % cap;
                int px = x + 2 + ((offset + i) * (width - 4)) / denom;
                int py = UiChartMath.ComputePlotY(plotTop, plotH, ring[idx], maxValue);

                int barW = Math.Max(1, px - prevX);
                int fillTop = Math.Min(prevY, py) + 2;
                int fillH = plotBottom - fillTop;
                if (fillH > 0)
                    canvas.DrawFilledRectangle(fillShade, prevX, fillTop, barW, fillH);

                canvas.DrawLine(lineColor, prevX, prevY, px, py);
                if (prevY + 1 < plotBottom && py + 1 < plotBottom)
                    canvas.DrawLine(lineColor, prevX, prevY + 1, px, py + 1);

                prevX = px;
                prevY = py;
            }

            if (prevX >= x + 3 && prevX <= x + width - 5 && prevY >= y + 3 && prevY <= y + height - 5)
                UiPainter.RoundedFill(canvas, prevX - 2, prevY - 2, 5, 5, 2, lineColor);
        }

        public static void DrawChartSeries(Canvas canvas, int x, int y, int width, int height,
            int count, int capacity, Func<int, int> getSample, Color lineColor, int maxValue = 100)
        {
            if (canvas == null || getSample == null || count < 2 || width < 16 || height < 12)
                return;

            Color chartBg = SystemTheme.ChartBackground;
            Color fillShade = Color.FromArgb(
                ModernFontAtlas.BlendColorChannel(chartBg.R, lineColor.R, 58),
                ModernFontAtlas.BlendColorChannel(chartBg.G, lineColor.G, 58),
                ModernFontAtlas.BlendColorChannel(chartBg.B, lineColor.B, 58));

            int plotTop = y + 3;
            int plotH = Math.Max(4, height - 6);
            int plotBottom = plotTop + plotH - 1;
            int denom = Math.Max(1, capacity - 1);
            int offset = Math.Max(0, capacity - count);

            int prevX = x + 2 + (offset * (width - 4)) / denom;
            int prevY = UiChartMath.ComputePlotY(plotTop, plotH, getSample(0), maxValue);

            for (int i = 1; i < count; i++)
            {
                int px = x + 2 + ((offset + i) * (width - 4)) / denom;
                int py = UiChartMath.ComputePlotY(plotTop, plotH, getSample(i), maxValue);

                int barW = Math.Max(1, px - prevX);
                int fillTop = Math.Min(prevY, py) + 2;
                int fillH = plotBottom - fillTop;
                if (fillH > 0)
                    canvas.DrawFilledRectangle(fillShade, prevX, fillTop, barW, fillH);

                canvas.DrawLine(lineColor, prevX, prevY, px, py);
                if (prevY + 1 < plotBottom && py + 1 < plotBottom)
                    canvas.DrawLine(lineColor, prevX, prevY + 1, px, py + 1);

                prevX = px;
                prevY = py;
            }

            // Crisp live endpoint indicator dot
            if (prevX >= x + 3 && prevX <= x + width - 5 && prevY >= y + 3 && prevY <= y + height - 5)
                UiPainter.RoundedFill(canvas, prevX - 2, prevY - 2, 5, 5, 2, lineColor);
        }

        // =========================================================================
        // 7. Unified Game / Utility HUD Bar
        // =========================================================================

        public static void DrawGameHudBar(Canvas canvas, int x, int y, int width, int height,
            IconType icon, string title, string primaryStat, string secondaryStat, string hintText)
        {
            if (canvas == null || width < 120 || height < 32)
                return;

            Color bg = SystemTheme.PanelSurface;
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius, bg, SystemTheme.Border);
            canvas.DrawFilledRectangle(SystemTheme.Accent, x + 10, y + 1, Math.Max(8, width - 20), 2);

            int badgeSize = Math.Min(24, Math.Max(18, height - 12));
            IconManager.DrawBadge(canvas, icon, x + 10, y + (height - badgeSize) / 2, badgeSize, 6);
            int tx = x + 16 + badgeSize;
            ModernFontAtlas.DrawTextClipped(canvas, title ?? string.Empty, tx, y + (height - 16) / 2,
                140, ModernFontSize.Body, SystemTheme.PrimaryText, bg);

            if (!string.IsNullOrEmpty(primaryStat) && width >= 300)
            {
                int px = tx + 110;
                DrawStatusBadge(canvas, px, y + (height - 22) / 2, 118, 22, primaryStat, SystemTheme.Accent);
                if (!string.IsNullOrEmpty(secondaryStat) && width >= 440)
                    DrawStatusBadge(canvas, px + 124, y + (height - 22) / 2, 118, 22, secondaryStat, SystemTheme.Success);
            }

            if (!string.IsNullOrEmpty(hintText) && width >= 540)
            {
                ModernFontAtlas.DrawTextRight(canvas, hintText, x + width - 12, y + (height - 14) / 2,
                    180, ModernFontSize.Small, SystemTheme.MutedText, bg);
            }
        }
    }
}
