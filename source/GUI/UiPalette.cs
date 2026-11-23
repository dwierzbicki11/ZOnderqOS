using System.Drawing;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// Opaque, allocation-free colors backed by ZonderqOS Theme Engine 2.0 (SystemTheme).
    /// Alpha blending is intentionally avoided: the Gen3 software canvas does not guarantee composited alpha.
    /// </summary>
    internal static class UiPalette
    {
        internal static Color Surface => SystemTheme.Surface;
        internal static Color SurfaceRaised => SystemTheme.PanelSurface;
        internal static Color SurfaceHover => SystemTheme.PanelHover;
        internal static Color SurfacePressed => SystemTheme.AccentSoft;
        internal static Color Border => SystemTheme.Border;
        internal static Color Text => SystemTheme.TextPrimary;
        internal static Color TextMuted => SystemTheme.TextMuted;
        internal static readonly Color Danger = Color.FromArgb(176, 63, 76);
        internal static readonly Color DangerBorder = Color.FromArgb(228, 88, 102);
        internal static readonly Color ShadowOuter = Color.FromArgb(12, 17, 24);
        internal static readonly Color ShadowMiddle = Color.FromArgb(15, 20, 29);
        internal static readonly Color ShadowInner = Color.FromArgb(18, 24, 33);

        internal static Color Accent => SystemTheme.Accent;
        internal static Color AccentBorder => SystemTheme.AccentBorder;
        internal static Color AccentSoft => SystemTheme.AccentSoft;
    }
}
