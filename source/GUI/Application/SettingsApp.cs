using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using Cosmos.Kernel.Core.Memory;
using Cosmos.Kernel.Core.Scheduler;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Graphics.Fonts;
using Cosmos.Kernel.System.Network.Config;
using Cosmos.Kernel.System.Storage;
using ZonderqOS.GUI.Icons;
using CosmosGc = Cosmos.Kernel.Core.Memory.GarbageCollector.GarbageCollector;
using ZonderqOS.Platform;

namespace ZonderqOS.GUI.Apps
{
    /// <summary>
    /// ZonderqOS Settings V3 — Modern two-pane settings hub using reusable UiControls
    /// (Toggle Switches, Theme Selection Cards, RGB Sliders, Dropdowns, Status Pills, Tabs).
    /// Strictly zero-allocation on the render loop; snapshots refresh on open, page change, or F5.
    /// </summary>
    public sealed class SettingsApp : Application
    {
        private const int PagePersonalization = 0;
        private const int PageAppearance = 1;
        private const int PageDisplay = 2;
        private const int PageNetwork = 3;
        private const int PageStorage = 4;
        private const int PageSecurity = 5;
        private const int PageSystem = 6;
        private const int PageAbout = 7;

        private const int SidebarWidth = 238;
        private const int SidebarItemHeight = 46;
        private const int SidebarTop = 86;
        private const int RowsTop = 142;
        private const int RowHeight = 68;
        private const int RowGap = 6;

        // Six rows must fit above the status bar on a physical 800x600
        // framebuffer; only their visual height changes, not action indices.
        private int EffectiveRowHeight => Window.Height >= 650 ? RowHeight : 50;

        private static readonly string[] PageNames =
        {
            "Personalization",
            "Appearance",
            "Display",
            "NETWORK & INTERNET",
            "Storage & Memory",
            "Security",
            "System",
            "About ZonderqOS"
        };

        private static readonly string[] PageSubtitles =
        {
            "Wallpaper, desktop shortcuts, taskbar layout and shell preferences",
            "8 system themes, custom RGB accent sliders and contrast controls",
            "Active resolution, UI scaling, time zone and rendering cadence",
            "Ethernet adapters, DHCP/Static IPv4 mode, DNS and diagnostics",
            "Physical memory, OrionGC, disks, partitions and VFS mounts",
            "Active session, local accounts, audit log and security controls",
            "Performance profile, hardware tools, power actions and defaults",
            "ZonderqOS Gen3 build, Cosmos SDK " + ZonderqOS.SystemCore.KernelBuildInfo.CosmosSdkVersion + ", CPU and kernel internals"
        };

        private static readonly IconType[] PageIcons =
        {
            IconType.Paint,
            IconType.Settings,
            IconType.ImageViewer,
            IconType.Network,
            IconType.DiskManager,
            IconType.About,
            IconType.Terminal,
            IconType.Start
        };

        private static readonly string[] ThemeNames =
        {
            "Zonderq Dark", "Zonderq Light", "OLED Midnight", "Cyberpunk Neon",
            "Nordic Frost", "Retro Classic", "Emerald Forest", "Custom"
        };

        private static readonly Color[] ThemeBgSwatches =
        {
            Color.FromArgb(17, 23, 33), Color.FromArgb(232, 240, 249), Color.FromArgb(4, 6, 9), Color.FromArgb(16, 11, 28),
            Color.FromArgb(19, 27, 36), Color.FromArgb(16, 36, 44), Color.FromArgb(12, 24, 19), Color.FromArgb(22, 28, 38)
        };

        private static readonly Color[] ThemeSurfaceSwatches =
        {
            Color.FromArgb(28, 36, 46), Color.FromArgb(254, 255, 255), Color.FromArgb(14, 17, 23), Color.FromArgb(27, 21, 42),
            Color.FromArgb(30, 40, 52), Color.FromArgb(29, 43, 55), Color.FromArgb(24, 37, 31), Color.FromArgb(32, 40, 52)
        };

        private static readonly Color[] ThemeAccentSwatches =
        {
            Color.FromArgb(42, 134, 232), Color.FromArgb(0, 103, 192), Color.FromArgb(236, 186, 48), Color.FromArgb(216, 66, 152),
            Color.FromArgb(78, 194, 232), Color.FromArgb(14, 152, 152), Color.FromArgb(56, 174, 122), Color.FromArgb(110, 132, 238)
        };

        private static readonly string[] UiScaleNames = { "Compact", "Standard", "Large" };

        private static Color Surface => SystemTheme.WindowBackground;
        private static Color Sidebar => SystemTheme.SidebarSurface;
        private static Color Panel => SystemTheme.SurfaceElevated;
        private static Color PanelHover => SystemTheme.SurfaceHover;
        private static Color Border => SystemTheme.Border;
        private static Color Text => SystemTheme.PrimaryText;
        private static Color Muted => SystemTheme.MutedText;
        private static Color Good => SystemTheme.Success;
        private static Color Warning => SystemTheme.Warning;
        private static Color Danger => SystemTheme.Error;

        private readonly Action closeCallback;
        private readonly ApplicationManager applicationManager;
        private readonly CpuHardwareInfo cpuInfo;

        private int selectedPage;
        private int lastMouseX = -1;
        private int lastMouseY = -1;
        private string statusMessage = "READY";
        private Color statusColor = Good;

        private ulong totalPages;
        private ulong freePages;
        private ulong physicalRamMb;
        private ulong installedRamMb;
        private ulong gcHeapBytes;
        private ulong gcCommittedBytes;
        private int storageDeviceCount;
        private int partitionCount;
        private int schedulerThreadCount;
        private uint schedulerCpuCount;
        private string schedulerName = "N/A";

        private bool networkReady;
        private int networkDeviceCount;
        private int networkHardwareCount;
        private bool unsupportedNicOnly;
        private string activeNetworkName = "NONE";
        private string activeNetworkModel = "No supported network adapter";
        private string ipAddress = "0.0.0.0";
        private string networkRouteSummary = "GW 0.0.0.0  DNS 0.0.0.0";

        private string currentUser = "root";
        private int currentUid;
        private int userCount;
        private long auditLogBytes;
        private bool auditLogPresent;

        private int framebufferWidth = 1360;
        private int framebufferHeight = 768;

        private int armedPowerAction;
        private long armedPowerTimestamp;

        private Color Accent => global::ZonderqOS.GUI.SystemTheme.Accent;

        public SettingsApp(int x, int y, ApplicationManager manager, Action onClose)
            : base("Settings")
        {
            closeCallback = onClose;
            applicationManager = manager;
            Window = new Window(x, y, 1080, 720, "Settings - ZOnderqOS");
            Window.CloseAction = Close;

            global::ZonderqOS.SystemSettings.Load();
            cpuInfo = CpuHardwareInfo.Detect();
            RefreshSnapshot();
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
                RefreshSnapshot();
                SetStatus("SYSTEM INFORMATION REFRESHED", Good);
                return;
            }

            if (key.Key == ConsoleKeyEx.UpArrow)
            {
                selectedPage--;
                if (selectedPage < 0)
                    selectedPage = PageNames.Length - 1;
                RefreshSnapshot();
                return;
            }

            if (key.Key == ConsoleKeyEx.DownArrow)
            {
                selectedPage++;
                if (selectedPage >= PageNames.Length)
                    selectedPage = 0;
                RefreshSnapshot();
            }
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            lastMouseX = mouseX;
            lastMouseY = mouseY;

            Window?.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked);
            if (!IsRunning || Window == null || !Window.Visible || Window.IsMinimized)
                return;

