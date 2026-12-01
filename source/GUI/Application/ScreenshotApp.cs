using System;
using System.Drawing;
using System.IO;
using Cosmos.Kernel.System.Graphics;

namespace ZonderqOS.GUI.Apps
{
    public sealed class ScreenshotApp : Application
    {
        private static Color Surface => SystemTheme.WindowBackground;
        private static Color PanelBg => SystemTheme.PanelSurface;
        private static Color Border => SystemTheme.Border;
        private static Color ButtonNormal => SystemTheme.ButtonBackground;
        private static Color ButtonHover => SystemTheme.PanelHover;
        private static Color TextColor => SystemTheme.PrimaryText;
        private static Color MutedColor => SystemTheme.MutedText;
        private static Color AccentColor => SystemTheme.Success;

        private readonly Action closeCallback;
        private readonly Action<string> openImageCallback;
        private readonly Func<Canvas> canvasProvider;
        private string lastSavedPath;
        private string status = "Ready to take a screenshot";
        private int hoveredBtn = -1; // 0: Capture, 1: Open

        public ScreenshotApp(int x, int y, Func<Canvas> getCanvas, Action<string> onOpenImage, Action onClose)
            : base("Screenshot")
        {
            canvasProvider = getCanvas;
            openImageCallback = onOpenImage;
            closeCallback = onClose;

            Window = new Window(x, y, 440, 340, "Screenshot");
            Window.CloseAction = Close;
        }

        public override void Close()
        {
            base.Close();
            closeCallback?.Invoke();
        }

        private void TakeScreenshot()
        {
            Canvas canvas = canvasProvider?.Invoke();
            if (canvas == null)
            {
                status = "Error: screen access unavailable";
                return;
            }

            status = "Saving screenshot...";
            string path = ScreenshotService.CaptureAndSave(canvas);
            if (!string.IsNullOrEmpty(path))
            {
                lastSavedPath = path;
                status = "Saved: " + Path.GetFileName(path);
            }
            else
            {
                status = "Failed to save screenshot";
            }
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            base.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked, rightClicked, rightWasClicked);

            if (!Window.Visible || Window.IsMinimized)
                return;

            int contentX = Window.X + 8;
            int contentY = Window.Y + 38;
            int contentWidth = Math.Max(1, Window.Width - 16);

            int btnW = 220;
            int btnH = 34;
            int btnX = contentX + (contentWidth - btnW) / 2;
            int btn1Y = contentY + 154;
            int btn2Y = contentY + 198;

            hoveredBtn = -1;
            if (mouseX >= btnX && mouseX < btnX + btnW)
            {
                if (mouseY >= btn1Y && mouseY < btn1Y + btnH)
                    hoveredBtn = 0;
                else if (mouseY >= btn2Y && mouseY < btn2Y + btnH && !string.IsNullOrEmpty(lastSavedPath))
                    hoveredBtn = 1;
            }

            if (leftClicked && !leftWasClicked)
            {
                if (hoveredBtn == 0)
                {
                    TakeScreenshot();
                }
                else if (hoveredBtn == 1 && !string.IsNullOrEmpty(lastSavedPath))
                {
                    openImageCallback?.Invoke(lastSavedPath);
                }
            }
        }

        public override void Render(Canvas canvas)
        {
            if (!Window.Visible || Window.IsMinimized)
                return;

            base.Render(canvas);

            int contentX = Window.X + 8;
            int contentY = Window.Y + 38;
            int contentWidth = Math.Max(1, Window.Width - 16);
            int contentHeight = Math.Max(1, Window.Height - 46);

            // Fill background
            canvas.DrawFilledRectangle(Surface, contentX, contentY, contentWidth, contentHeight);

            // Header Banner Card
            int bannerY = contentY + 8;
            int bannerH = 130;
            UiComponents.DrawDashboardCard(canvas, contentX + 8, bannerY, contentWidth - 16, bannerH,
                "SCREEN CAPTURE UTILITY", AccentColor);

            // Camera Badge
            int icX = contentX + 22;
            int icY = bannerY + 42;
            ZonderqOS.GUI.Icons.IconManager.DrawBadge(canvas, ZonderqOS.GUI.Icons.IconType.ImageViewer, icX, icY, 44, 10);

            // Details (zero per-frame string allocation)
            int textX = icX + 58;
            int textW = Math.Max(60, contentWidth - 112);
            SmallTextRenderer.Draw(canvas, "Resolution: ", textX, bannerY + 38, MutedColor);
            SmallTextRenderer.DrawUInt(canvas, (ulong)canvas.Width, textX + 72, bannerY + 38, TextColor);
            int xMarkX = textX + 72 + SmallTextRenderer.WidthUInt((ulong)canvas.Width) + 4;
            SmallTextRenderer.Draw(canvas, "x", xMarkX, bannerY + 38, MutedColor);
            SmallTextRenderer.DrawUInt(canvas, (ulong)canvas.Height, xMarkX + 10, bannerY + 38, TextColor);
            ModernFontAtlas.DrawTextClipped(canvas, "Format: 32-bit BMP (lossless)", textX, bannerY + 54, textW, ModernFontSize.Small, MutedColor, PanelBg);
            ModernFontAtlas.DrawTextClipped(canvas, "Location: ~/Screenshots/", textX, bannerY + 72, textW, ModernFontSize.Small, MutedColor, PanelBg);
            ModernFontAtlas.DrawTextClipped(canvas, status, textX, bannerY + 96, textW, ModernFontSize.Small, AccentColor, PanelBg);

            // Main Capture Button
            int btnW = 220;
            int btnH = 34;
            int btnX = contentX + (contentWidth - btnW) / 2;
            int btn1Y = contentY + 154;
            UiControls.DrawButton(canvas, btnX, btn1Y, btnW, btnH, "CAPTURE FULL SCREEN", true, hoveredBtn == 0, false, false);

            // Secondary Button: Open in Viewer (enabled if screenshot taken)
            if (!string.IsNullOrEmpty(lastSavedPath))
            {
                int btn2Y = contentY + 198;
                UiControls.DrawButton(canvas, btnX, btn2Y, btnW, btnH, "OPEN IN IMAGE VIEWER", false, hoveredBtn == 1, false, false);
            }

            // Shortcut Hint
            int hintY = contentY + contentHeight - 24;
            ModernFontAtlas.DrawTextCentered(canvas, "Shortcut: Ctrl + Alt + S captures instantly",
                contentX, hintY, contentWidth, ModernFontSize.Small, MutedColor, Surface);
        }
    }
}
