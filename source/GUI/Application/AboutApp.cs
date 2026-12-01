using System;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;
using ZonderqOS.SystemCore;

namespace ZonderqOS.GUI.Apps
{
    public class AboutApp : Application
    {
        private readonly Action closeCallback;
        private readonly string cachedTitleLine;
        private readonly string cachedKernelLine;
        private readonly string cachedBuildLine;

        public AboutApp(int x, int y, Action onClose) : base("About System")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 560, 310, "About ZonderqOS");
            Window.CloseAction = Close;
            cachedTitleLine = KernelBuildInfo.DisplayTitle;
            cachedKernelLine = KernelBuildInfo.GetKernelSubtitle();
            cachedBuildLine = "Build " + KernelBuildInfo.KernelBuild + "  |  Channel: " + KernelBuildInfo.ReleaseChannel + "  |  Slot: " + KernelBuildInfo.RunningSlot;
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            if (key != null && key.Key == ConsoleKeyEx.Escape)
                Close();
        }

        public override void Close()
        {
            base.Close();
            closeCallback?.Invoke();
        }

        public override void Render(Canvas canvas)
        {
            if (Window == null || !Window.Visible || Window.IsMinimized)
                return;

            base.Render(canvas);

            int x = Window.X + 18;
            int y = Window.Y + 54;
            int width = System.Math.Max(1, Window.Width - 36);
            int height = System.Math.Max(1, Window.Height - 72);
            Color cardBg = SystemTheme.SurfaceElevated;

            UiPainter.RoundedPanel(canvas, x, y, width, height,
                UiMetrics.WindowRadius, cardBg, SystemTheme.Border);
            canvas.DrawFilledRectangle(SystemTheme.Accent, x + 16, y + 1, System.Math.Max(12, width - 32), 2);

            if (width >= 110 && height >= 64)
            {
                UiControls.DrawZonderqEmblem(canvas, x + 16, y + 16, 48, true);
                UiTypography.DisplayHeading(canvas, cachedTitleLine, x + 78, y + 14,
                    System.Math.Max(1, width - 94), SystemTheme.PrimaryText, cardBg);
                UiTypography.Caption(canvas, cachedKernelLine,
                    x + 78, y + 46, System.Math.Max(1, width - 94), SystemTheme.MutedText, cardBg);
            }

            if (height >= 84 && width >= 40)
                canvas.DrawLine(SystemTheme.Border, x + 18, y + 78, x + width - 18, y + 78);
            if (height >= 122 && width >= 300)
            {
                UiComponents.DrawStatusBadge(canvas, x + 18, y + 88, 128, 24,
                    "BUILD " + KernelBuildInfo.KernelBuild, SystemTheme.Accent);
                UiComponents.DrawStatusBadge(canvas, x + 154, y + 88, 126, 24,
                    "SLOT " + KernelBuildInfo.RunningSlot, SystemTheme.Success);
                if (width >= 430)
                    UiComponents.DrawStatusBadge(canvas, x + 288, y + 88, 130, 24,
                        KernelBuildInfo.ReleaseChannel, SystemTheme.Warning);
            }
            if (height >= 156)
                UiTypography.Body(canvas, cachedBuildLine, x + 18, y + 122, System.Math.Max(1, width - 36), SystemTheme.PrimaryText, cardBg);
            if (height >= 188)
                UiTypography.Body(canvas, "Desktop: ZonderqOS Desktop V4 (Plasma/Fluent Native UI, 8 Themes)",
                    x + 18, y + 150, System.Math.Max(1, width - 36), SystemTheme.SecondaryText, cardBg);
            if (height >= 216)
                UiTypography.Caption(canvas, "Author: Zonderq  |  Repository: dwierzbicki11/ZOnderqOS",
                    x + 18, y + 182, System.Math.Max(1, width - 36), SystemTheme.MutedText, cardBg);
        }
    }
}
