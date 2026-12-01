using System;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI
{
    public enum UiButtonVariant
    {
        Secondary,
        Primary,
        Ghost,
        Danger
    }

    /// <summary>
    /// Reusable zero-allocation ZonderqOS V3 UI controls and brand primitives
    /// (Plasma 6 / Fluent Design inspired, pure Canvas software primitives).
    /// </summary>
    public static class UiControls
    {
        /// <summary>
        /// Renders the distinctive ZonderqOS geometric "Z" emblem inside a sculpted
        /// rounded squircle badge. Zero heap allocations; scales cleanly from 18px to 72px.
        /// </summary>
        public static void DrawZonderqEmblem(Canvas canvas, int x, int y, int size, bool active = false)
        {
            if (canvas == null || size < 14)
                return;

            Color bg = active ? SystemTheme.AccentHover : SystemTheme.Accent;
            Color topHighlight = Color.FromArgb(
                Math.Min(255, bg.R + 36),
                Math.Min(255, bg.G + 36),
                Math.Min(255, bg.B + 38));
            Color bottomShade = Color.FromArgb(
                Math.Max(0, bg.R - 30),
                Math.Max(0, bg.G - 30),
                Math.Max(0, bg.B - 24));
            int radius = Math.Max(4, size / 4);

            UiPainter.RoundedFill(canvas, x, y, size, size, radius, bg);
            if (size >= 20)
            {
                int sheenW = Math.Max(2, size - radius * 2);
                canvas.DrawFilledRectangle(topHighlight, x + radius, y + 1, sheenW, 1);
                canvas.DrawFilledRectangle(bottomShade, x + radius, y + size - 2, sheenW, 1);
            }

            // Crisp geometric "Z" monogram in bright white (or dark ink if custom accent is very bright)
            int lum = (bg.R * 299 + bg.G * 587 + bg.B * 114) / 1000;
            Color fg = lum > 175 ? Color.FromArgb(16, 22, 32) : Color.FromArgb(248, 251, 255);
            Color accentDot = lum > 175
                ? Color.FromArgb(30, 88, 168)
                : Color.FromArgb(Math.Min(255, bg.R + 115), Math.Min(255, bg.G + 115), Math.Min(255, bg.B + 115));

            int pad = Math.Max(4, size * 23 / 100);
            int stroke = Math.Max(2, size * 13 / 100);
            int innerX = x + pad;
            int innerY = y + pad;
            int innerW = Math.Max(6, size - pad * 2);
            int innerH = Math.Max(6, size - pad * 2);

            // Top bar of Z
            canvas.DrawFilledRectangle(fg, innerX, innerY, innerW, stroke);
            // Bottom bar of Z
            canvas.DrawFilledRectangle(fg, innerX, innerY + innerH - stroke, innerW, stroke);

            // Smooth stepped diagonal bar from top-right to bottom-left
            int diagTop = innerY + stroke - 1;
            int diagH = Math.Max(2, innerH - stroke * 2 + 2);
            int diagSpanX = Math.Max(1, innerW - stroke);
            for (int row = 0; row < diagH; row++)
            {
                int px = innerX + diagSpanX - (diagSpanX * row) / Math.Max(1, diagH - 1);
                canvas.DrawFilledRectangle(fg, px, diagTop + row, stroke + 1, 1);
            }

            // Signature subtle corner node (bottom-right geometric accent)
            if (size >= 24)
            {
                int dot = Math.Max(2, stroke);
                canvas.DrawFilledRectangle(accentDot, innerX + innerW - dot, innerY + innerH - stroke - dot - 2, dot, dot);
            }
        }

        /// <summary>
        /// Renders a modern Fluent / Plasma pill Toggle Switch (ON = accent track + right thumb,
        /// OFF = slate track + left thumb).
        /// </summary>
        public static void DrawToggleSwitch(Canvas canvas, int x, int y, int width, int height, bool isOn, bool hovered)
        {
            if (canvas == null || width < 28 || height < 16)
                return;

            int radius = height / 2;
            Color trackBg = isOn
                ? (hovered ? SystemTheme.AccentHover : SystemTheme.Accent)
                : (hovered ? SystemTheme.PanelHover : SystemTheme.InputBackground);
            Color trackBorder = isOn
                ? SystemTheme.AccentBorder
                : (hovered ? SystemTheme.Accent : SystemTheme.Border);

            UiPainter.RoundedPanel(canvas, x, y, width, height, radius, trackBg, trackBorder);

            int pad = 3;
            int knobSize = Math.Max(10, height - pad * 2);
            int knobX = isOn ? (x + width - pad - knobSize) : (x + pad);
            int knobY = y + pad;
            Color knobColor = isOn
                ? Color.FromArgb(250, 252, 255)
                : (SystemTheme.IsLightTheme ? Color.FromArgb(100, 114, 132) : Color.FromArgb(176, 190, 206));

            UiPainter.RoundedFill(canvas, knobX, knobY, knobSize, knobSize, knobSize / 2, knobColor);
        }

        /// <summary>
        /// Renders an interactive horizontal Slider with filled track and rounded thumb.
        /// </summary>
        public static void DrawSlider(Canvas canvas, int x, int y, int width, int height,
            int value, int min, int max, Color fillColor, bool hovered)
        {
            if (canvas == null || width < 32 || height < 14)
                return;

            int clamped = Math.Max(min, Math.Min(max, value));
            int range = Math.Max(1, max - min);
            int trackH = 6;
            int trackY = y + (height - trackH) / 2;
            int thumbSize = Math.Min(height - 2, 16);
            int usableW = Math.Max(4, width - thumbSize);
            int fillW = (usableW * (clamped - min)) / range;

            UiPainter.RoundedPanel(canvas, x, trackY, width, trackH, 3,
                SystemTheme.InputBackground, SystemTheme.Border);
            if (fillW > 0)
                UiPainter.RoundedFill(canvas, x + 1, trackY + 1, Math.Min(width - 2, fillW + thumbSize / 2), trackH - 2, 2, fillColor);

            int thumbX = x + fillW;
            int thumbY = y + (height - thumbSize) / 2;
            Color thumbBg = hovered ? Color.FromArgb(255, 255, 255) : Color.FromArgb(242, 246, 252);
            UiPainter.RoundedPanel(canvas, thumbX, thumbY, thumbSize, thumbSize, thumbSize / 2,
                thumbBg, hovered ? SystemTheme.AccentHover : fillColor);
            if (thumbSize >= 12)
                UiPainter.RoundedFill(canvas, thumbX + 4, thumbY + 4, thumbSize - 8, thumbSize - 8, 2, fillColor);
        }

        public static int ValueFromSliderX(int mouseX, int sliderX, int sliderWidth, int min, int max)
        {
            int thumbSize = 16;
            int usable = Math.Max(1, sliderWidth - thumbSize);
            int rel = Math.Max(0, Math.Min(usable, mouseX - sliderX - thumbSize / 2));
            return min + (rel * (max - min)) / usable;
        }

        /// <summary>
        /// Renders a modern Dropdown selector with vector chevron.
        /// </summary>
        public static void DrawDropdown(Canvas canvas, int x, int y, int width, int height,
            string value, bool open, bool hovered)
        {
            if (canvas == null || width < 40 || height < 22)
                return;

            Color bg = open
                ? SystemTheme.SurfaceSelected
                : (hovered ? SystemTheme.PanelHover : SystemTheme.InputBackground);
            Color border = open || hovered ? SystemTheme.Accent : SystemTheme.Border;

            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.ButtonRadius, bg, border);
            int textY = y + Math.Max(3, (height - 14) / 2);
            ModernFontAtlas.DrawTextClipped(canvas, value ?? string.Empty,
                x + 12, textY, Math.Max(16, width - 34), ModernFontSize.Small, SystemTheme.PrimaryText, bg);

            // Vector chevron on right
            int cx = x + width - 16;
            int cy = y + height / 2;
            Color chev = open ? SystemTheme.Accent : SystemTheme.MutedText;
            if (open)
            {
                canvas.DrawLine(chev, cx - 4, cy + 2, cx, cy - 2);
                canvas.DrawLine(chev, cx, cy - 2, cx + 4, cy + 2);
            }
            else
            {
                canvas.DrawLine(chev, cx - 4, cy - 2, cx, cy + 2);
                canvas.DrawLine(chev, cx, cy + 2, cx + 4, cy - 2);
            }
        }

        /// <summary>
        /// Renders a rich Selection Card with mini 3-color preview swatch (for Themes, Wallpapers, Profiles).
        /// </summary>
        public static void DrawSelectionCard(Canvas canvas, int x, int y, int width, int height,
            string title, string subtitle, Color bgPreview, Color surfacePreview, Color accentPreview,
            bool selected, bool hovered)
        {
            if (canvas == null || width < 60 || height < 44)
                return;

            Color cardBg = selected
                ? SystemTheme.SurfaceSelected
                : (hovered ? SystemTheme.PanelHover : SystemTheme.PanelSurface);
            Color border = selected
                ? SystemTheme.AccentBorder
                : (hovered ? SystemTheme.Accent : SystemTheme.Border);

            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius, cardBg, border);
            if (selected)
                canvas.DrawFilledRectangle(SystemTheme.Accent, x + 8, y + 1, Math.Max(4, width - 16), 2);

            // Mini desktop/window color preview thumbnail on left
            int swW = Math.Min(42, Math.Max(28, width / 4));
            int swH = Math.Min(30, height - 16);
            int swX = x + 10;
            int swY = y + (height - swH) / 2;
            UiPainter.RoundedPanel(canvas, swX, swY, swW, swH, 5, bgPreview, border);
            UiPainter.RoundedFill(canvas, swX + 4, swY + 4, Math.Max(8, swW - 12), Math.Max(6, swH - 12), 3, surfacePreview);
            canvas.DrawFilledRectangle(accentPreview, swX + 4, swY + 4, Math.Max(8, swW - 12), 4);
            canvas.DrawFilledRectangle(accentPreview, swX + swW - 10, swY + swH - 8, 6, 4);

            int textX = swX + swW + 10;
            int textW = Math.Max(24, width - (textX - x) - (selected ? 26 : 10));
            if (string.IsNullOrEmpty(subtitle) || height < 52)
            {
                ModernFontAtlas.DrawTextClipped(canvas, title ?? string.Empty,
                    textX, y + Math.Max(6, (height - 14) / 2), textW, ModernFontSize.Small, SystemTheme.PrimaryText, cardBg);
            }
            else
            {
                ModernFontAtlas.DrawTextClipped(canvas, title ?? string.Empty,
                    textX, y + 10, textW, ModernFontSize.Small, SystemTheme.PrimaryText, cardBg);
                ModernFontAtlas.DrawTextClipped(canvas, subtitle,
                    textX, y + 29, textW, ModernFontSize.Small, SystemTheme.MutedText, cardBg);
            }

            if (selected && width >= 90)
            {
                int badgeX = x + width - 20;
                int badgeY = y + (height - 12) / 2;
                UiPainter.RoundedFill(canvas, badgeX, badgeY, 12, 12, 6, SystemTheme.Accent);
                canvas.DrawFilledRectangle(Color.White, badgeX + 4, badgeY + 4, 4, 4);
            }
        }

        /// <summary>
        /// Renders a modern segmented/pill Tab button.
        /// </summary>
        public static void DrawTabPill(Canvas canvas, int x, int y, int width, int height,
            string label, bool active, bool hovered)
        {
            if (canvas == null || width < 20 || height < 18)
                return;

            Color bg = active
                ? SystemTheme.Accent
                : (hovered ? SystemTheme.PanelHover : SystemTheme.ButtonBackground);
            Color border = active
                ? SystemTheme.AccentBorder
                : (hovered ? SystemTheme.Accent : SystemTheme.Border);
            int lum = (bg.R * 299 + bg.G * 587 + bg.B * 114) / 1000;
            Color fg = active
                ? (lum > 175 ? Color.FromArgb(16, 22, 32) : Color.White)
                : (hovered ? SystemTheme.PrimaryText : SystemTheme.SecondaryText);

            UiPainter.RoundedPanel(canvas, x, y, width, height, Math.Min(height / 2, UiMetrics.ButtonRadius), bg, border);
            int ty = y + Math.Max(2, (height - 14) / 2);
            ModernFontAtlas.DrawTextCentered(canvas, label ?? string.Empty, x + 4, ty,
                Math.Max(12, width - 8), ModernFontSize.Small, fg, bg);
        }

        /// <summary>
        /// Renders a clean rounded Status Indicator pill with colored live status dot.
        /// </summary>
        public static void DrawStatusPill(Canvas canvas, int x, int y, int width, int height,
            string label, Color dotColor)
        {
            if (canvas == null || width < 36 || height < 20)
                return;

            Color bg = SystemTheme.ButtonBackground;
            UiPainter.RoundedPanel(canvas, x, y, width, height, Math.Min(height / 2, UiMetrics.ButtonRadius),
                bg, SystemTheme.Border);
            int dotY = y + (height - 7) / 2;
            UiPainter.RoundedFill(canvas, x + 9, dotY, 7, 7, 3, dotColor);
            int ty = y + Math.Max(2, (height - 14) / 2);
            ModernFontAtlas.DrawTextClipped(canvas, label ?? string.Empty, x + 22, ty,
                Math.Max(14, width - 28), ModernFontSize.Small, dotColor, bg);
        }

        /// <summary>
        /// Renders a unified V3 Button (Primary, Secondary, Ghost, Danger) with optional tinted icon.
        /// </summary>
        public static void DrawButton(Canvas canvas, int x, int y, int width, int height,
            string label, IconType? icon, UiButtonVariant variant, bool hovered, bool pressed = false)
        {
            if (canvas == null || width < 16 || height < 18)
                return;

            Color bg;
            Color border;
            Color fg;

            switch (variant)
            {
                case UiButtonVariant.Primary:
                    bg = pressed ? SystemTheme.AccentBorder : (hovered ? SystemTheme.AccentHover : SystemTheme.Accent);
                    border = SystemTheme.AccentBorder;
                    int lum = (bg.R * 299 + bg.G * 587 + bg.B * 114) / 1000;
                    fg = lum > 175 ? Color.FromArgb(16, 22, 32) : Color.FromArgb(248, 251, 255);
                    break;
                case UiButtonVariant.Danger:
                    bg = pressed || hovered
                        ? (SystemTheme.IsLightTheme ? Color.FromArgb(236, 198, 202) : Color.FromArgb(132, 42, 52))
                        : (SystemTheme.IsLightTheme ? Color.FromArgb(248, 232, 234) : Color.FromArgb(62, 28, 34));
                    border = hovered ? UiPalette.DangerBorder : SystemTheme.Error;
                    fg = hovered && !SystemTheme.IsLightTheme ? Color.White : SystemTheme.Error;
                    break;
                case UiButtonVariant.Ghost:
                    bg = pressed ? SystemTheme.SurfaceSelected : (hovered ? SystemTheme.PanelHover : SystemTheme.Surface);
                    border = hovered ? SystemTheme.Border : bg;
                    fg = hovered ? SystemTheme.PrimaryText : SystemTheme.SecondaryText;
                    break;
                default:
                    bg = pressed ? SystemTheme.SurfaceSelected : (hovered ? SystemTheme.PanelHover : SystemTheme.ButtonBackground);
                    border = hovered ? SystemTheme.Accent : SystemTheme.Border;
                    fg = SystemTheme.PrimaryText;
                    break;
            }

            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.ButtonRadius, bg, border);
            int ty = y + Math.Max(2, (height - 14) / 2);

            if (icon.HasValue && width >= 44)
            {
                int iconSize = Math.Min(18, Math.Max(14, height - 12));
                int ix = string.IsNullOrEmpty(label) ? x + (width - iconSize) / 2 : x + 10;
                int iy = y + (height - iconSize) / 2;
                IconManager.DrawTinted(canvas, icon.Value, ix, iy, iconSize, iconSize, fg, bg);
                if (!string.IsNullOrEmpty(label))
                {
                    ModernFontAtlas.DrawTextClipped(canvas, label, ix + iconSize + 7, ty,
                        Math.Max(12, width - (iconSize + 24)), ModernFontSize.Small, fg, bg);
                }
            }
            else if (!string.IsNullOrEmpty(label))
            {
                ModernFontAtlas.DrawTextCentered(canvas, label, x + 6, ty,
                    Math.Max(12, width - 12), ModernFontSize.Small, fg, bg);
            }
        }

        /// <summary>
        /// Convenience V4 Button overload supporting primary/secondary/disabled states cleanly.
        /// </summary>
        public static void DrawButton(Canvas canvas, int x, int y, int width, int height,
            string label, bool primary, bool hovered, bool pressed, bool disabled)
        {
            if (canvas == null || width < 16 || height < 18)
                return;

            if (disabled)
            {
                Color bg = SystemTheme.Surface;
                UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.ButtonRadius, bg, SystemTheme.Border);
                if (!string.IsNullOrEmpty(label))
                {
                    int ty = y + Math.Max(2, (height - 14) / 2);
                    ModernFontAtlas.DrawTextCentered(canvas, label, x + 6, ty,
                        Math.Max(12, width - 12), ModernFontSize.Small, SystemTheme.MutedText, bg);
                }
                return;
            }

            DrawButton(canvas, x, y, width, height, label, null,
                primary ? UiButtonVariant.Primary : UiButtonVariant.Secondary, hovered, pressed);
        }

        /// <summary>
        /// Renders a unified App Section Header with title, subtitle, and subtle divider line.
        /// </summary>
        public static void DrawSectionHeader(Canvas canvas, int x, int y, int width,
            string title, string subtitle, Color surfaceBg)
        {
            if (canvas == null || width < 40)
                return;

            UiTypography.DisplayHeading(canvas, title ?? string.Empty, x, y, width, SystemTheme.PrimaryText, surfaceBg);
            if (!string.IsNullOrEmpty(subtitle))
            {
                ModernFontAtlas.DrawTextClipped(canvas, subtitle, x, y + 29, width,
                    ModernFontSize.Small, SystemTheme.MutedText, surfaceBg);
            }
            canvas.DrawLine(SystemTheme.Border, x, y + 50, x + width, y + 50);
        }

        /// <summary>
        /// Renders a unified elevated modal Dialog Frame with shadow, rounded body, and header accent bar.
        /// </summary>
        public static void DrawDialogFrame(Canvas canvas, int x, int y, int width, int height,
            string title, string subtitle)
        {
            if (canvas == null || width < 120 || height < 80)
                return;

            UiPainter.Shadow(canvas, x, y, width, height, UiMetrics.WindowRadius);
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.WindowRadius,
                SystemTheme.PanelSurface, SystemTheme.AccentBorder);
            UiPainter.RoundedTop(canvas, x + 1, y + 1, width - 2, 42, UiMetrics.WindowRadius - 1,
                SystemTheme.WindowTitlebar);
            canvas.DrawFilledRectangle(SystemTheme.Accent, x + 14, y + 1, Math.Max(8, width - 28), 2);
            UiTypography.Heading(canvas, title ?? string.Empty, x + 16, y + 9,
                Math.Max(40, width - 32), SystemTheme.PrimaryText, SystemTheme.WindowTitlebar);
            canvas.DrawLine(SystemTheme.Border, x + 1, y + 43, x + width - 2, y + 43);

            if (!string.IsNullOrEmpty(subtitle))
            {
                ModernFontAtlas.DrawTextClipped(canvas, subtitle, x + 16, y + 52,
                    Math.Max(40, width - 32), ModernFontSize.Small, SystemTheme.MutedText, SystemTheme.PanelSurface);
            }
        }

        /// <summary>
        /// Lightweight zero-allocation theme-aware layered geometric backdrop for Login, Lock,
        /// and solid-mode Desktop wallpapers. Uses coarse horizontal bands (12px steps) + clean
        /// geometric accent blocks — fast on software Canvas with zero blur or allocations.
        /// </summary>
        public static void DrawThemeBackdrop(Canvas canvas, int width, int height)
        {
            if (canvas == null || width <= 0 || height <= 0)
                return;

            Color top;
            Color bottom;
            Color glowA;
            Color glowB;

            switch (SystemTheme.EffectiveThemeId)
            {
                case SystemTheme.ThemeZonderqLight:
                    top = Color.FromArgb(216, 229, 246);
                    bottom = Color.FromArgb(236, 242, 250);
                    glowA = Color.FromArgb(196, 218, 245);
                    glowB = Color.FromArgb(206, 224, 246);
                    break;
                case SystemTheme.ThemeOledMidnight:
                    top = Color.FromArgb(3, 5, 9);
                    bottom = Color.FromArgb(12, 14, 20);
                    glowA = Color.FromArgb(28, 22, 10);
                    glowB = Color.FromArgb(18, 16, 12);
                    break;
                case SystemTheme.ThemeCyberpunkNeon:
                    top = Color.FromArgb(14, 9, 28);
                    bottom = Color.FromArgb(30, 14, 46);
                    glowA = Color.FromArgb(56, 18, 58);
                    glowB = Color.FromArgb(20, 44, 68);
                    break;
                case SystemTheme.ThemeNordicFrost:
                    top = Color.FromArgb(15, 24, 35);
                    bottom = Color.FromArgb(26, 40, 54);
                    glowA = Color.FromArgb(24, 52, 70);
                    glowB = Color.FromArgb(20, 38, 54);
                    break;
                case SystemTheme.ThemeRetroClassic:
                    top = Color.FromArgb(14, 34, 42);
                    bottom = Color.FromArgb(20, 52, 60);
                    glowA = Color.FromArgb(18, 66, 72);
                    glowB = Color.FromArgb(24, 44, 56);
                    break;
                case SystemTheme.ThemeEmeraldForest:
                    top = Color.FromArgb(10, 22, 17);
                    bottom = Color.FromArgb(18, 36, 28);
                    glowA = Color.FromArgb(20, 52, 38);
                    glowB = Color.FromArgb(14, 34, 26);
                    break;
                case SystemTheme.ThemeCustom:
                    Color a = SystemTheme.Accent;
                    top = Color.FromArgb(Math.Max(10, a.R / 10), Math.Max(12, a.G / 10), Math.Max(18, a.B / 9));
                    bottom = Color.FromArgb(Math.Max(16, a.R / 6), Math.Max(20, a.G / 6), Math.Max(28, a.B / 5));
                    glowA = Color.FromArgb(Math.Max(22, a.R / 4), Math.Max(24, a.G / 4), Math.Max(34, a.B / 4));
                    glowB = Color.FromArgb(Math.Max(18, a.R / 5), Math.Max(20, a.G / 5), Math.Max(30, a.B / 5));
                    break;
                default: // Zonderq Dark
                    top = Color.FromArgb(11, 17, 27);
                    bottom = Color.FromArgb(22, 32, 48);
                    glowA = Color.FromArgb(24, 46, 76);
                    glowB = Color.FromArgb(30, 34, 62);
                    break;
            }

            // Fast 16-band vertical gradient (only 16 DrawFilledRectangle calls total!)
            const int bands = 16;
            int bandH = Math.Max(1, (height + bands - 1) / bands);
            for (int i = 0; i < bands; i++)
            {
                int y = i * bandH;
                if (y >= height) break;
                int h = Math.Min(bandH, height - y);
                int r = top.R + ((bottom.R - top.R) * i) / (bands - 1);
                int g = top.G + ((bottom.G - top.G) * i) / (bands - 1);
                int b = top.B + ((bottom.B - top.B) * i) / (bands - 1);
                canvas.DrawFilledRectangle(Color.FromArgb(r, g, b), 0, y, width, h);
            }

            // Subtle architectural geometric accent panels (modern Fluent/Plasma feel, zero per-pixel loops)
            int panelW = Math.Max(160, width * 38 / 100);
            int panelH = Math.Max(120, height * 44 / 100);
            UiPainter.RoundedFill(canvas, -panelW / 4, -panelH / 4, panelW, panelH, 32, glowA);
            UiPainter.RoundedFill(canvas, width - panelW * 3 / 4, height - panelH * 3 / 4, panelW, panelH, 32, glowB);

            // Subtle accent horizon hairline
            int horizonY = height * 62 / 100;
            canvas.DrawFilledRectangle(glowA, 0, horizonY, width, 1);
        }
    }
}
