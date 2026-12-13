using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI.Apps
{
    /// <summary>
    /// Shared fixed-layout shell for advanced settings tools. Rendering uses fixed
    /// strings and cached snapshots; filesystem/hardware queries happen only on open,
    /// F5 or an explicit action.
    /// </summary>
    public abstract class SettingsToolWindow : Application
    {
        protected static Color Surface => SystemTheme.WindowBackground;
        protected static Color Panel => SystemTheme.SurfaceElevated;
        protected static Color PanelHover => SystemTheme.SurfaceHover;
        protected static Color Border => SystemTheme.Border;
        protected static Color Text => SystemTheme.PrimaryText;
        protected static Color Muted => SystemTheme.MutedText;
        protected static Color Good => SystemTheme.Success;
        protected static Color Warning => SystemTheme.Warning;
        protected static Color Danger => SystemTheme.Error;

        protected int LastMouseX = -1;
        protected int LastMouseY = -1;
        protected string StatusMessage = "READY";
        protected Color StatusColor = Good;
        private readonly string headerName;

        protected SettingsToolWindow(string appName, string title, int x, int y, int width = 900, int height = 620)
            : base(appName)
        {
            headerName = string.IsNullOrEmpty(appName) ? "SETTINGS" : appName.ToUpperInvariant();
            Window = new Window(x, y, width, height, title);
            Window.CloseAction = Close;
        }

        protected Color Accent
        {
            get { return global::ZonderqOS.GUI.SystemTheme.Accent; }
        }

        private int scrollRemainder;

        /// <summary>Wheel: whole steps (3 per notch) are forwarded to <see cref="OnScroll"/>.</summary>
        public override void HandleScroll(int mouseX, int mouseY, int delta)
        {
            int steps = global::ZonderqOS.GUI.ScrollInput.ToSteps(delta, 3, ref scrollRemainder);
            if (steps != 0)
                OnScroll(steps);
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            if (key == null)
                return;
            if (key.Key == ConsoleKeyEx.Escape)
            {
                Close();
                return;
            }
            if (key.Key == ConsoleKeyEx.F5)
            {
                RefreshData();
                SetStatus("REFRESHED", Good);
                return;
            }
            OnKeyboard(key);
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            LastMouseX = mouseX;
            LastMouseY = mouseY;
            Window?.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked);
            if (!IsRunning || Window == null || !Window.Visible || Window.IsMinimized)
                return;
            if (leftClicked && !leftWasClicked)
                OnClick(mouseX, mouseY);
        }

        public override void Render(Canvas canvas)
        {
            if (!IsRunning || Window == null || !Window.Visible || Window.IsMinimized)
                return;

            Window.Render(canvas);
            int top = Window.Y + 39;
            canvas.DrawFilledRectangle(Surface, Window.X + 1, top, Window.Width - 2, Window.Height - 40);
            RenderHeader(canvas);
            RenderContent(canvas);
            RenderStatus(canvas);
        }

        protected virtual IconType HeaderIcon => IconType.Settings;

        protected virtual void RenderHeader(Canvas canvas)
        {
            UiComponents.DrawAppBanner(canvas, Window.X + 22, Window.Y + 46,
                System.Math.Max(100, Window.Width - 44), 56,
                HeaderIcon, headerName, "F5 Refresh  |  Esc Close", Accent);
        }

        protected void DrawRow(Canvas canvas, int row, IconType icon, string title, string description,
            string value, Color valueColor)
        {
            int x = Window.X + 22;
            int y = RowY(row);
            int width = Window.Width - 44;
            bool hover = Hit(LastMouseX, LastMouseY, x, y, width, 58);
            Color cardBg = hover ? PanelHover : Panel;
            UiPainter.RoundedPanel(canvas, x, y, width, 58, UiMetrics.TileRadius, cardBg, hover ? Accent : Border);
            if (hover)
                UiPainter.RoundedFill(canvas, x + 2, y + 8, 3, 42, 1, Accent);

            IconManager.DrawBadge(canvas, icon, x + 12, y + 14, 30, 8);
            int chipWidth = System.Math.Min(220, System.Math.Max(110, width / 4));
            int textWidth = System.Math.Max(80, width - chipWidth - 78);
            ModernFontAtlas.DrawTextClipped(canvas, title, x + 52, y + 10, textWidth, ModernFontSize.Body, Text, cardBg);
            ModernFontAtlas.DrawTextClipped(canvas, description, x + 52, y + 32, textWidth, ModernFontSize.Small, Muted, cardBg);

            int chipX = x + width - chipWidth - 12;
            Color chipBg = SystemTheme.ButtonBackground;
            UiPainter.RoundedPanel(canvas, chipX, y + 12, chipWidth, 34, UiMetrics.ButtonRadius, chipBg, Border);
            ModernFontAtlas.DrawTextCentered(canvas, value ?? string.Empty, chipX + 7, y + 21,
                System.Math.Max(20, chipWidth - 14), ModernFontSize.Small, valueColor, chipBg);
        }

        protected void DrawNumericRow(Canvas canvas, int row, IconType icon, string title, string description,
            ulong value, string suffix)
        {
            DrawRow(canvas, row, icon, title, description, string.Empty, Text);
            int x = Window.X + 22;
            int width = Window.Width - 44;
            int chipWidth = System.Math.Min(220, System.Math.Max(110, width / 4));
            int chipX = x + width - chipWidth - 12;
            int numberWidth = SmallTextRenderer.WidthUInt(value);
            int suffixWidth = string.IsNullOrEmpty(suffix) ? 0 : SmallTextRenderer.Width(suffix) + 6;
            int drawX = chipX + System.Math.Max(8, (chipWidth - numberWidth - suffixWidth) / 2);
            SmallTextRenderer.DrawUInt(canvas, value, drawX, RowY(row) + 26, Text);
            if (!string.IsNullOrEmpty(suffix))
                SmallTextRenderer.Draw(canvas, suffix, drawX + numberWidth + 6, RowY(row) + 26, Muted);
        }

        protected void RenderStatus(Canvas canvas)
        {
            int x = Window.X + 22;
            int y = Window.Y + Window.Height - 39;
            int width = Window.Width - 44;
            UiPainter.RoundedPanel(canvas, x, y, width, 26, UiMetrics.ButtonRadius, Panel, Border);
            UiPainter.RoundedFill(canvas, x + 9, y + 9, 8, 8, 4, StatusColor);
            ModernFontAtlas.DrawTextClipped(canvas, StatusMessage, x + 24, y + 6,
                System.Math.Max(40, width - 34), ModernFontSize.Small, StatusColor, Panel);
        }

        protected int RowY(int row)
        {
            return Window.Y + 114 + row * 64;
        }

        protected int HitRow(int mouseX, int mouseY, int rowCount)
        {
            int x = Window.X + 22;
            int width = Window.Width - 44;
            for (int i = 0; i < rowCount; i++)
            {
                if (Hit(mouseX, mouseY, x, RowY(i), width, 58))
                    return i;
            }
            return -1;
        }

        protected static bool Hit(int px, int py, int x, int y, int width, int height)
        {
            return px >= x && px < x + width && py >= y && py < y + height;
        }

        protected void SetStatus(string message, Color color)
        {
            StatusMessage = string.IsNullOrEmpty(message) ? "READY" : message;
            StatusColor = color;
        }

        protected abstract void RenderContent(Canvas canvas);
        protected abstract void RefreshData();
        protected virtual void OnClick(int mouseX, int mouseY) { }
        protected virtual void OnKeyboard(KeyEvent key) { }
        /// <summary>Wheel scroll in rows/lines; positive = down. Default: ignored.</summary>
        protected virtual void OnScroll(int steps) { }
    }
}
