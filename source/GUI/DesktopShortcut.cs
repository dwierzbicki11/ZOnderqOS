using System;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// Modern V3 floating desktop shortcut (Plasma 6 / Windows 11 inspired):
    /// frameless sculpted squircle app icon badge at rest so the desktop wallpaper
    /// breathes naturally, with crisp selection/hover highlight and high-contrast label pill.
    /// </summary>
    public sealed class DesktopShortcut
    {
        private const int WidthValue = 96;
        private const int HeightValue = 86;
        private const int BadgeSize = 46;

        public int X { get; }
        public int Y { get; }
        public int Width => WidthValue;
        public int Height => HeightValue;
        public string Label { get; }
        public IconType Icon { get; }
        public Action OpenAction { get; }
        public bool IsSelected { get; set; }
        public bool IsHovered { get; set; }

        public DesktopShortcut(int x, int y, string label, IconType icon, Action openAction)
        {
            X = x;
            Y = y;
            Label = label ?? string.Empty;
            Icon = icon;
            OpenAction = openAction;
        }

        public bool Contains(int mouseX, int mouseY)
        {
            return mouseX >= X && mouseX < X + WidthValue && mouseY >= Y && mouseY < Y + HeightValue;
        }

        public void Open()
        {
            OpenAction?.Invoke();
        }

        public void Render(Canvas canvas)
        {
            if (canvas == null)
                return;

            // Frameless at rest so the wallpaper stays clean and modern;
            // hover and selection draw a crisp rounded focus card.
            if (IsSelected)
            {
                UiPainter.Shadow(canvas, X + 2, Y + 2, WidthValue - 4, HeightValue - 4, UiMetrics.TileRadius);
                UiPainter.RoundedPanel(canvas, X + 2, Y + 2, WidthValue - 4, HeightValue - 4,
                    UiMetrics.TileRadius, SystemTheme.SurfaceSelected, SystemTheme.AccentBorder);
                canvas.DrawFilledRectangle(SystemTheme.Accent, X + 18, Y + 3, WidthValue - 36, 2);
            }
            else if (IsHovered)
            {
                UiPainter.RoundedPanel(canvas, X + 2, Y + 2, WidthValue - 4, HeightValue - 4,
                    UiMetrics.TileRadius, SystemTheme.SurfaceHover, SystemTheme.Accent);
            }

            int badgeX = X + (WidthValue - BadgeSize) / 2;
            int badgeY = Y + 7;

            // Soft drop shadow directly under the sculpted squircle badge
            UiPainter.Shadow(canvas, badgeX, badgeY, BadgeSize, BadgeSize, 13);
            IconManager.DrawBadge(canvas, Icon, badgeX, badgeY, BadgeSize, 13);

            // Compact high-contrast floating caption pill (readable on dark or light wallpapers)
            Color labelBg = IsSelected
                ? SystemTheme.SurfaceSelected
                : IsHovered
                    ? SystemTheme.SurfaceHover
                    : (SystemTheme.IsLightTheme ? Color.FromArgb(242, 246, 252) : Color.FromArgb(16, 22, 32));
            Color labelFg = SystemTheme.PrimaryText;

            int textW = ModernFontAtlas.MeasureWidth(Label, ModernFontSize.Small);
            int pillW = Math.Min(WidthValue - 8, Math.Max(46, textW + 14));
            int pillX = X + (WidthValue - pillW) / 2;
            int pillY = Y + 60;

            if (IsSelected || IsHovered)
            {
                ModernFontAtlas.DrawTextCentered(canvas, Label, X + 6, pillY + 3, WidthValue - 12,
                    ModernFontSize.Small, labelFg, labelBg);
            }
            else
            {
                UiPainter.RoundedFill(canvas, pillX, pillY, pillW, 20, 6, labelBg);
                ModernFontAtlas.DrawTextCentered(canvas, Label, pillX + 4, pillY + 3, pillW - 8,
                    ModernFontSize.Small, labelFg, labelBg);
            }
        }
    }
}
