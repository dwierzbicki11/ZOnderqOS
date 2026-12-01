using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Storage;
using ZonderqOS.GUI.Apps;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI
{
    public class Taskbar : Widget
    {
        public List<Widget> Children { get; } = new List<Widget>();
        public Color BackgroundColor { get; set; } = UiPalette.Surface;

        private readonly ApplicationManager applicationManager;
        private readonly Action notificationClick;
        private readonly Action clockClick;
        private readonly Button startButton;
        private int hoveredAppIndex = -1;
        private bool overflowHovered;
        private bool clockHovered;
        private bool peekHovered;
        private int firstVisibleAppIndex;
        private Application lastActiveApplication;
        private int lastActiveRunningIndex = -1;
        private int lastPageSlots = -1;
        private bool notificationHovered;
        private int cachedClockKey = -1;
        private int cachedHour;
        private int cachedMinute;
        private int cachedSecond;
        private bool hasValidClockTime;
        private int cachedDay = -1;
        private int cachedDayNum;
        private int cachedMonthNum;
        private int cachedVolumeCount = -1;
        private long lastStoragePollTicks = -1;
        private int cachedTimeZone = int.MinValue;
        private bool cachedSecondsMode;
        private bool cachedNetworkReady;
        private bool networkStateInitialized;
        private bool volumeStateInitialized;
        private static readonly string[] VolumeLabels = { "VOL 0", "VOL 1", "VOL 2", "VOL 3", "VOL 4", "VOL 5", "VOL 6", "VOL 7", "VOL 8" };
        private string cachedVolumeLabel = VolumeLabels[0];
        public bool HasPendingUpdate { get; set; }

        private const int StartButtonWidth = 48;
        private const int AppButtonSize = 40;
        private const int AppButtonGap = 5;
        private const int SidePadding = 6;
        private const int TrayWidth = 304;
        private const int CompactTrayWidth = 132;

        // At low resolutions the full NET/VOL tray would cover the Start
        // button and leave no slots for open windows. Keep notifications and
        // the clock, but collapse optional status tiles when space is tight
        // or the user has disabled them in settings.
        private int GetTrayWidth()
        {
            // Below 240px the normal compact tray overlaps the last usable
            // app-switcher slot. Preserve the Start button and a 40px window
            // control first; show a clock only when all three can fit.
            if (Width < 178)
                return 0;
            if (Width < 240)
                return System.Math.Min(CompactTrayWidth,
                    System.Math.Max(0, Width - (StartButtonWidth + SidePadding + 6 + AppButtonSize)));

            return Width < 560 || !global::ZonderqOS.SystemSettings.ShowTrayStatus
                ? CompactTrayWidth : TrayWidth;
        }

        public Taskbar(int screenWidth, int screenHeight, int height, Action onStartClick, ApplicationManager manager)
            : this(screenWidth, screenHeight, height, onStartClick, manager, null, null)
        {
        }

        public Taskbar(int screenWidth, int screenHeight, int height, Action onStartClick,
            ApplicationManager manager, Action onNotificationClick)
            : this(screenWidth, screenHeight, height, onStartClick, manager, onNotificationClick, null)
        {
        }

        public Taskbar(int screenWidth, int screenHeight, int height, Action onStartClick,
            ApplicationManager manager, Action onNotificationClick, Action onClockClick)
            : base(0, screenHeight - height, screenWidth, height)
        {
            applicationManager = manager;
            notificationClick = onNotificationClick;
            clockClick = onClockClick;

            startButton = new Button(4, Y + 4, StartButtonWidth - 8, height - 8, "", onStartClick);
            startButton.BackgroundColor = SystemTheme.ButtonBackground;
            startButton.TextColor = Color.White;
            Children.Add(startButton);
        }

        // Share the actual Start button hitbox with the desktop overlay
        // dispatcher. A click on another taskbar control must dismiss Start,
        // but a click on Start itself must still toggle the menu normally.
        public bool IsStartButtonHit(int mouseX, int mouseY)
        {
            return startButton != null && startButton.Contains(mouseX, mouseY);
        }

        private IconType GetApplicationIcon(Application app)
        {
            if (app == null || string.IsNullOrEmpty(app.Name))
                return IconType.File;

            string name = app.Name;
            if (name.IndexOf("terminal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("shell", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.Terminal;
            if (name.IndexOf("zdjec", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("image", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("photo", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.ImageViewer;
            if (name.IndexOf("calculator", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("kalkulator", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.Calculator;
            if (name.IndexOf("paint", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.Paint;
            if (name.IndexOf("network", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("siec", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.Network;
            if (name.IndexOf("disk", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("dysk", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.DiskManager;
            if (name.IndexOf("hex", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.HexViewer;
            if (name.IndexOf("calendar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("kalendar", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.Calendar;
            if (name.IndexOf("app center", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("centrum aplik", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.AppCenter;
            if (name.IndexOf("task", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("zadan", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.Settings;
            if (name.IndexOf("file", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("manager", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.Folder;
            if (name.IndexOf("setting", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("ustaw", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.Settings;
            if (name.IndexOf("about", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("diagnostic", StringComparison.OrdinalIgnoreCase) >= 0)
                return IconType.About;
            return IconType.File;
        }

        // Reserve one taskbar slot for paging when open windows overflow.
        private static int CountRunningApps(List<Application> apps)
        {
            if (apps == null)
                return 0;

            int count = 0;
            for (int i = 0; i < apps.Count; i++)
            {
                Application app = apps[i];
                if (app != null && app.IsRunning && app.Window != null)
                    count++;
            }
            return count;
        }

        private static int RunningIndexOf(List<Application> apps, Application target)
        {
            if (apps == null || target == null)
                return -1;

            int runningIndex = 0;
            for (int i = 0; i < apps.Count; i++)
            {
                Application app = apps[i];
                if (app == null || !app.IsRunning || app.Window == null)
                    continue;
                if (app == target)
                    return runningIndex;
                runningIndex++;
            }
            return -1;
        }

        private int GetPageSlots(int runningCount, out bool overflow)
        {
            int available = Width - GetTrayWidth() - (StartButtonWidth + SidePadding + 6);
            int slots = System.Math.Max(0, (available + AppButtonGap) / (AppButtonSize + AppButtonGap));
            // With a single available slot, reserve it for a window
            // switcher instead of stranding every app except the first.
            // Zero app slots means the arrow itself cycles the MRU ring.
            overflow = runningCount > slots && slots >= 1;
            return overflow ? slots - 1 : slots;
        }

        private void NormalizeAppPage(int runningCount, int pageSlots, bool overflow)
        {
            if (!overflow || pageSlots <= 0)
            {
                firstVisibleAppIndex = 0;
                return;
            }

            if (firstVisibleAppIndex < 0 || firstVisibleAppIndex >= runningCount)
                firstVisibleAppIndex = 0;
            firstVisibleAppIndex = (firstVisibleAppIndex / pageSlots) * pageSlots;
        }

        // Keep render and hit-testing on the same page. Resolution changes
        // can reduce available slots without changing the active window.
        // Manual paging stays put until focus, ordering or slot count changes.
        private void SyncActivePage(List<Application> apps, Application activeApplication,
            int runningCount, int pageSlots, bool overflow)
        {
            NormalizeAppPage(runningCount, pageSlots, overflow);
            int activeRunningIndex = RunningIndexOf(apps, activeApplication);
            if (activeApplication != lastActiveApplication ||
                activeRunningIndex != lastActiveRunningIndex ||
                pageSlots != lastPageSlots)
            {
                lastActiveApplication = activeApplication;
                lastActiveRunningIndex = activeRunningIndex;
                lastPageSlots = pageSlots;
                if (overflow && pageSlots > 0 && activeRunningIndex >= 0)
                    firstVisibleAppIndex = (activeRunningIndex / pageSlots) * pageSlots;
            }
        }

        private int OverflowButtonX(int pageSlots)
        {
            return StartButtonWidth + SidePadding + 6 + pageSlots * (AppButtonSize + AppButtonGap);
        }

        public override void Render(Canvas canvas)
        {
            if (!Visible)
                return;

            UpdateTrayCache();

            Color barBg = SystemTheme.TaskbarBackground;
            Color barBorder = SystemTheme.Border;
            Color tileBg = SystemTheme.ButtonBackground;
            Color tileHover = SystemTheme.SurfaceHover;
            Color primaryText = SystemTheme.PrimaryText;
            Color mutedText = SystemTheme.MutedText;

            canvas.DrawFilledRectangle(barBorder, X, Y, Width, 1);
            Color topHighlight = SystemTheme.IsLightTheme
                ? Color.FromArgb(248, 251, 255)
                : Color.FromArgb(System.Math.Min(255, barBg.R + 14), System.Math.Min(255, barBg.G + 16), System.Math.Min(255, barBg.B + 20));
            canvas.DrawFilledRectangle(topHighlight, X, Y + 1, Width, 1);
            canvas.DrawFilledRectangle(barBg, X, Y + 2, Width, Height - 2);

            for (int i = 0; i < Children.Count; i++)
                Children[i].Render(canvas);

            // Modern V3 ZonderqOS Start Button with distinctive geometric "Z" emblem
            Color startBg = startButton.IsHovered ? SystemTheme.AccentSoft : SystemTheme.PanelSurface;
            Color startBorder = startButton.IsHovered ? SystemTheme.AccentBorder : barBorder;
            UiPainter.RoundedPanel(canvas, startButton.X, startButton.Y, startButton.Width, startButton.Height,
                UiMetrics.ButtonRadius, startBg, startBorder);
            int emblemSize = System.Math.Min(26, System.Math.Max(18, startButton.Height - 10));
            int startEmblemX = startButton.X + (startButton.Width - emblemSize) / 2;
            int startEmblemY = startButton.Y + (startButton.Height - emblemSize) / 2;
            UiControls.DrawZonderqEmblem(canvas, startEmblemX, startEmblemY, emblemSize, startButton.IsHovered);

            canvas.DrawLine(barBorder, StartButtonWidth + 3, Y + 9,
                StartButtonWidth + 3, Y + Height - 9);

            int appX = StartButtonWidth + SidePadding + 6;
            List<Application> apps = applicationManager != null ? applicationManager.Applications : null;
            Application activeApplication = applicationManager != null ? applicationManager.ActiveApplication : null;
            int runningCount = CountRunningApps(apps);
            bool overflow;
            int pageSlots = GetPageSlots(runningCount, out overflow);
            SyncActivePage(apps, activeApplication, runningCount, pageSlots, overflow);
            int runningIndex = 0;
            int shown = 0;

            if (apps != null)
            {
                for (int i = 0; i < apps.Count; i++)
                {
                    Application app = apps[i];
                    if (app == null || !app.IsRunning || app.Window == null)
                        continue;
                    if (runningIndex++ < firstVisibleAppIndex)
                        continue;
                    if (shown >= pageSlots)
                        break;

                    bool active = activeApplication == app;
                    bool minimized = app.Window.IsMinimized;
                    bool hovered = shown == hoveredAppIndex;

                    Color bg = active
                        ? SystemTheme.SurfaceSelected
                        : hovered ? tileHover : SystemTheme.PanelSurface;
                    Color border = active
                        ? SystemTheme.AccentBorder
                        : hovered ? SystemTheme.Accent : barBorder;

                    UiPainter.RoundedPanel(canvas, appX, Y + 3, AppButtonSize, Height - 6,
                        UiMetrics.ButtonRadius, bg, border);
                    IconManager.DrawBadge(canvas, GetApplicationIcon(app), appX + 7, Y + 7, 26, 7);

                    if (active && !minimized)
                        UiPainter.RoundedFill(canvas, appX + 10, Y + Height - 5, 20, 3, 1, SystemTheme.Accent);
                    else if (minimized)
                        UiPainter.RoundedFill(canvas, appX + 14, Y + Height - 5, 12, 2, 1, mutedText);
                    else
                        UiPainter.RoundedFill(canvas, appX + 16, Y + Height - 4, 8, 2, 1, SystemTheme.AccentBorder);

                    appX += AppButtonSize + AppButtonGap;
                    shown++;
                }
            }

            if (overflow)
            {
                int arrowX = OverflowButtonX(pageSlots);
                Color ovBg = overflowHovered ? SystemTheme.SurfaceSelected : SystemTheme.PanelSurface;
                UiPainter.RoundedPanel(canvas, arrowX, Y + 3, AppButtonSize, Height - 6,
                    UiMetrics.ButtonRadius, ovBg,
                    overflowHovered ? SystemTheme.AccentBorder : barBorder);
                ModernFontAtlas.DrawTextCentered(canvas, ">>", arrowX, Y + 14, AppButtonSize,
                    ModernFontSize.Small, primaryText, ovBg);
            }

            RenderSystemTray(canvas);
        }

        private void UpdateTrayCache()
        {
            int timeZone = global::ZonderqOS.SystemSettings.TimeZoneOffsetHours;
            bool showSeconds = global::ZonderqOS.SystemSettings.ShowClockSeconds;
            if (timeZone != cachedTimeZone || showSeconds != cachedSecondsMode)
            {
                cachedTimeZone = timeZone;
                cachedSecondsMode = showSeconds;
                cachedClockKey = -1;
                cachedDay = -1;
            }

            DateTime currentTime = DateTime.UtcNow.AddHours(timeZone);
            int clockKey = showSeconds
                ? currentTime.Hour * 3600 + currentTime.Minute * 60 + currentTime.Second
                : currentTime.Hour * 60 + currentTime.Minute;

            if (clockKey != cachedClockKey)
            {
                cachedClockKey = clockKey;
                cachedHour = currentTime.Hour;
                cachedMinute = currentTime.Minute;
                cachedSecond = currentTime.Second;
                hasValidClockTime = true;
            }

            if (currentTime.DayOfYear != cachedDay)
            {
                cachedDay = currentTime.DayOfYear;
                cachedDayNum = currentTime.Day;
                cachedMonthNum = currentTime.Month;
            }

            bool networkReady = global::ZonderqOS.Network.IsReady;
            if (!networkStateInitialized)
            {
                cachedNetworkReady = networkReady;
                networkStateInitialized = true;
            }
            else if (networkReady != cachedNetworkReady)
            {
                cachedNetworkReady = networkReady;
                global::ZonderqOS.NotificationService.Post(
                    global::ZonderqOS.NotificationKind.Network,
                    "NETWORK",
                    networkReady ? "Network connected" : "Network disconnected",
                    networkReady ? "Network interface is ready." : "Network connection is not currently ready.");
            }

            // The partition table can involve device/driver work. Do not
            // enumerate it on every rendered frame (typically ~60 Hz).
            // Keep the last valid value on transient storage exceptions,
            // rather than inventing a disconnect and posting a false alert.
            long nowTicks = Stopwatch.GetTimestamp();
            if (!TaskbarTelemetryGate.ShouldPoll(nowTicks, lastStoragePollTicks, Stopwatch.Frequency))
                return;
            lastStoragePollTicks = nowTicks;

            int volumeCount;
            try
            {
                volumeCount = StorageManager.Partitions.Count;
            }
            catch
            {
                // Retry on the next polling interval, not on every frame.
                return;
            }

            if (volumeCount != cachedVolumeCount)
            {
                if (volumeStateInitialized)
                {
                    global::ZonderqOS.NotificationService.Post(
                        global::ZonderqOS.NotificationKind.Storage,
                        "STORAGE",
                        "Volume change",
                        "System detected a change in partitions or volumes.");
                }
                cachedVolumeCount = volumeCount;
                cachedVolumeLabel = (uint)volumeCount < (uint)VolumeLabels.Length
                    ? VolumeLabels[volumeCount]
                    : "VOL " + volumeCount;
                volumeStateInitialized = true;
            }
        }

        private void RenderSystemTray(Canvas canvas)
        {
            if (Width < 178)
                return;

            Color barBorder = SystemTheme.Border;
            if (Width >= 240)
            {
                int trayX = Width - GetTrayWidth();
                canvas.DrawLine(barBorder, trayX, Y + 7, trayX, Y + Height - 7);
                DrawNotificationTile(canvas, trayX + 9, 34);

                if (GetTrayWidth() == TrayWidth && global::ZonderqOS.SystemSettings.ShowTrayStatus)
                {
                    DrawTrayTile(canvas, trayX + 47, 56, IconType.Network, "NET", cachedNetworkReady);
                    DrawTrayTile(canvas, trayX + 106, 66, IconType.HardDisk, cachedVolumeLabel, cachedVolumeCount > 0);
                    DrawBatteryTile(canvas, trayX + 175, 40);
                }
            }

            int clockX = Width - 78;
            Color clockBg = clockHovered ? SystemTheme.SurfaceHover : SystemTheme.PanelSurface;
            if (Width >= 240)
            {
                canvas.DrawLine(barBorder, clockX - 10, Y + 9,
                    clockX - 10, Y + Height - 9);
                UiPainter.RoundedPanel(canvas, clockX - 4, Y + 5, 68, Height - 10,
                    UiMetrics.ButtonRadius, clockBg,
                    clockHovered ? SystemTheme.AccentBorder : barBorder);
            }

            bool showSeconds = global::ZonderqOS.SystemSettings.ShowClockSeconds;
            Color timeColor = SystemTheme.PrimaryText;
            Color dateColor = SystemTheme.MutedText;

            if (global::ZonderqOS.SystemSettings.ShowTaskbarDate)
            {
                if (hasValidClockTime)
                    ModernFontAtlas.DrawTimeCentered(canvas, cachedHour, cachedMinute, cachedSecond, showSeconds,
                        clockX - 2, Y + 7, 64, showSeconds ? ModernFontSize.Small : ModernFontSize.Body, timeColor, clockBg);
                else
                    ModernFontAtlas.DrawTextCentered(canvas, "--:--", clockX - 2, Y + 7, 64, ModernFontSize.Body, timeColor, clockBg);

                if (cachedDay >= 0)
                    ModernFontAtlas.DrawDateCentered(canvas, cachedDayNum, cachedMonthNum,
                        clockX - 2, Y + 24, 64, ModernFontSize.Small, dateColor, clockBg);
                else
                    ModernFontAtlas.DrawTextCentered(canvas, "--.--", clockX - 2, Y + 24, 64, ModernFontSize.Small, dateColor, clockBg);
            }
            else
            {
                if (hasValidClockTime)
                    ModernFontAtlas.DrawTimeCentered(canvas, cachedHour, cachedMinute, cachedSecond, showSeconds,
                        clockX - 2, Y + 14, 64, showSeconds ? ModernFontSize.Small : ModernFontSize.Body, timeColor, clockBg);
                else
                    ModernFontAtlas.DrawTextCentered(canvas, "--:--", clockX - 2, Y + 14, 64, ModernFontSize.Body, timeColor, clockBg);
            }

            // "Show Desktop" edge strip
            int peekX = Width - 8;
            if (Width >= 240)
            {
                canvas.DrawLine(barBorder, peekX - 1, Y + 6, peekX - 1, Y + Height - 6);
                Color peekBg = peekHovered ? SystemTheme.AccentSoft : SystemTheme.TaskbarBackground;
                canvas.DrawFilledRectangle(peekBg, peekX, Y + 2, 8, Height - 4);
                if (peekHovered)
                    canvas.DrawFilledRectangle(SystemTheme.Accent, peekX + 5, Y + 6, 2, Height - 12);
            }
        }

        private void DrawNotificationTile(Canvas canvas, int x, int width)
        {
            int unread = global::ZonderqOS.NotificationService.UnreadCount;
            bool dnd = global::ZonderqOS.NotificationService.DoNotDisturb;
            Color background = notificationHovered
                ? SystemTheme.SurfaceHover
                : unread > 0 ? SystemTheme.AccentSoft : SystemTheme.PanelSurface;
            Color border = notificationHovered || unread > 0
                ? SystemTheme.AccentBorder
                : SystemTheme.Border;

            UiPainter.RoundedPanel(canvas, x, Y + 6, width, Height - 12,
                UiMetrics.ButtonRadius, background, border);

            Color iconColor = unread > 0 ? SystemTheme.Accent : SystemTheme.PrimaryText;
            IconManager.DrawTinted(canvas, HasPendingUpdate ? IconType.Install : IconType.About,
                x + 9, Y + 14, 16, 16, iconColor, background);

            if (unread > 0)
            {
                int badgeX = x + width - 13;
                int badgeY = Y + 6;
                UiPainter.RoundedFill(canvas, badgeX, badgeY, 13, 13, 6,
                    dnd ? SystemTheme.Warning : SystemTheme.Accent);
                if (unread < 10)
                    SmallTextRenderer.DrawUInt(canvas, (ulong)unread, badgeX + 4, badgeY + 3, Color.White);
            }
            else if (dnd)
            {
                UiPainter.RoundedFill(canvas, x + width - 8, Y + 9, 5, 5, 2, SystemTheme.Warning);
            }
        }

        private void DrawTrayTile(Canvas canvas, int x, int width, IconType icon, string label, bool ready)
        {
            Color background = SystemTheme.PanelSurface;
            Color border = SystemTheme.Border;
            Color indicator = ready ? SystemTheme.Success : SystemTheme.MutedText;
            Color iconTint = ready ? SystemTheme.Accent : SystemTheme.MutedText;

            UiPainter.RoundedPanel(canvas, x, Y + 6, width, Height - 12,
                UiMetrics.ButtonRadius, background, border);
            IconManager.DrawTinted(canvas, icon, x + 6, Y + 15, 14, 14, iconTint, background);
            ModernFontAtlas.DrawTextClipped(canvas, label, x + 23, Y + 15,
                System.Math.Max(8, width - 32), ModernFontSize.Small, SystemTheme.PrimaryText, background);
            UiPainter.RoundedFill(canvas, x + width - 8, Y + 19, 5, 5, 2, indicator);
        }

        private void DrawBatteryTile(Canvas canvas, int x, int width)
        {
            Color background = SystemTheme.PanelSurface;
            Color border = SystemTheme.Border;
            Color textCol = SystemTheme.PrimaryText;

            UiPainter.RoundedPanel(canvas, x, Y + 6, width, Height - 12,
                UiMetrics.ButtonRadius, background, border);

            int bx = x + 6;
            int by = Y + 18;
            canvas.DrawFilledRectangle(SystemTheme.MutedText, bx, by, 11, 7);
            canvas.DrawFilledRectangle(background, bx + 1, by + 1, 9, 5);
            canvas.DrawFilledRectangle(SystemTheme.MutedText, bx + 11, by + 2, 1, 3);
            canvas.DrawFilledRectangle(SystemTheme.Success, bx + 2, by + 2, 7, 3);

            ModernFontAtlas.DrawTextClipped(canvas, "AC", x + 20, Y + 15,
                System.Math.Max(8, width - 22), ModernFontSize.Small, textCol, background);
        }

        public void UpdateInteractions(int mouseX, int mouseY, bool isClicked, bool wasClicked)
        {
            for (int i = 0; i < Children.Count; i++)
            {
                if (Children[i] is Button btn)
                {
                    bool isOver = btn.Contains(mouseX, mouseY);
                    btn.IsHovered = isOver;
                    if (isOver && isClicked && !wasClicked)
                        btn.InvokeClick();
                }
            }

            hoveredAppIndex = -1;
            overflowHovered = false;
            notificationHovered = false;
            clockHovered = false;
            peekHovered = false;
            if (mouseY < Y || mouseY >= Y + Height)
                return;

            if (Width >= 240)
            {
                int peekX = Width - 8;
                if (mouseX >= peekX && mouseX < Width && mouseY >= Y && mouseY < Y + Height)
                {
                    peekHovered = true;
                    if (isClicked && !wasClicked)
                    {
                        applicationManager?.ToggleShowDesktop();
                        return;
                    }
                }

                int clockX = Width - 78;
                if (mouseX >= clockX - 4 && mouseX < clockX + 66 && mouseY >= Y + 5 && mouseY < Y + Height - 5)
                {
                    clockHovered = true;
                    if (isClicked && !wasClicked)
                    {
                        clockClick?.Invoke();
                        return;
                    }
                }
            }

            // The notification tile is deliberately hidden on ultra-narrow
            // desktops. Its invisible old rectangle must not steal clicks
            // from the app switcher or the clock.
            if (Width >= 240)
            {
                int trayX = Width - GetTrayWidth();
                int notificationX = trayX + 9;
                // Match the painted notification tile (Y+6..Y+Height-6).
                // Clicks on the tray separator or bottom border must not
                // open a panel that was not under the pointer.
                if (Height > 12 && mouseX >= notificationX && mouseX < notificationX + 34 &&
                    mouseY >= Y + 6 && mouseY < Y + Height - 6)
                {
                    notificationHovered = true;
                    if (isClicked && !wasClicked)
                        notificationClick?.Invoke();
                    return;
                }
            }

            // App tiles and the overflow switcher are painted at Y+3 with
            // Height-6. The taskbar's top/bottom borders are not buttons.
            // Start and notification controls have their own hitboxes above.
            if (mouseY < Y + 3 || mouseY >= Y + Height - 3)
                return;

            if (applicationManager == null)
                return;

            int appX = StartButtonWidth + SidePadding + 6;
            List<Application> apps = applicationManager.Applications;
            int runningCount = CountRunningApps(apps);
            bool overflow;
            int pageSlots = GetPageSlots(runningCount, out overflow);
            SyncActivePage(apps, applicationManager.ActiveApplication, runningCount, pageSlots, overflow);
            int runningIndex = 0;
            int shown = 0;

            for (int i = 0; i < apps.Count; i++)
            {
                Application app = apps[i];
                if (app == null || !app.IsRunning || app.Window == null)
                    continue;
                if (runningIndex++ < firstVisibleAppIndex)
                    continue;
                if (shown >= pageSlots)
                    break;

                if (mouseX >= appX && mouseX < appX + AppButtonSize)
                {
                    hoveredAppIndex = shown;
                    if (isClicked && !wasClicked)
                        applicationManager.ToggleMinimize(app);
                    return;
                }

                appX += AppButtonSize + AppButtonGap;
                shown++;
            }

            if (overflow)
            {
                int arrowX = OverflowButtonX(pageSlots);
                if (mouseX >= arrowX && mouseX < arrowX + AppButtonSize)
                {
                    overflowHovered = true;
                    if (isClicked && !wasClicked)
                    {
                        if (pageSlots == 0)
                        {
                            // At ultra-narrow widths (one total slot), an
                            // overflow arrow is the only usable app control.
                            // Cycle windows instead of advancing by zero.
                            applicationManager.CycleWindow(false);
                        }
                        else
                        {
                            firstVisibleAppIndex += pageSlots;
                            if (firstVisibleAppIndex >= runningCount)
                                firstVisibleAppIndex = 0;
                        }
                    }
                }
            }
        }
    }
}
