using System.Drawing;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// Opaque, allocation-free design tokens backed by ZonderqOS Theme Engine 2.0 (SystemTheme).
    /// Alpha blending is intentionally avoided: the Gen3 software canvas does not guarantee composited alpha.
    /// </summary>
    internal static class UiPalette
    {
        internal static Color WindowBackground => SystemTheme.WindowBackground;
        internal static Color WindowBorder => SystemTheme.WindowBorder;
        internal static Color WindowTitlebar => SystemTheme.WindowTitlebar;
        internal static Color Surface => SystemTheme.Surface;
        internal static Color SurfaceRaised => SystemTheme.SurfaceElevated;
        internal static Color SurfaceHover => SystemTheme.SurfaceHover;
        internal static Color SurfacePressed => SystemTheme.SurfaceSelected;
        internal static Color Sidebar => SystemTheme.SidebarSurface;
        internal static Color InputBackground => SystemTheme.InputBackground;
        internal static Color ButtonBackground => SystemTheme.ButtonBackground;
        internal static Color TaskbarBackground => SystemTheme.TaskbarBackground;
        internal static Color NotificationBackground => SystemTheme.NotificationBackground;
        internal static Color ChartBackground => SystemTheme.ChartBackground;
        internal static Color ChartGrid => SystemTheme.ChartGrid;
        internal static Color Border => SystemTheme.Border;
        internal static Color Text => SystemTheme.PrimaryText;
        internal static Color TextSecondary => SystemTheme.SecondaryText;
        internal static Color TextMuted => SystemTheme.MutedText;
        internal static Color Success => SystemTheme.Success;
        internal static Color Warning => SystemTheme.Warning;
        internal static Color Danger => SystemTheme.Error;
        internal static Color DisabledSurface => SystemTheme.IsLightTheme
            ? Color.FromArgb(226, 231, 238)
            : Color.FromArgb(27, 33, 41);
        internal static Color DisabledText => SystemTheme.IsLightTheme
            ? Color.FromArgb(128, 139, 151)
            : Color.FromArgb(103, 114, 126);
        internal static Color Scrim => SystemTheme.IsLightTheme
            ? Color.FromArgb(205, 211, 220)
            : Color.FromArgb(12, 16, 22);
        internal static Color DangerBorder => SystemTheme.IsLightTheme
            ? Color.FromArgb(168, 34, 44)
            : Color.FromArgb(242, 108, 116);
        internal static Color ShadowOuter => SystemTheme.IsLightTheme
            ? Color.FromArgb(196, 206, 218)
            : Color.FromArgb(10, 14, 20);
        internal static Color ShadowMiddle => SystemTheme.IsLightTheme
            ? Color.FromArgb(208, 217, 228)
            : Color.FromArgb(13, 18, 26);
        internal static Color ShadowInner => SystemTheme.IsLightTheme
            ? Color.FromArgb(218, 226, 236)
            : Color.FromArgb(16, 22, 31);

        internal static Color Accent => SystemTheme.Accent;
        internal static Color AccentHover => SystemTheme.AccentHover;
        internal static Color AccentBorder => SystemTheme.AccentBorder;
        internal static Color AccentSoft => SystemTheme.AccentSoft;
    }
}
