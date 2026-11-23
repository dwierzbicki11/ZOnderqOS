using System;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// Theme-aware modern desktop shortcut tile with high-contrast icon backing plate
    /// (ensuring crisp icon visibility on both dark and light wallpapers) and Noto Sans AA labels.
    /// </summary>
    public sealed class DesktopShortcut
    {
        private const int WidthValue = 94;
        private const int HeightValue = 90;
        private const int IconSize = 42;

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
            Color panel;
            Color border;

            if (IsSelected)
            {
                panel = SystemTheme.SurfaceSelected;
                border = SystemTheme.AccentBorder;
            }
            else if (IsHovered)
            {
                panel = SystemTheme.SurfaceHover;
                border = SystemTheme.Accent;
            }
            else
            {
                panel = SystemTheme.Surface;
                border = SystemTheme.Border;
            }

            // Subtle rounded card separates shortcut cleanly from any wallpaper brightness
            UiPainter.Shadow(canvas, X + 2, Y + 2, WidthValue - 4, HeightValue - 4, UiMetrics.TileRadius);
            UiPainter.RoundedPanel(canvas, X + 2, Y + 2, WidthValue - 4, HeightValue - 4,
                UiMetrics.TileRadius, panel, border);

            if (IsSelected)
                canvas.DrawFilledRectangle(SystemTheme.Accent, X + 14, Y + 3, WidthValue - 28, 2);

            int iconX = X + (WidthValue - IconSize) / 2;
            int iconY = Y + 9;

            // High-contrast icon plate ensures dark/outlined PNG assets remain vividly legible on dark themes
            Color plateBg = IsSelected ? SystemTheme.IconPlate : SystemTheme.IconPlate;
            Color plateBorder = IsSelected ? SystemTheme.AccentBorder : SystemTheme.IconPlateBorder;
            UiPainter.RoundedPanel(canvas, iconX - 6, iconY - 3, IconSize + 12, IconSize + 6,
                UiMetrics.TileRadius, plateBg, plateBorder);
            IconManager.DrawScaled(canvas, Icon, iconX, iconY, IconSize, IconSize);

            // Clean Noto Sans caption strip
            Color labelBg = IsSelected ? SystemTheme.SurfaceSelected : SystemTheme.SurfaceElevated;
            UiPainter.RoundedFill(canvas, X + 6, Y + 60, WidthValue - 12, 22, 4, labelBg);
            ModernFontAtlas.DrawTextCentered(canvas, Label, X + 8, Y + 64, WidthValue - 16,
                ModernFontSize.Small, SystemTheme.PrimaryText, labelBg);
        }
    }
}
