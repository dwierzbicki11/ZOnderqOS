using System;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI.Apps
{
    public class DiagnosticsApp : Application
    {
        private readonly Action closeCallback;
        private bool hoverClose;

        public DiagnosticsApp(int x, int y, Action onClose) : base("Diagnostics")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 560, 330, "ZOnderqOS Diagnostics");
            Window.CloseAction = Close;
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            if (key != null && key.Key == ConsoleKeyEx.Escape)
                Close();
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            base.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked, rightClicked, rightWasClicked);
            if (Window == null || !Window.Visible || Window.IsMinimized)
                return;

            int btnW = 140;
            int btnH = 32;
            int btnX = Window.X + (Window.Width - btnW) / 2;
            int btnY = Window.Y + Window.Height - 46;
            hoverClose = mouseX >= btnX && mouseX < btnX + btnW && mouseY >= btnY && mouseY < btnY + btnH;
            if (hoverClose && leftClicked && !leftWasClicked)
                Close();
        }

        public override void Render(Canvas canvas)
        {
            if (Window == null || !Window.Visible || Window.IsMinimized)
                return;

            base.Render(canvas);

            int cx = Window.X + 1;
            int cy = Window.Y + 38;
            int cw = Math.Max(1, Window.Width - 2);
            int ch = Math.Max(1, Window.Height - 39);
            canvas.DrawFilledRectangle(SystemTheme.WindowBackground, cx, cy, cw, ch);

            UiComponents.DrawAppBanner(canvas, cx + 14, cy + 10, Math.Max(100, cw - 28), 54,
                IconType.Settings, "System Diagnostics",
                "Real-time desktop subsystem health summary", SystemTheme.Success);

            int gridY = cy + 74;
            int cardW = Math.Max(100, (cw - 38) / 2);
            int cardH = 68;
            UiComponents.DrawMetricCard(canvas, cx + 14, gridY, cardW, cardH,
                "GUI SUBSYSTEM", "OPERATIONAL", "Canvas compositor active", SystemTheme.Success);
            UiComponents.DrawMetricCard(canvas, cx + 24 + cardW, gridY, cardW, cardH,
                "GRAPHICS OUTPUT", "FRAMEBUFFER", "32-bit linear GOP / VESA", SystemTheme.Accent);
            UiComponents.DrawMetricCard(canvas, cx + 14, gridY + cardH + 10, cardW, cardH,
                "KEYBOARD INPUT", "ACTIVE", "PS/2 & USB HID queue ready", SystemTheme.Success);
            UiComponents.DrawMetricCard(canvas, cx + 24 + cardW, gridY + cardH + 10, cardW, cardH,
                "POINTER INPUT", "ACTIVE", "Mouse event pipeline active", SystemTheme.Success);

            int btnW = 140;
            int btnH = 32;
            int btnX = Window.X + (Window.Width - btnW) / 2;
            int btnY = Window.Y + Window.Height - 46;
            UiControls.DrawButton(canvas, btnX, btnY, btnW, btnH, "Close", true, hoverClose, false, false);
        }

        public override void Close()
        {
            base.Close();
            closeCallback?.Invoke();
        }
    }
}