            // Allow smooth dragging on RGB sliders on Appearance page
            if (leftClicked && selectedPage == PageAppearance)
            {
                if (HandleAppearanceSliderInteraction(mouseX, mouseY))
                    return;
            }

            if (!leftClicked || leftWasClicked)
                return;

            int page = GetSidebarPageAt(mouseX, mouseY);
            if (page >= 0)
            {
                selectedPage = page;
                RefreshSnapshot();
                SetStatus("SECTION: " + PageNames[page], Accent);
                return;
            }

            HandlePageClick(mouseX, mouseY);
        }

        public override void Render(Canvas canvas)
        {
            if (!IsRunning || Window == null || !Window.Visible || Window.IsMinimized)
                return;

            framebufferWidth = (int)canvas.Width;
            framebufferHeight = (int)canvas.Height;
            Window.Render(canvas);
            RenderClient(canvas);
        }

        public override void Close()
        {
            base.Close();
            closeCallback?.Invoke();
        }

        private void RenderClient(Canvas canvas)
        {
            int clientTop = Window.Y + 39;
            int clientHeight = System.Math.Max(1, Window.Height - 40);
            int sidebarWidth = System.Math.Min(SidebarWidth, System.Math.Max(184, Window.Width - 520));
            int contentX = Window.X + sidebarWidth;
            int contentWidth = System.Math.Max(1, Window.Width - sidebarWidth);

            canvas.DrawFilledRectangle(Surface, Window.X + 1, clientTop, Window.Width - 2, clientHeight);
            canvas.DrawFilledRectangle(Sidebar, Window.X + 1, clientTop, sidebarWidth - 1, clientHeight);
            canvas.DrawLine(Border, contentX, clientTop, contentX, Window.Y + Window.Height - 2);

            RenderSidebar(canvas, sidebarWidth);
            RenderPageHeader(canvas, contentX, contentWidth);

            switch (selectedPage)
            {
                case PagePersonalization: RenderPersonalization(canvas, contentX, contentWidth); break;
                case PageAppearance: RenderAppearance(canvas, contentX, contentWidth); break;
                case PageDisplay: RenderDisplay(canvas, contentX, contentWidth); break;
                case PageNetwork: RenderNetwork(canvas, contentX, contentWidth); break;
                case PageStorage: RenderStorage(canvas, contentX, contentWidth); break;
                case PageSecurity: RenderSecurity(canvas, contentX, contentWidth); break;
                case PageAbout: RenderAbout(canvas, contentX, contentWidth); break;
                default: RenderSystem(canvas, contentX, contentWidth); break;
            }

            RenderStatusBar(canvas, contentX, contentWidth);
        }

        private void RenderSidebar(Canvas canvas, int sidebarWidth)
        {
            int x = Window.X + 1;

            // Branded V3 Settings Header
            UiControls.DrawZonderqEmblem(canvas, x + 14, Window.Y + 48, 26, true);
            UiTypography.Subheading(canvas, "Settings", x + 48, Window.Y + 51,
                Math.Max(40, sidebarWidth - 60), Text, Sidebar);

            for (int i = 0; i < PageNames.Length; i++)
            {
                int y = Window.Y + SidebarTop + i * SidebarItemHeight;
                if (y + SidebarItemHeight > Window.Y + Window.Height - 16)
                    break;
                bool selected = i == selectedPage;
                bool hover = Hit(lastMouseX, lastMouseY, x + 8, y, sidebarWidth - 16, SidebarItemHeight - 4);
                Color bg = selected ? SystemTheme.SurfaceSelected : hover ? PanelHover : Sidebar;
                Color edge = selected ? SystemTheme.AccentBorder : hover ? Border : Sidebar;

                UiPainter.RoundedPanel(canvas, x + 8, y, sidebarWidth - 16,
                    SidebarItemHeight - 4, UiMetrics.ButtonRadius, bg, edge);
                if (selected)
                    UiPainter.RoundedFill(canvas, x + 11, y + 8, 3, SidebarItemHeight - 20, 1, Accent);

                IconManager.DrawBadge(canvas, PageIcons[i], x + 19, y + 9, 24, 6);
                ModernFontAtlas.DrawTextClipped(canvas, PageNames[i], x + 51, y + 14,
                    System.Math.Max(50, sidebarWidth - 66), ModernFontSize.Small,
                    selected ? Text : SystemTheme.SecondaryText, bg);
            }

            int cardY = Window.Y + Window.Height - 92;
            int minCardY = Window.Y + SidebarTop + PageNames.Length * SidebarItemHeight + 10;
            if (cardY > minCardY)
            {
                UiPainter.RoundedPanel(canvas, x + 10, cardY, sidebarWidth - 20, 74,
                    UiMetrics.TileRadius, Panel, Border);
                UiTypography.Caption(canvas, "ACTIVE THEME", x + 20, cardY + 10, Math.Max(40, sidebarWidth - 40), Muted, Panel);
                ModernFontAtlas.DrawTextClipped(canvas, SystemTheme.GetThemePresetDisplayName(SystemTheme.EffectiveThemeId),
                    x + 20, cardY + 28, System.Math.Max(40, sidebarWidth - 40), ModernFontSize.Small, Text, Panel);
                ModernFontAtlas.DrawTextClipped(canvas, "Profile: " + global::ZonderqOS.SystemSettings.PerformanceProfileName,
                    x + 20, cardY + 48, System.Math.Max(40, sidebarWidth - 40), ModernFontSize.Small, Accent, Panel);
            }
        }

        private void RenderPageHeader(Canvas canvas, int contentX, int contentWidth)
        {
            int x = contentX + 22;
            int maxWidth = System.Math.Max(120, contentWidth - 44);
            UiTypography.DisplayHeading(canvas, PageNames[selectedPage], x, Window.Y + 48,
                maxWidth, Text, Surface);
            UiTypography.Body(canvas, PageSubtitles[selectedPage], x, Window.Y + 80, maxWidth, Muted, Surface);
            canvas.DrawLine(Border, x, Window.Y + 108, Window.X + Window.Width - 22, Window.Y + 108);
            UiTypography.Caption(canvas, "F5 Refresh  |  Up/Down Sections  |  Esc Close",
                x, Window.Y + 116, maxWidth, Muted, Surface);
        }

        private void RenderPersonalization(Canvas canvas, int contentX, int contentWidth)
        {
            DrawDropdownRow(canvas, contentX, contentWidth, 0, IconType.ImageViewer,
                "DESKTOP WALLPAPER", "Click to cycle wallpaper PNG and layered theme styles",
                global::ZonderqOS.SystemSettings.DesktopBackgroundName);
            DrawDropdownRow(canvas, contentX, contentWidth, 1, IconType.Paint,
                "SYSTEM THEME", "8 full themes (open Appearance for visual theme cards)",
                SystemTheme.GetThemePresetDisplayName(SystemTheme.EffectiveThemeId));
            DrawToggleRow(canvas, contentX, contentWidth, 2, IconType.Folder,
                "DESKTOP ICONS", "Show floating application shortcuts on the desktop",
                global::ZonderqOS.SystemSettings.ShowDesktopIcons);
            DrawToggleRow(canvas, contentX, contentWidth, 3, IconType.Calendar,
                "TASKBAR DATE", "Show day and month below the taskbar clock",
                global::ZonderqOS.SystemSettings.ShowTaskbarDate);
            DrawToggleRow(canvas, contentX, contentWidth, 4, IconType.Network,
                "SYSTEM TRAY INDICATORS", "Show live network, volume and power pills in taskbar",
                global::ZonderqOS.SystemSettings.ShowTrayStatus);
            DrawStatusRow(canvas, contentX, contentWidth, 5, IconType.About,
                "SYSTEM LANGUAGE", "English (en-US) system UI locale",
                global::ZonderqOS.Localization.LocalizationManager.CurrentLanguageDisplayName, Accent);
        }

        private void RenderAppearance(Canvas canvas, int contentX, int contentWidth)
        {
            int x = GetRowX(contentX);
            int width = GetRowWidth(contentX, contentWidth);
            int y0 = Window.Y + RowsTop;
            int availH = (Window.Y + Window.Height - 54) - y0;

            // 8 Interactive Theme Selection Cards (4x2 grid on wide, 2x4 if narrower)
            int cols = width >= 540 ? 4 : 2;
            int rows = 8 / cols;
            int gap = 8;
            int cardW = Math.Max(90, (width - gap * (cols - 1)) / cols);
            int cardH = availH >= 380 ? 58 : 44;

            int activeTheme = SystemTheme.EffectiveThemeId;
            for (int t = 0; t < 8; t++)
            {
                int col = t % cols;
                int row = t / cols;
                int cx = x + col * (cardW + gap);
                int cy = y0 + row * (cardH + gap);
                bool hover = Hit(lastMouseX, lastMouseY, cx, cy, cardW, cardH);
                Color accentSw = t == 7
                    ? Color.FromArgb(global::ZonderqOS.SystemSettings.CustomAccentR,
                        global::ZonderqOS.SystemSettings.CustomAccentG,
                        global::ZonderqOS.SystemSettings.CustomAccentB)
                    : ThemeAccentSwatches[t];
                UiControls.DrawSelectionCard(canvas, cx, cy, cardW, cardH,
                    ThemeNames[t], t == activeTheme ? "Active" : "Click to apply",
                    ThemeBgSwatches[t], ThemeSurfaceSwatches[t], accentSw,
                    t == activeTheme, hover);
            }

            // Custom Accent RGB Sliders panel
            int sliderPanelY = y0 + rows * (cardH + gap) + 8;
            int sliderPanelH = Math.Min(154, Math.Max(104, availH - (rows * (cardH + gap) + 74)));
            if (sliderPanelY + sliderPanelH <= Window.Y + Window.Height - 50)
            {
                UiPainter.RoundedPanel(canvas, x, sliderPanelY, width, sliderPanelH,
                    UiMetrics.TileRadius, Panel, Border);
                ModernFontAtlas.DrawTextClipped(canvas, "Custom Accent Color (RGB Sliders)",
                    x + 14, sliderPanelY + 10, width - 80, ModernFontSize.Body, Text, Panel);

                Color customColor = Color.FromArgb(
                    global::ZonderqOS.SystemSettings.CustomAccentR,
                    global::ZonderqOS.SystemSettings.CustomAccentG,
                    global::ZonderqOS.SystemSettings.CustomAccentB);
                UiPainter.RoundedPanel(canvas, x + width - 58, sliderPanelY + 8, 44, 22, 6, customColor, Border);

                int slX = x + 64;
                int slW = Math.Max(100, width - 128);
                int stepY = sliderPanelH >= 136 ? 34 : 26;
                int baseY = sliderPanelY + 36;

                DrawRgbSliderLine(canvas, x + 14, slX, baseY, slW, "Red",
                    global::ZonderqOS.SystemSettings.CustomAccentR, Color.FromArgb(228, 76, 86));
                DrawRgbSliderLine(canvas, x + 14, slX, baseY + stepY, slW, "Green",
                    global::ZonderqOS.SystemSettings.CustomAccentG, Color.FromArgb(58, 192, 122));
                DrawRgbSliderLine(canvas, x + 14, slX, baseY + stepY * 2, slW, "Blue",
                    global::ZonderqOS.SystemSettings.CustomAccentB, Color.FromArgb(56, 146, 240));
            }

            // High Contrast Toggle card below sliders
            int hcY = sliderPanelY + sliderPanelH + 8;
            int hcH = Math.Min(54, (Window.Y + Window.Height - 48) - hcY);
            if (hcH >= 40)
            {
                bool hcOn = global::ZonderqOS.SystemSettings.HighContrast;
                bool hcHover = Hit(lastMouseX, lastMouseY, x, hcY, width, hcH);
                Color hcBg = hcHover ? PanelHover : Panel;
                UiPainter.RoundedPanel(canvas, x, hcY, width, hcH, UiMetrics.TileRadius, hcBg, hcHover ? Accent : Border);
                ModernFontAtlas.DrawTextClipped(canvas, "High Contrast Borders", x + 16, hcY + 8, width - 100, ModernFontSize.Body, Text, hcBg);
                ModernFontAtlas.DrawTextClipped(canvas, "Boosts border definition and readability across all themes",
                    x + 16, hcY + 27, width - 100, ModernFontSize.Small, Muted, hcBg);
                UiControls.DrawToggleSwitch(canvas, x + width - 64, hcY + (hcH - 24) / 2, 46, 24, hcOn, hcHover);
            }
        }

        private void DrawRgbSliderLine(Canvas canvas, int labelX, int sliderX, int y, int sliderW,
            string name, int value, Color barColor)
        {
            ModernFontAtlas.DrawTextClipped(canvas, name, labelX, y + 3, 46, ModernFontSize.Small, Muted, Panel);
            bool hover = Hit(lastMouseX, lastMouseY, sliderX, y, sliderW, 22);
            UiControls.DrawSlider(canvas, sliderX, y, sliderW, 20, value, 0, 255, barColor, hover);
            SmallTextRenderer.DrawUInt(canvas, (ulong)Math.Max(0, value), sliderX + sliderW + 14, y + 6, Text);
        }

        private void RenderDisplay(Canvas canvas, int contentX, int contentWidth)
        {
            DrawResolutionRow(canvas, contentX, contentWidth, 0);
            DrawUiScaleRow(canvas, contentX, contentWidth, 1);
            DrawStatusRow(canvas, contentX, contentWidth, 2, IconType.Refresh,
                "RENDER PIPELINE", "Event-driven software renderer with CursorDamageRenderer", "32-BIT ARGB", Good);
            DrawTimeZoneRow(canvas, contentX, contentWidth, 3);
            DrawToggleRow(canvas, contentX, contentWidth, 4, IconType.Calendar,
                "SHOW CLOCK SECONDS", "Display live HH:MM:SS in the taskbar clock",
                global::ZonderqOS.SystemSettings.ShowClockSeconds);
            DrawDropdownRow(canvas, contentX, contentWidth, 5, IconType.Settings,
                "GUI PERFORMANCE PROFILE", "Adjusts telemetry & idle refresh cadence",
                global::ZonderqOS.SystemSettings.PerformanceProfileName);
        }

        private void RenderNetwork(Canvas canvas, int contentX, int contentWidth)
        {
            string statusChip = networkReady ? "CONNECTED" : (unsupportedNicOnly ? "NO DRIVER" : "OFFLINE");
            Color statusCol = networkReady ? Good : (unsupportedNicOnly ? Warning : Danger);
            DrawStatusRow(canvas, contentX, contentWidth, 0, IconType.Network,
                "NETWORK & INTERNET STATUS",
                unsupportedNicOnly ? "PCI network card detected without Cosmos driver" : "Live Cosmos Gen3 TCP/IP stack status",
                statusChip, statusCol);
            DrawToggleRow(canvas, contentX, contentWidth, 1, IconType.Ethernet,
                "AUTOMATIC IPv4 (DHCP)", "OFF switches to Static IPv4 saved in /etc/zonderq/settings.conf",
                global::ZonderqOS.SystemSettings.NetworkUseDhcp);
            DrawStatusRow(canvas, contentX, contentWidth, 2, IconType.Wifi,
                "ACTIVE NETWORK ADAPTER", activeNetworkModel, activeNetworkName, Accent);
            DrawStatusRow(canvas, contentX, contentWidth, 3, IconType.Network,
                "IPv4 / GATEWAY / DNS", networkRouteSummary, ipAddress, Text);
            DrawActionRow(canvas, contentX, contentWidth, 4, IconType.Network,
                "NETWORK MANAGER & DIAGNOSTICS", "Static IPv4 editor, Connect/Disconnect, Renew DHCP, Ping & DNS",
                "Open Manager", UiButtonVariant.Primary);
            DrawActionRow(canvas, contentX, contentWidth, 5, IconType.Settings,
                "HARDWARE & DEVICE STATUS", "Inspect PCI/USB NICs, disks and driver state in Device Manager",
                networkHardwareCount > 0 ? "Device Manager" : "Inspect", UiButtonVariant.Secondary);
        }

        private void RenderStorage(Canvas canvas, int contentX, int contentWidth)
        {
            DrawNumericRow(canvas, contentX, contentWidth, 0, IconType.DiskManager,
                "DETECTED PHYSICAL RAM", "RAM reported by Limine memory map",
                physicalRamMb > 0 ? physicalRamMb : PagesToMb(totalPages), " MB");
            DrawNumericRow(canvas, contentX, contentWidth, 1, IconType.About,
                "AVAILABLE PHYSICAL RAM", "Currently free PageAllocator physical pages",
                PagesToMb(freePages), " MB");
            DrawNumericRow(canvas, contentX, contentWidth, 2, IconType.Settings,
                "ORIONGC COMMITTED HEAP", "Committed managed heap memory",
                gcCommittedBytes / 1024UL / 1024UL, " MB");
            DrawActionRow(canvas, contentX, contentWidth, 3, IconType.DiskManager,
                "DISK MANAGER", "SATA/USB drives, GPT/MBR partitions, FAT32 mount & unmount",
                "Open Disks", UiButtonVariant.Primary);
            DrawActionRow(canvas, contentX, contentWidth, 4, IconType.Folder,
                "STORAGE & VFS DETAILS", "Block devices (" + storageDeviceCount + ") and detected partitions (" + partitionCount + ")",
                "Storage Info", UiButtonVariant.Secondary);
            DrawActionRow(canvas, contentX, contentWidth, 5, IconType.Refresh,
                "REFRESH METRICS", "Re-read physical pages, OrionGC and storage inventory",
                "Refresh", UiButtonVariant.Secondary);
        }

        private void RenderSecurity(Canvas canvas, int contentX, int contentWidth)
        {
            DrawStatusRow(canvas, contentX, contentWidth, 0, IconType.About,
                "CURRENT SESSION", "Authenticated user bound to SecurityContext", currentUser, Accent);
            DrawNumericRow(canvas, contentX, contentWidth, 1, IconType.About,
                "USER IDENTIFIER (UID)", "Effective POSIX user ID for current session",
                (ulong)System.Math.Max(0, currentUid), "");
            DrawActionRow(canvas, contentX, contentWidth, 2, IconType.Settings,
                "LOCAL ACCOUNTS", "Manage local users, passwords and switch sessions safely",
                userCount > 0 ? "Manage (" + userCount + ")" : "Open", UiButtonVariant.Primary);
            DrawActionRow(canvas, contentX, contentWidth, 3, IconType.File,
                "SYSTEM & AUDIT LOGS", "Inspect /var/log/auth.log and system event logs",
                "Open Logs", UiButtonVariant.Secondary);
            DrawStatusRow(canvas, contentX, contentWidth, 4, IconType.Settings,
                "SECURITY LOGGER", "Rotated authentication and permission audit stream",
                auditLogPresent ? "ACTIVE" : "NO LOG", auditLogPresent ? Good : Warning);
            DrawNumericRow(canvas, contentX, contentWidth, 5, IconType.Refresh,
                "AUDIT LOG SIZE", "Click to flush and refresh security metrics",
                auditLogBytes > 0 ? (ulong)auditLogBytes / 1024UL : 0UL, " KB");
        }

        private void RenderSystem(Canvas canvas, int contentX, int contentWidth)
        {
            DrawDropdownRow(canvas, contentX, contentWidth, 0, IconType.Settings,
                "PERFORMANCE PROFILE", "Controls GUI and telemetry refresh frequency",
                global::ZonderqOS.SystemSettings.PerformanceProfileName);
            DrawNumericRow(canvas, contentX, contentWidth, 1, IconType.Terminal,
                "SCHEDULER THREADS", "Active threads reported by Cosmos Gen3 kernel",
                (ulong)System.Math.Max(0, schedulerThreadCount), "");
            DrawActionRow(canvas, contentX, contentWidth, 2, IconType.Settings,
                "DEVICE MANAGER", "Network cards, disks, active interface and partition rescan",
                "Open", UiButtonVariant.Secondary);
            DrawActionRow(canvas, contentX, contentWidth, 3, IconType.Terminal,
                "TASK MANAGER", "Processes, CPU, memory, scheduler and telemetry",
                "Open", UiButtonVariant.Secondary);

            bool rebootArmed = IsPowerArmed(1);
            bool shutdownArmed = IsPowerArmed(2);
            DrawActionRow(canvas, contentX, contentWidth, 4, IconType.Reboot,
                "RESTART / SHUT DOWN", "Click row to arm Reboot; click again within 6s to confirm",
                rebootArmed ? "Confirm Reboot" : (shutdownArmed ? "Confirm Power" : "Reboot System"),
                rebootArmed ? UiButtonVariant.Danger : UiButtonVariant.Secondary);
            DrawActionRow(canvas, contentX, contentWidth, 5, IconType.Refresh,
                "RESTORE DEFAULTS", "Reset GUI, theme, wallpaper and network preferences",
                "Reset Defaults", UiButtonVariant.Danger);
        }

        private void RenderAbout(Canvas canvas, int contentX, int contentWidth)
        {
            int x = GetRowX(contentX);
            int y0 = Window.Y + RowsTop;
            int width = GetRowWidth(contentX, contentWidth);

            // Hero ZonderqOS V3 Brand Banner
            int heroH = EffectiveRowHeight + 18;
            UiPainter.RoundedPanel(canvas, x, y0, width, heroH, UiMetrics.TileRadius,
                SystemTheme.SurfaceSelected, SystemTheme.AccentBorder);
            canvas.DrawFilledRectangle(Accent, x + 12, y0 + 2, Math.Max(8, width - 24), 2);
            UiControls.DrawZonderqEmblem(canvas, x + 16, y0 + (heroH - 46) / 2, 46, true);
            UiTypography.DisplayHeading(canvas, "ZOnderqOS Gen3", x + 76, y0 + 14,
                Math.Max(100, width - 220), Text, SystemTheme.SurfaceSelected);
            ModernFontAtlas.DrawTextClipped(canvas, "Desktop Redesign V3  |  Cosmos Kernel SDK " + ZonderqOS.SystemCore.KernelBuildInfo.CosmosSdkVersion,
                x + 76, y0 + 44, Math.Max(100, width - 220), ModernFontSize.Small, Muted, SystemTheme.SurfaceSelected);
            UiControls.DrawStatusPill(canvas, x + width - 134, y0 + (heroH - 28) / 2, 118, 28, ZonderqOS.SystemCore.KernelBuildInfo.CosmosSdkVersion, Good);

            DrawStatusRow(canvas, contentX, contentWidth, 1, IconType.Settings,
                "ARCHITECTURE", "CPU instruction set detected via CPUID", cpuInfo.Architecture, Accent);
            DrawStatusRow(canvas, contentX, contentWidth, 2, IconType.Settings,
                "PROCESSOR", "Detected physical or virtual CPU model", cpuInfo.Brand, Text);
            DrawStatusRow(canvas, contentX, contentWidth, 3, IconType.Terminal,
                "KERNEL SCHEDULER", "Active Cosmos Gen3 cooperative/preemptive scheduler", schedulerName, Good);
            DrawActionRow(canvas, contentX, contentWidth, 4, IconType.About,
                "DIAGNOSTICS SUITE", "Quick GUI, keyboard, mouse and framebuffer verification",
                "Diagnostics", UiButtonVariant.Secondary);
            DrawActionRow(canvas, contentX, contentWidth, 5, IconType.Terminal,
                "ADVANCED KERNEL PANEL", "Scheduler threads, CPU time, RAM, OrionGC and uptime",
                "Kernel Panel", UiButtonVariant.Primary);
        }

        private void DrawRowBase(Canvas canvas, int contentX, int contentWidth, int index, IconType icon,
            string title, string description, out int x, out int y, out int width, out int rowHeight, out bool hover, out Color cardBg)
        {
            x = GetRowX(contentX);
            y = GetRowY(index);
            width = GetRowWidth(contentX, contentWidth);
            rowHeight = EffectiveRowHeight;
            hover = Hit(lastMouseX, lastMouseY, x, y, width, rowHeight);

            cardBg = hover ? PanelHover : Panel;
            UiPainter.RoundedPanel(canvas, x, y, width, rowHeight, UiMetrics.TileRadius,
                cardBg, hover ? Accent : Border);

            int badgeSize = rowHeight >= 60 ? 32 : 26;
            int iconTop = y + (rowHeight - badgeSize) / 2;
            IconManager.DrawBadge(canvas, icon, x + 14, iconTop, badgeSize, 8);

            int rightReserve = Math.Min(196, Math.Max(110, width / 4)) + 24;
            int textX = x + 14 + badgeSize + 14;
            int textWidth = Math.Max(80, width - (textX - x) - rightReserve);
            ModernFontAtlas.DrawTextClipped(canvas, title, textX, y + (rowHeight >= 60 ? 13 : 7),
                textWidth, ModernFontSize.Body, Text, cardBg);
            ModernFontAtlas.DrawTextClipped(canvas, description, textX, y + (rowHeight >= 60 ? 36 : 26),
                textWidth, ModernFontSize.Small, Muted, cardBg);
        }

        private void DrawToggleRow(Canvas canvas, int contentX, int contentWidth, int index, IconType icon,
            string title, string description, bool isOn)
        {
            DrawRowBase(canvas, contentX, contentWidth, index, icon, title, description,
                out int x, out int y, out int width, out int rowHeight, out bool hover, out Color cardBg);

            int swW = 48;
            int swH = 26;
            int swX = x + width - swW - 16;
            int swY = y + (rowHeight - swH) / 2;
            UiControls.DrawToggleSwitch(canvas, swX, swY, swW, swH, isOn, hover);

            string stateLabel = BoolLabel(isOn);
            int lblW = ModernFontAtlas.MeasureWidth(stateLabel, ModernFontSize.Small);
            ModernFontAtlas.DrawTextClipped(canvas, stateLabel, swX - lblW - 12, y + (rowHeight - 14) / 2,
                lblW + 6, ModernFontSize.Small, isOn ? Good : Muted, cardBg);
        }

        private void DrawDropdownRow(Canvas canvas, int contentX, int contentWidth, int index, IconType icon,
            string title, string description, string value)
        {
            DrawRowBase(canvas, contentX, contentWidth, index, icon, title, description,
                out int x, out int y, out int width, out int rowHeight, out bool hover, out _);

            int ddW = System.Math.Min(186, System.Math.Max(116, width / 4));
            int ddH = 32;
            int ddX = x + width - ddW - 14;
            int ddY = y + (rowHeight - ddH) / 2;
            UiControls.DrawDropdown(canvas, ddX, ddY, ddW, ddH, value, false, hover);
        }

        private void DrawStatusRow(Canvas canvas, int contentX, int contentWidth, int index, IconType icon,
            string title, string description, string value, Color statusCol)
        {
            DrawRowBase(canvas, contentX, contentWidth, index, icon, title, description,
                out int x, out int y, out int width, out int rowHeight, out _, out _);

            int pillW = System.Math.Min(186, System.Math.Max(108, width / 4));
            int pillH = 30;
            int pillX = x + width - pillW - 14;
            int pillY = y + (rowHeight - pillH) / 2;
            UiControls.DrawStatusPill(canvas, pillX, pillY, pillW, pillH, value, statusCol);
        }

        private void DrawActionRow(Canvas canvas, int contentX, int contentWidth, int index, IconType icon,
            string title, string description, string buttonLabel, UiButtonVariant variant)
        {
            DrawRowBase(canvas, contentX, contentWidth, index, icon, title, description,
                out int x, out int y, out int width, out int rowHeight, out bool hover, out _);

            int btnW = System.Math.Min(160, System.Math.Max(106, width / 5));
            int btnH = 32;
            int btnX = x + width - btnW - 14;
            int btnY = y + (rowHeight - btnH) / 2;
            UiControls.DrawButton(canvas, btnX, btnY, btnW, btnH, buttonLabel, null, variant, hover);
        }

        private void DrawUiScaleRow(Canvas canvas, int contentX, int contentWidth, int index)
        {
            DrawRowBase(canvas, contentX, contentWidth, index, IconType.Settings,
                "INTERFACE SCALE", "Choose Compact, Standard or Large layout density",
                out int x, out int y, out int width, out int rowHeight, out _, out _);

            int segW = 66;
            int segGap = 4;
            int totalW = segW * 3 + segGap * 2;
            int startX = x + width - totalW - 14;
            int segY = y + (rowHeight - 28) / 2;
            int currentScale = global::ZonderqOS.SystemSettings.UiScaleMode;
            for (int i = 0; i < 3; i++)
            {
                int sx = startX + i * (segW + segGap);
                bool segHover = Hit(lastMouseX, lastMouseY, sx, segY, segW, 28);
                UiControls.DrawTabPill(canvas, sx, segY, segW, 28, UiScaleNames[i], currentScale == i, segHover);
            }
        }

        private void DrawNumericRow(Canvas canvas, int contentX, int contentWidth, int index, IconType icon,
            string title, string description, ulong value, string suffix)
        {
            DrawRowBase(canvas, contentX, contentWidth, index, icon, title, description,
                out int x, out int y, out int width, out int rowHeight, out _, out _);

            int chipW = System.Math.Min(164, System.Math.Max(98, width / 5));
            int chipH = 30;
            int chipX = x + width - chipW - 14;
            int chipY = y + (rowHeight - chipH) / 2;
            UiPainter.RoundedPanel(canvas, chipX, chipY, chipW, chipH, UiMetrics.ButtonRadius,
                SystemTheme.ButtonBackground, Border);

            int numberWidth = SmallTextRenderer.WidthUInt(value);
            int suffixWidth = string.IsNullOrEmpty(suffix) ? 0 : SmallTextRenderer.Width(suffix) + 4;
            int totalWidth = numberWidth + suffixWidth;
            int drawX = chipX + System.Math.Max(8, (chipW - totalWidth) / 2);
            int drawY = chipY + (chipH - 7) / 2;
            SmallTextRenderer.DrawUInt(canvas, value, drawX, drawY, Text);
            if (!string.IsNullOrEmpty(suffix))
                SmallTextRenderer.Draw(canvas, suffix, drawX + numberWidth + 4, drawY, Muted);
        }

        private void DrawTimeZoneRow(Canvas canvas, int contentX, int contentWidth, int index)
        {
            DrawRowBase(canvas, contentX, contentWidth, index, IconType.Calendar,
                "TIME ZONE (UTC OFFSET)", "Click to shift UTC by +1h (range -12 to +14)",
                out int x, out int y, out int width, out int rowHeight, out bool hover, out _);

            int chipW = System.Math.Min(164, System.Math.Max(104, width / 5));
            int chipH = 30;
            int chipX = x + width - chipW - 14;
            int chipY = y + (rowHeight - chipH) / 2;
            UiPainter.RoundedPanel(canvas, chipX, chipY, chipW, chipH, UiMetrics.ButtonRadius,
                hover ? PanelHover : SystemTheme.InputBackground, hover ? Accent : Border);

            int tz = global::ZonderqOS.SystemSettings.TimeZoneOffsetHours;
            int drawX = chipX + 22;
            int drawY = chipY + (chipH - 7) / 2;
            SmallTextRenderer.Draw(canvas, "UTC", drawX, drawY, Muted);
            drawX += 24;
            if (tz >= 0)
            {
                SmallTextRenderer.Draw(canvas, "+", drawX, drawY, Text);
                SmallTextRenderer.DrawUInt(canvas, (ulong)tz, drawX + 6, drawY, Text);
            }
            else
            {
                SmallTextRenderer.DrawInt(canvas, tz, drawX, drawY, Text);
            }
        }

        private void DrawResolutionRow(Canvas canvas, int contentX, int contentWidth, int index)
        {
            DrawRowBase(canvas, contentX, contentWidth, index, IconType.ImageViewer,
                "ACTIVE RESOLUTION", "Current Cosmos Canvas framebuffer dimensions",
                out int x, out int y, out int width, out int rowHeight, out _, out _);

            int chipW = System.Math.Min(164, System.Math.Max(108, width / 5));
            int chipH = 30;
            int chipX = x + width - chipW - 14;
            int chipY = y + (rowHeight - chipH) / 2;
            UiPainter.RoundedPanel(canvas, chipX, chipY, chipW, chipH, UiMetrics.ButtonRadius,
                SystemTheme.ButtonBackground, Border);
            int w1 = SmallTextRenderer.WidthUInt((ulong)System.Math.Max(0, framebufferWidth));
            int w2 = SmallTextRenderer.WidthUInt((ulong)System.Math.Max(0, framebufferHeight));
            int total = w1 + 12 + w2;
            int drawX = chipX + System.Math.Max(8, (chipW - total) / 2);
            int drawY = chipY + (chipH - 7) / 2;
            SmallTextRenderer.DrawUInt(canvas, (ulong)System.Math.Max(0, framebufferWidth), drawX, drawY, Text);
            SmallTextRenderer.Draw(canvas, " x ", drawX + w1 + 1, drawY, Muted);
            SmallTextRenderer.DrawUInt(canvas, (ulong)System.Math.Max(0, framebufferHeight), drawX + w1 + 14, drawY, Text);
        }

        private void RenderStatusBar(Canvas canvas, int contentX, int contentWidth)
        {
            int x = contentX + 18;
            int y = Window.Y + Window.Height - 40;
            int width = System.Math.Max(100, contentWidth - 36);
            UiPainter.RoundedPanel(canvas, x, y, width, 28,
                UiMetrics.ButtonRadius, Panel, Border);
            UiPainter.RoundedFill(canvas, x + 10, y + 10, 8, 8, 4, statusColor);
            ModernFontAtlas.DrawTextClipped(canvas, statusMessage, x + 26, y + 7,
                System.Math.Max(40, width - 38), ModernFontSize.Small, statusColor, Panel);
        }

        private bool HandleAppearanceSliderInteraction(int mouseX, int mouseY)
        {
            int sidebarWidth = System.Math.Min(SidebarWidth, System.Math.Max(184, Window.Width - 520));
            int contentX = Window.X + sidebarWidth;
            int contentWidth = System.Math.Max(1, Window.Width - sidebarWidth);
            int x = GetRowX(contentX);
            int width = GetRowWidth(contentX, contentWidth);
            int y0 = Window.Y + RowsTop;
            int availH = (Window.Y + Window.Height - 54) - y0;
            int cols = width >= 540 ? 4 : 2;
            int rows = 8 / cols;
            int gap = 8;
            int cardH = availH >= 380 ? 58 : 44;

            int sliderPanelY = y0 + rows * (cardH + gap) + 8;
            int sliderPanelH = Math.Min(154, Math.Max(104, availH - (rows * (cardH + gap) + 74)));
            int slX = x + 64;
            int slW = Math.Max(100, width - 128);
            int stepY = sliderPanelH >= 136 ? 34 : 26;
            int baseY = sliderPanelY + 36;

            int r = global::ZonderqOS.SystemSettings.CustomAccentR;
            int g = global::ZonderqOS.SystemSettings.CustomAccentG;
            int b = global::ZonderqOS.SystemSettings.CustomAccentB;

            if (Hit(mouseX, mouseY, slX - 4, baseY - 2, slW + 8, 24))
            {
                r = UiControls.ValueFromSliderX(mouseX, slX, slW, 0, 255);
                global::ZonderqOS.SystemSettings.SetCustomAccentRgb(r, g, b);
                global::ZonderqOS.SystemSettings.SetAccentTheme(SystemTheme.ThemeCustom);
                SetStatus("CUSTOM ACCENT UPDATED", Accent);
                return true;
            }
            if (Hit(mouseX, mouseY, slX - 4, baseY + stepY - 2, slW + 8, 24))
            {
                g = UiControls.ValueFromSliderX(mouseX, slX, slW, 0, 255);
                global::ZonderqOS.SystemSettings.SetCustomAccentRgb(r, g, b);
                global::ZonderqOS.SystemSettings.SetAccentTheme(SystemTheme.ThemeCustom);
                SetStatus("CUSTOM ACCENT UPDATED", Accent);
                return true;
            }
            if (Hit(mouseX, mouseY, slX - 4, baseY + stepY * 2 - 2, slW + 8, 24))
            {
                b = UiControls.ValueFromSliderX(mouseX, slX, slW, 0, 255);
                global::ZonderqOS.SystemSettings.SetCustomAccentRgb(r, g, b);
                global::ZonderqOS.SystemSettings.SetAccentTheme(SystemTheme.ThemeCustom);
                SetStatus("CUSTOM ACCENT UPDATED", Accent);
                return true;
            }
            return false;
        }

        private void HandlePageClick(int mouseX, int mouseY)
        {
            int sidebarWidth = System.Math.Min(SidebarWidth, System.Math.Max(184, Window.Width - 520));
            int contentX = Window.X + sidebarWidth;
            int contentWidth = System.Math.Max(1, Window.Width - sidebarWidth);

            if (selectedPage == PageAppearance)
            {
                int x = GetRowX(contentX);
                int width = GetRowWidth(contentX, contentWidth);
                int y0 = Window.Y + RowsTop;
                int availH = (Window.Y + Window.Height - 54) - y0;
                int cols = width >= 540 ? 4 : 2;
                int rows = 8 / cols;
                int gap = 8;
                int cardW = Math.Max(90, (width - gap * (cols - 1)) / cols);
                int cardH = availH >= 380 ? 58 : 44;

                for (int t = 0; t < 8; t++)
                {
                    int cx = x + (t % cols) * (cardW + gap);
                    int cy = y0 + (t / cols) * (cardH + gap);
                    if (Hit(mouseX, mouseY, cx, cy, cardW, cardH))
                    {
                        global::ZonderqOS.SystemSettings.SetAccentTheme(t);
                        SetStatus("THEME APPLIED: " + ThemeNames[t], Accent);
                        return;
                    }
                }

                int sliderPanelY = y0 + rows * (cardH + gap) + 8;
                int sliderPanelH = Math.Min(154, Math.Max(104, availH - (rows * (cardH + gap) + 74)));
                int hcY = sliderPanelY + sliderPanelH + 8;
                int hcH = Math.Min(54, (Window.Y + Window.Height - 48) - hcY);
                if (hcH >= 40 && Hit(mouseX, mouseY, x, hcY, width, hcH))
                {
                    bool next = !global::ZonderqOS.SystemSettings.HighContrast;
                    global::ZonderqOS.SystemSettings.SetHighContrast(next);
                    SetStatus(next ? "HIGH CONTRAST ENABLED" : "HIGH CONTRAST DISABLED", Accent);
                }
                return;
            }

            int row = GetRowAt(mouseX, mouseY);
            if (row < 0)
                return;

            switch (selectedPage)
            {
                case PagePersonalization:
                    if (row == 0) { global::ZonderqOS.SystemSettings.CycleDesktopBackground(); SetStatus("DESKTOP WALLPAPER CHANGED", Accent); }
                    else if (row == 1) { global::ZonderqOS.SystemSettings.CycleAccentTheme(); SetStatus("THEME CHANGED: " + SystemTheme.GetThemePresetDisplayName(SystemTheme.EffectiveThemeId), Accent); }
                    else if (row == 2) { global::ZonderqOS.SystemSettings.ToggleDesktopIcons(); SetStatus("DESKTOP ICONS TOGGLED", Accent); }
                    else if (row == 3) { global::ZonderqOS.SystemSettings.ToggleTaskbarDate(); SetStatus("TASKBAR DATE TOGGLED", Accent); }
                    else if (row == 4) { global::ZonderqOS.SystemSettings.ToggleTrayStatus(); SetStatus("TRAY STATUS TOGGLED", Accent); }
                    else if (row == 5)
                    {
                        global::ZonderqOS.Localization.LocalizationManager.SetLanguage(global::ZonderqOS.Localization.Language.English, false);
                        SetStatus("ENGLISH (en-US) ACTIVE", Good);
                    }
                    break;

                case PageDisplay:
                    if (row == 1)
                    {
                        int x = GetRowX(contentX);
                        int width = GetRowWidth(contentX, contentWidth);
                        int segW = 66, segGap = 4;
                        int totalW = segW * 3 + segGap * 2;
                        int startX = x + width - totalW - 14;
                        int nextMode = (global::ZonderqOS.SystemSettings.UiScaleMode + 1) % 3;
                        for (int i = 0; i < 3; i++)
                        {
                            int sx = startX + i * (segW + segGap);
                            if (mouseX >= sx && mouseX < sx + segW)
                            {
                                nextMode = i;
                                break;
                            }
                        }
                        global::ZonderqOS.SystemSettings.SetUiScaleMode(nextMode);
                        SetStatus("UI SCALE: " + UiScaleNames[nextMode], Accent);
                    }
                    else if (row == 3)
                    {
                        global::ZonderqOS.SystemSettings.ShiftTimeZone(1);
                        SetStatus("TIME ZONE SHIFTED", Good);
                    }
                    else if (row == 4)
                    {
                        global::ZonderqOS.SystemSettings.ToggleClockSeconds();
                        SetStatus("CLOCK SECONDS TOGGLED", Accent);
                    }
                    else if (row == 5)
                        CycleProfile();
                    break;

                case PageNetwork:
                    if (row == 1)
                    {
                        if (!global::ZonderqOS.SecurityContext.IsAuthenticated || global::ZonderqOS.SecurityContext.CurrentUid != 0)
                        {
                            SetStatus("ROOT PRIVILEGES REQUIRED TO CHANGE NETWORK MODE", Danger);
                        }
                        else
                        {
                            bool nextDhcp = !global::ZonderqOS.SystemSettings.NetworkUseDhcp;
                            global::ZonderqOS.SystemSettings.SetNetworkModeDhcp(nextDhcp);
                            RefreshSnapshot();
                            SetStatus(nextDhcp
                                ? "DHCP MODE SAVED TO /etc/zonderq/settings.conf"
                                : "STATIC IPv4 MODE SAVED TO /etc/zonderq/settings.conf", Accent);
                        }
                    }
                    else if (row == 0 || row == 2 || row == 3 || row == 4)
                        LaunchSubApp(new NetworkCenterApp(Window.X + 70, Window.Y + 40, applicationManager, null));
                    else if (row == 5)
                        LaunchSubApp(new DeviceManagerApp(Window.X + 70, Window.Y + 40));
                    break;

                case PageStorage:
                    if (row == 3)
                        LaunchSubApp(new DiskManagerApp(Window.X + 60, Window.Y + 35, null));
                    else if (row == 4)
                        LaunchSubApp(new StorageInfoApp(Window.X + 70, Window.Y + 40));
                    else if (row == 5)
                    {
                        RefreshSnapshot();
                        SetStatus("MEMORY AND DISK METRICS REFRESHED", Good);
                    }
                    break;

                case PageSecurity:
                    if (row == 2)
                        LaunchSubApp(new UserAccountsApp(Window.X + 80, Window.Y + 50));
                    else if (row == 3)
                        LaunchSubApp(new SystemLogApp(Window.X + 55, Window.Y + 25));
                    else if (row == 5)
                    {
                        RefreshSnapshot();
                        SetStatus("SECURITY INFORMATION REFRESHED", Good);
                    }
                    break;

                case PageSystem:
                    if (row == 0) CycleProfile();
                    else if (row == 2) LaunchSubApp(new DeviceManagerApp(Window.X + 70, Window.Y + 40));
                    else if (row == 3) LaunchTaskManager();
                    else if (row == 4) RequestPowerAction(1);
                    else if (row == 5)
                    {
                        global::ZonderqOS.SystemSettings.RestoreDefaults();
                        SetStatus("DEFAULT SETTINGS RESTORED", Warning);
                    }
                    break;

                case PageAbout:
                    if (row == 4)
                        LaunchSubApp(new DiagnosticsApp(Window.X + 90, Window.Y + 60, null));
                    else if (row == 5)
                        LaunchSubApp(new KernelAdvancedApp(Window.X + 60, Window.Y + 35));
                    break;
            }
        }

        private void LaunchSubApp(Application app)
        {
            if (applicationManager == null || app == null)
            {
                SetStatus("APPLICATION MANAGER UNAVAILABLE", Danger);
                return;
            }
            applicationManager.Launch(app);
            SetStatus("PANEL OPENED", Good);
        }

        private void LaunchTaskManager()
        {
            if (applicationManager == null)
                return;

            for (int i = 0; i < applicationManager.Applications.Count; i++)
            {
                if (applicationManager.Applications[i] is TaskManagerModernApp existing && existing.IsRunning)
                {
                    applicationManager.Activate(existing);
                    SetStatus("TASK MANAGER OPENED", Good);
                    return;
                }
            }

            applicationManager.Launch(new TaskManagerModernApp(Window.X + 40, Window.Y + 30, applicationManager, null));
            SetStatus("TASK MANAGER OPENED", Good);
        }

        private void CycleProfile()
        {
            global::ZonderqOS.SystemSettings.CyclePerformanceProfile();
            SetStatus("PERFORMANCE PROFILE CHANGED", Accent);
        }

        private void RequestPowerAction(int action)
        {
            if (IsPowerArmed(action))
            {
                if (action == 1)
                    global::ZonderqOS.SystemCore.SystemPower.Reboot("gui-reboot");
                else
                    global::ZonderqOS.SystemCore.SystemPower.Shutdown("gui-shutdown");
                return;
            }

            armedPowerAction = action;
            armedPowerTimestamp = Stopwatch.GetTimestamp();
            SetStatus(action == 1
                ? "RESTART ARMED - CLICK AGAIN TO CONFIRM"
                : "SHUTDOWN ARMED - CLICK AGAIN TO CONFIRM",
                action == 1 ? Warning : Danger);
        }

        private bool IsPowerArmed(int action)
        {
            if (armedPowerAction != action || armedPowerTimestamp <= 0 || Stopwatch.Frequency <= 0)
                return false;

            long now = Stopwatch.GetTimestamp();
            long elapsed = now - armedPowerTimestamp;
            if (elapsed < 0 || elapsed > Stopwatch.Frequency * 6L)
            {
                armedPowerAction = 0;
                armedPowerTimestamp = 0;
                return false;
            }
            return true;
        }

        private void RefreshSnapshot()
        {
            try
            {
                totalPages = PageAllocator.TotalPageCount;
                freePages = PageAllocator.FreePageCount;
                ulong physBytes = ZonderqOS.Hardware.PhysicalMemoryDetector.TotalPhysicalBytes;
                physicalRamMb = physBytes > 0 ? physBytes / (1024UL * 1024UL) : PagesToMb(totalPages);
                ulong instBytes = ZonderqOS.Hardware.PhysicalMemoryDetector.InstalledBytes;
                installedRamMb = instBytes / (1024UL * 1024UL);
            }
            catch
            {
                totalPages = 0;
                freePages = 0;
                physicalRamMb = 0;
                installedRamMb = 0;
            }

            try
            {
                if (CosmosGc.IsEnabled)
                {
                    gcHeapBytes = CosmosGc.GetHeapSizeBytes();
                    gcCommittedBytes = CosmosGc.GetTotalCommittedBytes();
                }
                else
                {
                    gcHeapBytes = 0;
                    gcCommittedBytes = 0;
                }
            }
            catch
            {
                gcHeapBytes = 0;
                gcCommittedBytes = 0;
            }

            try
            {
                storageDeviceCount = StorageManager.DeviceCount;
                partitionCount = StorageManager.Partitions.Count;
            }
            catch
            {
                storageDeviceCount = 0;
                partitionCount = 0;
            }

            try
            {
                schedulerThreadCount = SchedulerManager.ThreadCount;
                schedulerCpuCount = SchedulerManager.CpuCount;
                schedulerName = SchedulerManager.Current != null && !string.IsNullOrEmpty(SchedulerManager.Current.Name)
                    ? SchedulerManager.Current.Name : "N/A";
            }
            catch
            {
                schedulerThreadCount = 0;
                schedulerCpuCount = 0;
                schedulerName = "N/A";
            }

            try
            {
                global::ZonderqOS.Network.Refresh();
                networkReady = global::ZonderqOS.Network.IsReady;
                networkDeviceCount = global::ZonderqOS.Network.Devices.Count;
                networkHardwareCount = global::ZonderqOS.Network.AllDetectedInterfaces.Count;
                unsupportedNicOnly = networkDeviceCount == 0 && networkHardwareCount > 0;
                var activeDev = global::ZonderqOS.Network.ActiveDevice;
                if (activeDev != null && !string.IsNullOrEmpty(activeDev.Name))
                {
                    activeNetworkName = activeDev.Name;
                    activeNetworkModel = activeDev.HardwareModel ?? activeDev.InterfaceKind ?? "Ethernet";
                    networkRouteSummary = "GW " + activeDev.DefaultGateway + "  DNS " + activeDev.DnsServer;
                }
                else if (unsupportedNicOnly)
                {
                    var firstHw = global::ZonderqOS.Network.AllDetectedInterfaces[0];
                    activeNetworkName = firstHw.VendorDeviceId;
                    activeNetworkModel = firstHw.HardwareModel + " (Unsupported Driver)";
                    networkRouteSummary = "PCI detected; no Cosmos driver bound";
                }
                else
                {
                    activeNetworkName = "NONE";
                    activeNetworkModel = "No network adapter detected";
                    networkRouteSummary = "GW 0.0.0.0  DNS 0.0.0.0";
                }
                var address = NetworkConfigManager.CurrentAddress;
                ipAddress = address != null ? address.ToString() : "0.0.0.0";
            }
            catch
            {
                networkReady = false;
                networkDeviceCount = 0;
                networkHardwareCount = 0;
                unsupportedNicOnly = false;
                activeNetworkName = "NONE";
                activeNetworkModel = "Network status unavailable";
                networkRouteSummary = "GW 0.0.0.0  DNS 0.0.0.0";
                ipAddress = "0.0.0.0";
            }

            currentUser = global::ZonderqOS.SecurityContext.CurrentUser ?? "unknown";
            currentUid = global::ZonderqOS.SecurityContext.CurrentUid;
            userCount = CountLocalUsers();
            ReadAuditStatus();
        }

        private static int CountLocalUsers()
        {
            try
            {
                const string path = "/etc/passwd";
                if (!File.Exists(path))
                    return 0;
                string[] lines = File.ReadAllLines(path);
                int count = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(lines[i]))
                        count++;
                }
                return count;
            }
            catch
            {
                return 0;
            }
        }

        private void ReadAuditStatus()
        {
            try
            {
                SecurityLogger.Flush();
                const string path = "/var/log/auth.log";
                auditLogPresent = File.Exists(path);
                auditLogBytes = auditLogPresent ? new FileInfo(path).Length : 0;
            }
            catch
            {
                auditLogPresent = false;
                auditLogBytes = 0;
            }
        }

        private int GetSidebarPageAt(int mouseX, int mouseY)
        {
            int sidebarWidth = System.Math.Min(SidebarWidth, System.Math.Max(184, Window.Width - 520));
            int x = Window.X + 9;
            int width = sidebarWidth - 16;
            for (int i = 0; i < PageNames.Length; i++)
            {
                int y = Window.Y + SidebarTop + i * SidebarItemHeight;
                if (Hit(mouseX, mouseY, x, y, width, SidebarItemHeight - 4))
                    return i;
            }
            return -1;
        }

        private int GetRowAt(int mouseX, int mouseY)
        {
            int sidebarWidth = System.Math.Min(SidebarWidth, System.Math.Max(184, Window.Width - 520));
            int contentX = Window.X + sidebarWidth;
            int contentWidth = System.Math.Max(1, Window.Width - sidebarWidth);
            int x = GetRowX(contentX);
            int width = GetRowWidth(contentX, contentWidth);
            for (int i = 0; i < 6; i++)
            {
                int y = GetRowY(i);
                if (Hit(mouseX, mouseY, x, y, width, EffectiveRowHeight))
                    return i;
            }
            return -1;
        }

        private static bool Hit(int px, int py, int x, int y, int width, int height)
        {
            return px >= x && px < x + width && py >= y && py < y + height;
        }

        private static string BoolLabel(bool value)
        {
            return value ? "ENABLED" : "DISABLED";
        }

        private static ulong PagesToMb(ulong pages)
        {
            return pages * PageAllocator.PageSize / 1024UL / 1024UL;
        }

        private int GetRowX(int contentX)
        {
            return contentX + 18;
        }

        private int GetRowY(int index)
        {
            return Window.Y + RowsTop + index * (EffectiveRowHeight + RowGap);
        }

        private int GetRowWidth(int contentX, int contentWidth)
        {
            return System.Math.Max(220, contentWidth - 36);
        }

        private void SetStatus(string message, Color color)
        {
            statusMessage = string.IsNullOrEmpty(message) ? "READY" : message;
            statusColor = color;
        }
    }
}
