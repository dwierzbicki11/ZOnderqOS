using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI.Apps
{
    /// <summary>
    /// Compact network diagnostics view kept for Settings compatibility links.
    /// </summary>
    public sealed class NetworkAdvancedApp : Application
    {
        private static Color Surface => SystemTheme.WindowBackground;
        private static Color Panel => SystemTheme.PanelSurface;
        private static Color TextColor => SystemTheme.PrimaryText;
        private static Color Muted => SystemTheme.MutedText;

        public NetworkAdvancedApp(int x, int y) : base("Network Diagnostics")
        {
            Window = new Window(x, y, 560, 248, "Network Diagnostics");
            Window.CloseAction = Close;
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            if (key != null && key.Key == ConsoleKeyEx.Escape)
                Close();
        }

        public override void Render(Canvas canvas)
        {
            if (Window == null || !Window.Visible || Window.IsMinimized)
                return;

            base.Render(canvas);
            int wx = Window.X;
            int wy = Window.Y + 38;
            int ww = Window.Width;
            int wh = Window.Height - 39;
            canvas.DrawFilledRectangle(Surface, wx + 1, wy, ww - 2, wh);

            UiComponents.DrawAppBanner(canvas, wx + 14, wy + 10, ww - 28, 52,
                IconType.Network, "Network Diagnostics",
                "CLI reference and live link status", SystemTheme.Accent);

            UiComponents.DrawDashboardCard(canvas, wx + 14, wy + 70, ww - 28, wh - 84,
                "TERMINAL COMMANDS", SystemTheme.Accent);

            ModernFontAtlas.DrawTextClipped(canvas, "net info / net dhcp / ip info / ping <host>",
                wx + 26, wy + 104, ww - 52, ModernFontSize.Small, TextColor, Panel);
            ModernFontAtlas.DrawTextClipped(canvas, "dns <domain> / httpget <https://url>",
                wx + 26, wy + 124, ww - 52, ModernFontSize.Small, Muted, Panel);
            ModernFontAtlas.DrawTextClipped(canvas, "zupdate check / zupdate ota-download / zupdate install",
                wx + 26, wy + 144, ww - 52, ModernFontSize.Small, Muted, Panel);

            UiComponents.DrawStatusBadge(canvas, wx + 26, wy + 172, 134, 24,
                Network.IsReady ? "STATUS: ONLINE" : "STATUS: OFFLINE",
                Network.IsReady ? SystemTheme.Success : SystemTheme.Warning);
        }
    }
}
