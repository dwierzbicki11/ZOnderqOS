using System;
using System.Collections.Generic;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI;
using ZonderqOS.GUI.Icons;
using ZonderqOS.Security;
using ZonderqOS.SystemCore;
using ZonderqOS.SystemCore.Updates;

namespace ZonderqOS.GUI.Apps
{
    public sealed class SystemUpdaterApp : Application
    {
        private static Color Surface => SystemTheme.WindowBackground;
        private static Color Panel => SystemTheme.PanelSurface;
        private static Color PanelHover => SystemTheme.PanelHover;
        private static Color Border => SystemTheme.Border;
        private static Color TextColor => SystemTheme.PrimaryText;
        private static Color MutedColor => SystemTheme.MutedText;
        private static Color AccentColor => SystemTheme.Accent;
        private static Color GreenColor => SystemTheme.Success;
        private static Color GoldColor => SystemTheme.Warning;
        private static Color RedColor => SystemTheme.Error;

        private const int HeaderHeight = 38;
        private int activeTab = 0; // 0 = Changelog, 1 = Files/Payload, 2 = Storage/Slots, 3 = History
        private readonly Action closeCallback;

        private string statusMessage = "Ready to check USB or HTTPS OTA updates.";
        private Color statusColor = MutedColor;

        private enum UpdateOp { None, Checking, Downloading, Installing, RollingBack }
        private UpdateOp currentOp = UpdateOp.None;
        private int currentOpStep = 0;

        private bool isBusy = false;
        private int currentProgress = 0;
        private string currentStepText = string.Empty;

        private static readonly string[] TabLabels = { "CHANGELOG", "FILES AND PAYLOAD", "A/B SLOTS AND USB", "HISTORY AND SNAPSHOTS" };
        private static readonly UpdatePackageInfo EmptyPackage = new UpdatePackageInfo();

        private StorageEnvironmentInfo cachedEnvInfo = new StorageEnvironmentInfo();
        private List<string> cachedHistory = new List<string>();
        private bool cachedHasRollback = false;
        private string cachedPayloadDir = string.Empty;

        public SystemUpdaterApp(int x, int y, Action onClose) : base("System Updates")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 620, 478, "ZonderqOS Update Center");
            Window.CloseAction = Close;

            UpdateManager.Initialize();
            BootSlotManager.Initialize();
            RefreshCachedState();

            // Look for an update as soon as the app opens, without a click. The check runs
            // on its own thread (USB first, then the release server when online).
            if (!UpdateManager.IsRebootRequired && !UpdateManager.IsOnlineCheckRunning &&
                !(UpdateManager.Status == UpdateStatus.Available && UpdateManager.AvailablePackage != null))
                CheckUpdatesNow(false);
        }

        // Result of a check running on a worker thread (see StartCheckThread).
        private volatile bool checkDone;
        private bool checkFound;
        private string checkMessage = string.Empty;
        private bool checkThreadStarted;
        private bool checkForce;

        private void StartCheckThread(bool force)
        {
            checkDone = false;
            checkThreadStarted = true;
            try
            {
                var thread = new System.Threading.Thread(() =>
                {
                    bool found = false;
                    string msg;
                    try
                    {
                        found = UpdateManager.CheckForUpdates(force, out _, out msg);
                    }
                    catch (Exception ex)
                    {
                        msg = "Error checking for updates: " + ex.Message;
                    }
                    checkFound = found;
                    checkMessage = msg ?? string.Empty;
                    checkDone = true;
                });
                thread.IsBackground = true;
                thread.Name = "update-check";
                thread.Start();
            }
            catch (Exception ex)
            {
                checkFound = false;
                checkMessage = "Could not start the update check: " + ex.Message;
                checkDone = true;
            }
        }

        private void RefreshCachedState()
        {
            UpdatePackageInfo pkg = UpdateManager.AvailablePackage ?? EmptyPackage;
            cachedPayloadDir = UpdateManager.FindPayloadDirectory(pkg);
            cachedEnvInfo = UpdateManager.GetStorageEnvironmentInfo();
            cachedHistory = UpdateManager.GetHistory();
            cachedHasRollback = UpdateManager.HasRollbackSnapshot();
        }

        public override void Close()
        {
            isBusy = false;
            currentOp = UpdateOp.None;
            currentOpStep = 0;
            base.Close();
            closeCallback?.Invoke();
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            base.HandleKeyboard(key);
            if (key == null) return;

            if (isBusy)
            {
                if (key.Key == ConsoleKeyEx.Escape || key.Key == ConsoleKeyEx.F5)
                {
                    statusMessage = "Update in progress - please wait for completion.";
                    statusColor = GoldColor;
                }
                return;
            }

            if (key.Key == ConsoleKeyEx.Escape)
            {
                Close();
                return;
            }

            if (key.Key == ConsoleKeyEx.F5)
            {
                CheckUpdatesNow(true);
            }
        }

        // History tab: the wheel scrolls back through older entries (6 are visible).
        private int historyScrollBack;
        private int historyWheelRemainder;

        public override void HandleScroll(int mouseX, int mouseY, int delta)
        {
            if (activeTab != 3)
                return;
            int steps = ZonderqOS.GUI.ScrollInput.ToSteps(delta, 3, ref historyWheelRemainder);
            int maxBack = Math.Max(0, cachedHistory.Count - 6);
            // Wheel down moves toward the newest entries.
            historyScrollBack = Math.Max(0, Math.Min(maxBack, historyScrollBack - steps));
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            base.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked, rightClicked, rightWasClicked);

            if (!Window.Visible || Window.IsMinimized)
                return;

            if (leftClicked && !leftWasClicked)
            {
                int wx = Window.X;
                int wy = Window.Y + HeaderHeight;

                // Tab switching remains responsive even while an operation runs.
                int tabY = wy + 150;
                int tabW = (Window.Width - 24 - 18) / 4;
                int tabH = 26;
                for (int t = 0; t < 4; t++)
                {
                    int tx = wx + 12 + t * (tabW + 6);
                    if (Hit(mouseX, mouseY, tx, tabY, tabW, tabH))
                    {
                        activeTab = t;
                        return;
                    }
                }

                if (isBusy)
                {
                    statusMessage = "Update in progress - please wait for completion.";
                    statusColor = GoldColor;
                    return;
                }

                // 1. Channel Selector Pill (wx + 12, wy + 76, 118, 24)
                if (Hit(mouseX, mouseY, wx + 12, wy + 76, 118, 24))
                {
                    CycleChannel();
                    return;
                }

                // 1b. Source Selector Pill (wx + 134, wy + 76, 126, 24)
                if (Hit(mouseX, mouseY, wx + 134, wy + 76, 126, 24))
                {
                    CycleSourceMode();
                    return;
                }

                // 2. [SPRAWDŹ USB] (wx + 360, wy + 76, 115, 24)
                if (Hit(mouseX, mouseY, wx + 360, wy + 76, 115, 24))
                {
                    CheckUpdatesNow(false);
                    return;
                }

                // 3. [PRZYWRÓĆ (ROLLBACK)] (wx + 482, wy + 76, 122, 24)
                if (Hit(mouseX, mouseY, wx + 482, wy + 76, 122, 24))
                {
                    PerformRollback();
                    return;
                }

                // 4. Action Banner Button (Install or Reboot)
                if (UpdateManager.Status == UpdateStatus.Available && UpdateManager.AvailablePackage != null)
                {
                    if (Hit(mouseX, mouseY, wx + 450, wy + 110, 154, 28))
                    {
                        PerformInstall();
                        return;
                    }
                }
                else if (UpdateManager.IsRebootRequired)
                {
                    if (Hit(mouseX, mouseY, wx + 450, wy + 110, 154, 28))
                    {
                        PerformReboot();
                        return;
                    }
                }
            }
        }

        private static bool Hit(int mx, int my, int x, int y, int w, int h)
        {
            return mx >= x && mx < x + w && my >= y && my < y + h;
        }

        private static bool IsRootAuthorized()
        {
            return SecurityContext.IsAuthenticated && SecurityContext.CurrentUid == 0;
        }

        private bool RequireRootAccess(string actionDescription)
        {
            if (IsRootAuthorized())
                return true;

            statusMessage = "Permission denied: administrator (root) privileges required.";
            statusColor = RedColor;
            SecurityLogger.LogEvent("WARN",
                "Unauthorized SystemUpdater action (" + actionDescription + ") by " +
                (SecurityContext.CurrentUser ?? "?"));
            return false;
        }

        private void CycleChannel()
        {
            if (isBusy || !RequireRootAccess("change-channel"))
                return;

            UpdateChannel cur = UpdateManager.Channel;
            UpdateChannel next = cur switch
            {
                UpdateChannel.Stable => UpdateChannel.Lts,
                UpdateChannel.Lts => UpdateChannel.Beta,
                UpdateChannel.Beta => UpdateChannel.Testing,
                _ => UpdateChannel.Stable
            };

            UpdateManager.SetChannel(next);
            statusMessage = "Switched channel to: " + next.ToString().ToUpperInvariant();
            statusColor = AccentColor;
            CheckUpdatesNow(false);
        }

        private void CycleSourceMode()
        {
            if (isBusy || !RequireRootAccess("change-source"))
                return;

            UpdateSourceMode cur = UpdateManager.SourceMode;
            UpdateSourceMode next = cur switch
            {
                UpdateSourceMode.UsbOffline => UpdateSourceMode.CloudAuto,
                UpdateSourceMode.CloudAuto => UpdateSourceMode.CloudOnly,
                _ => UpdateSourceMode.UsbOffline
            };

            UpdateManager.SetSourceMode(next);
            statusMessage = "Update source: " + next.ToString().ToUpperInvariant();
            statusColor = AccentColor;
        }

        public override bool NeedsContinuousRedraw => isBusy;

        public override void Update()
        {
            base.Update();

            if (!isBusy || currentOp == UpdateOp.None)
                return;

            if (currentOp == UpdateOp.Checking)
            {
                if (!checkThreadStarted)
                    StartCheckThread(checkForce);
                if (!checkDone)
                    return;
                checkThreadStarted = false;
                isBusy = false;
                currentOp = UpdateOp.None;
                statusMessage = checkMessage;
                statusColor = checkFound ? GreenColor : MutedColor;
                RefreshCachedState();
                return;
            }

            if (currentOp == UpdateOp.Downloading)
            {
                if (!IsRootAuthorized())
                {
                    isBusy = false;
                    currentOp = UpdateOp.None;
                    statusMessage = "Permission denied: administrator (root) privileges required.";
                    statusColor = RedColor;
                    return;
                }

                UpdatePackageInfo pkg = UpdateManager.AvailablePackage;
                string dlErr;
                bool ok = UpdateManager.DownloadOnlinePackage(pkg, (pct, txt) =>
                {
                    currentProgress = pct;
                    currentStepText = txt;
                    GuiManager.PumpFrame();
                }, out dlErr);

                if (!ok)
                {
                    isBusy = false;
                    currentOp = UpdateOp.None;
                    statusMessage = "OTA download failed: " + dlErr;
                    statusColor = RedColor;
                    RefreshCachedState();
                    return;
                }

                currentOp = UpdateOp.Installing;
                currentOpStep = 0;
                currentProgress = 5;
                currentStepText = "Installing verified OTA package...";
                statusMessage = "Installing verified OTA package...";
                statusColor = AccentColor;
                RefreshCachedState();
                return;
            }

            if (currentOp == UpdateOp.Installing)
            {
                if (!IsRootAuthorized())
                {
                    isBusy = false;
                    currentOp = UpdateOp.None;
                    statusMessage = "Permission denied: administrator (root) privileges required.";
                    statusColor = RedColor;
                    return;
                }

                UpdatePackageInfo pkg = UpdateManager.AvailablePackage;
                if (pkg == null)
                {
                    isBusy = false;
                    currentOp = UpdateOp.None;
                    statusMessage = "No update package selected.";
                    statusColor = RedColor;
                    return;
                }

                string err;
                bool stepResult = UpdateManager.ApplyUpdateStep(pkg, ref currentOpStep, (pct, txt) =>
                {
                    currentProgress = pct;
                    currentStepText = txt;
                    GuiManager.PumpFrame();
                }, out err);

                if (!stepResult)
                {
                    isBusy = false;
                    currentOp = UpdateOp.None;
                    statusMessage = "Installation error: " + err;
                    statusColor = RedColor;
                    RefreshCachedState();
                }
                else if (currentOpStep == -1)
                {
                    isBusy = false;
                    currentOp = UpdateOp.None;
                    statusMessage = $"Installed successfully to slot {BootSlotManager.ActiveSlot}! Restart required.";
                    statusColor = GreenColor;
                    RefreshCachedState();
                }
                return;
            }

            if (currentOp == UpdateOp.RollingBack)
            {
                if (!IsRootAuthorized())
                {
                    isBusy = false;
                    currentOp = UpdateOp.None;
                    statusMessage = "Permission denied: administrator (root) privileges required.";
                    statusColor = RedColor;
                    return;
                }

                string err;
                bool stepResult = UpdateManager.RollbackStep(ref currentOpStep, (pct, txt) =>
                {
                    currentProgress = pct;
                    currentStepText = txt;
                    GuiManager.PumpFrame();
                }, out err);

                if (!stepResult)
                {
                    isBusy = false;
                    currentOp = UpdateOp.None;
                    statusMessage = "Rollback error: " + err;
                    statusColor = RedColor;
                    RefreshCachedState();
                }
                else if (currentOpStep == -1)
                {
                    isBusy = false;
                    currentOp = UpdateOp.None;
                    statusMessage = $"Restored slot {BootSlotManager.ActiveSlot} and system state. Restart required.";
                    statusColor = GoldColor;
                    RefreshCachedState();
                }
                return;
            }
        }

        private void CheckUpdatesNow(bool force)
        {
            if (isBusy)
                return;

            isBusy = true;
            checkForce = force;
            checkThreadStarted = false;
            currentOp = UpdateOp.Checking;
            currentProgress = 100;
            currentStepText = UpdateManager.SourceMode == UpdateSourceMode.UsbOffline
                ? "Scanning USB drive for update packages..."
                : "Checking USB and HTTPS OTA release server...";
            statusMessage = "Checking for updates...";
            statusColor = AccentColor;
        }

        private void PerformInstall()
        {
            if (isBusy || !RequireRootAccess("install"))
                return;

            UpdatePackageInfo pkg = UpdateManager.AvailablePackage;
            if (pkg == null) return;

            isBusy = true;
            if (pkg.IsRemotePendingDownload)
            {
                currentOp = UpdateOp.Downloading;
                currentOpStep = 0;
                currentProgress = 2;
                currentStepText = "Connecting over HTTPS (TLS 1.2/1.3)...";
                statusMessage = "Downloading verified OTA package...";
                statusColor = AccentColor;
            }
            else
            {
                currentOp = UpdateOp.Installing;
                currentOpStep = 0;
                currentProgress = 5;
                currentStepText = "Initializing update installer...";
                statusMessage = "Installing update package...";
                statusColor = AccentColor;
            }
        }

        private void PerformRollback()
        {
            if (isBusy || !RequireRootAccess("rollback"))
                return;

            if (!UpdateManager.HasRollbackSnapshot())
            {
                statusMessage = "No rollback snapshot is available.";
                statusColor = RedColor;
                return;
            }

            isBusy = true;
            currentOp = UpdateOp.RollingBack;
            currentOpStep = 0;
            currentProgress = 10;
            currentStepText = "Initializing rollback...";
            statusMessage = "Restoring system snapshot...";
            statusColor = GoldColor;
        }

        private void PerformReboot()
        {
            if (isBusy || !RequireRootAccess("reboot"))
                return;

            statusMessage = "Restarting ZOnderqOS...";
            statusColor = GoldColor;
            global::ZonderqOS.SystemCore.SystemPower.Reboot("gui-update-reboot");
        }

        public override void Render(Canvas canvas)
        {
            if (!Window.Visible || Window.IsMinimized)
                return;

            Window.Render(canvas);

            int wx = Window.X;
            int wy = Window.Y + HeaderHeight;
            int ww = Window.Width;

            // Background
            canvas.DrawFilledRectangle(Surface, wx, wy, ww, Window.Height - HeaderHeight);

            // 1. Top Banner Card (wy + 8, h: 62)
            RenderTopBanner(canvas, wx + 12, wy + 8, ww - 24, 62);

            // 2. Channel & Actions Row (wy + 76, h: 26)
            RenderChannelRow(canvas, wx + 12, wy + 76, ww - 24, 26);

            // 3. Action / Alert Banner (wy + 108, h: 36)
            RenderActionBanner(canvas, wx + 12, wy + 108, ww - 24, 36);

            // 4. Tabs (wy + 150, h: 26)
            RenderTabs(canvas, wx + 12, wy + 150, ww - 24, 26);

            // 5. Active Tab Content (wy + 180, h: 218)
            RenderTabContent(canvas, wx + 12, wy + 180, ww - 24, 218);

            // 6. Footer (wy + 404, h: 26)
            UiPainter.RoundedPanel(canvas, wx + 12, wy + 404, ww - 24, 26, 4, Panel, Border);
            SmallTextRenderer.Draw(canvas, statusMessage, wx + 20, wy + 411, statusColor);
        }

        private void RenderTopBanner(Canvas canvas, int x, int y, int w, int h)
        {
            Color bannerBg = Panel;
            Color bannerBorder = Border;
            string title = "ZonderqOS kernel is up to date";
            Color titleCol = GreenColor;
            string subtitle = $"{KernelBuildInfo.DisplayTitle} (Kernel {KernelBuildInfo.KernelVersion}, Build {KernelBuildInfo.KernelBuild}) | Slot: {BootSlotManager.ActiveSlot} | {KernelBuildInfo.CosmosVersion}";

            if (UpdateManager.IsRebootRequired)
            {
                title = "Restart required";
                titleCol = GoldColor;
                subtitle = $"New kernel is ready in slot {BootSlotManager.ActiveSlot}. Restart the system.";
                bannerBorder = GoldColor;
            }
            else if (UpdateManager.Status == UpdateStatus.Available && UpdateManager.AvailablePackage != null)
            {
                UpdatePackageInfo avail = UpdateManager.AvailablePackage;
                title = (avail.IsRemotePendingDownload ? "Update available online: " : "USB update available: ") +
                        avail.Version + " (build " + avail.BuildNumber + ")";
                titleCol = AccentColor;
                subtitle = avail.Title + " (" + avail.Severity + ")" +
                           (avail.IsRemotePendingDownload ? " - click INSTALL to download and install" : string.Empty);
                bannerBorder = AccentColor;
            }
            else if (!string.Equals(KernelBuildInfo.KernelVersion, UpdateManager.CurrentVersion, StringComparison.OrdinalIgnoreCase))
            {
                title = "Kernel and disk image mismatch detected!";
                titleCol = GoldColor;
                subtitle = $"Running: {KernelBuildInfo.KernelVersion} | On disk: {UpdateManager.CurrentVersion}. Restart required.";
                bannerBorder = GoldColor;
            }

            UiPainter.RoundedPanel(canvas, x, y, w, h, UiMetrics.TileRadius, bannerBg, bannerBorder);
            canvas.DrawFilledRectangle(titleCol, x + 10, y + 1, Math.Max(8, w - 20), 2);

            // Status Icon Badge
            IconManager.DrawBadge(canvas, IconType.Refresh, x + 12, y + 15, 32, 8);

            // Text
            ModernFontAtlas.DrawTextClipped(canvas, title, x + 54, y + 11, Math.Max(40, w - 66), ModernFontSize.Body, titleCol, bannerBg);
            ModernFontAtlas.DrawTextClipped(canvas, subtitle, x + 54, y + 34, Math.Max(40, w - 66), ModernFontSize.Small, MutedColor, bannerBg);
        }

        private void RenderChannelRow(Canvas canvas, int x, int y, int w, int h)
        {
            string chText = UpdateManager.Channel switch
            {
                UpdateChannel.Lts => "CHANNEL: LTS",
                UpdateChannel.Beta => "CHANNEL: BETA",
                UpdateChannel.Testing => "CHANNEL: TESTING",
                _ => "CHANNEL: STABLE"
            };
            UiControls.DrawButton(canvas, x, y, 118, h, chText, false, false, false, false);

            string srcText = UpdateManager.SourceMode switch
            {
                UpdateSourceMode.CloudOnly => "CLOUD (OTA)",
                UpdateSourceMode.CloudAuto => "AUTO (USB/CLOUD)",
                _ => "USB (OFFLINE)"
            };
            UiControls.DrawButton(canvas, x + 122, y, 126, h, srcText, false, false, false, false);

            UiControls.DrawButton(canvas, x + w - 245, y, 115, h, "CHECK UPDATES", true, false, false, false);

            bool hasBackup = cachedHasRollback;
            UiControls.DrawButton(canvas, x + w - 124, y, 120, h, "RESTORE SNAPSHOT", false, false, false, !hasBackup);
        }

        private void RenderActionBanner(Canvas canvas, int x, int y, int w, int h)
        {
            if (isBusy)
            {
                UiPainter.RoundedPanel(canvas, x, y, w, h, UiMetrics.TileRadius, Panel, Border);
                SmallTextRenderer.Draw(canvas, currentStepText, x + 12, y + 5, TextColor);
                int pctX = x + 18 + SmallTextRenderer.Width(currentStepText);
                SmallTextRenderer.Draw(canvas, "(", pctX, y + 5, TextColor);
                ulong pctVal = (ulong)Math.Max(0, currentProgress);
                SmallTextRenderer.DrawUInt(canvas, pctVal, pctX + 6, y + 5, TextColor);
                SmallTextRenderer.Draw(canvas, "%)", pctX + 6 + SmallTextRenderer.WidthUInt(pctVal), y + 5, TextColor);

                UiComponents.DrawProgressBar(canvas, x + 12, y + 20, w - 24, 9, currentProgress, 100, AccentColor);
                return;
            }

            if (UpdateManager.Status == UpdateStatus.Available && UpdateManager.AvailablePackage != null)
            {
                UpdatePackageInfo pkg = UpdateManager.AvailablePackage;
                UiPainter.RoundedPanel(canvas, x, y, w, h, UiMetrics.TileRadius, Panel, AccentColor);
                string prefix = pkg.IsRemotePendingDownload ? "OTA update: " : "USB/Local package: ";
                string signText = pkg.IsSigned ? (pkg.IsSignatureValid ? " [SIGNATURE OK]" : " [INVALID SIGNATURE]") : "";
                ModernFontAtlas.DrawTextClipped(canvas, prefix + pkg.Version + " - " + pkg.Title + signText, x + 12, y + 10, w - 180, ModernFontSize.Small, TextColor, Panel);
                UiControls.DrawButton(canvas, x + w - 158, y + 4, 150, 28, pkg.IsRemotePendingDownload ? "DOWNLOAD & INSTALL" : "INSTALL NOW", true, false, false, false);
            }
            else if (UpdateManager.IsRebootRequired)
            {
                UiPainter.RoundedPanel(canvas, x, y, w, h, UiMetrics.TileRadius, Panel, GoldColor);
                ModernFontAtlas.DrawTextClipped(canvas, "Update installed. Restart will load slot " + BootSlotManager.ActiveSlot, x + 12, y + 10, w - 180, ModernFontSize.Small, GoldColor, Panel);
                UiControls.DrawButton(canvas, x + w - 158, y + 4, 150, 28, "RESTART NOW", true, false, false, false);
            }
            else
            {
                UiPainter.RoundedPanel(canvas, x, y, w, h, UiMetrics.TileRadius, Panel, Border);
                ModernFontAtlas.DrawTextClipped(canvas, "No pending updates. Press F5 or [CHECK UPDATES] to refresh.", x + 12, y + 10, w - 24, ModernFontSize.Small, MutedColor, Panel);
            }
        }

        private void RenderTabs(Canvas canvas, int x, int y, int w, int h)
        {
            int tabW = (w - 18) / 4;

            for (int i = 0; i < 4; i++)
            {
                int tx = x + i * (tabW + 6);
                bool isSel = (i == activeTab);
                UiControls.DrawTabPill(canvas, tx, y, tabW, h, TabLabels[i], isSel, false);
            }
        }

        private void RenderTabContent(Canvas canvas, int x, int y, int w, int h)
        {
            UiPainter.RoundedPanel(canvas, x, y, w, h, 4, Panel, Border);

            if (activeTab == 0)
            {
                // Tab 0: Changelog
                UpdatePackageInfo pkg = UpdateManager.AvailablePackage ?? EmptyPackage;
                SmallTextRenderer.Draw(canvas, "Package version: " + pkg.Version + " - " + pkg.Title, x + 14, y + 10, AccentColor);
                SmallTextRenderer.Draw(canvas, "Release date: " + pkg.ReleaseDate + " | Severity: " + pkg.Severity + " | Theme: " + pkg.TargetThemeName, x + 14, y + 26, MutedColor);

                canvas.DrawLine(Border, x + 14, y + 42, x + w - 14, y + 42);

                int lineY = y + 50;
                for (int i = 0; i < pkg.Changelog.Length && i < 6; i++)
                {
                    canvas.DrawFilledRectangle(AccentColor, x + 16, lineY + 4, 6, 6);
                    SmallTextRenderer.Draw(canvas, pkg.Changelog[i], x + 30, lineY, TextColor);
                    lineY += 23;
                }

                string hashDisplay = string.IsNullOrEmpty(pkg.KernelSha256) ? (string.IsNullOrEmpty(pkg.ExpectedSha256) ? "No checksum" : pkg.ExpectedSha256) : pkg.KernelSha256;
                SmallTextRenderer.Draw(canvas, "Kernel SHA-256: " + hashDisplay, x + 14, y + h - 20, MutedColor);
            }
            else if (activeTab == 1)
            {
                // Tab 1: Components and Payload Files
                UpdatePackageInfo pkg = UpdateManager.AvailablePackage ?? EmptyPackage;
                string payloadDir = cachedPayloadDir;
                string pDirText = string.IsNullOrEmpty(payloadDir) ? "Payload directory is missing" : payloadDir;

                SmallTextRenderer.Draw(canvas, "System components and update payload:", x + 14, y + 10, AccentColor);
                SmallTextRenderer.Draw(canvas, "Payload directory: " + pDirText + " | Kernel: " + (string.IsNullOrEmpty(pkg.KernelImagePath) ? "Missing" : pkg.KernelImagePath), x + 14, y + 26, MutedColor);
                canvas.DrawLine(Border, x + 14, y + 42, x + w - 14, y + 42);

                int lineY = y + 50;
                for (int i = 0; i < pkg.Components.Length && i < 5; i++)
                {
                    canvas.DrawFilledRectangle(GreenColor, x + 16, lineY + 4, 6, 6);
                    SmallTextRenderer.Draw(canvas, pkg.Components[i], x + 30, lineY, TextColor);
                    lineY += 22;
                }

                lineY += 6;
                canvas.DrawFilledRectangle(GoldColor, x + 16, lineY + 4, 6, 6);
                string signDesc = pkg.IsSigned ? (pkg.IsSignatureValid ? "SHA-256 / Ed25519 signature: VERIFIED" : "Digital signature: INVALID!") : "Digital signature: Missing (unsigned release)";
                SmallTextRenderer.Draw(canvas, signDesc, x + 30, lineY, pkg.IsSigned && pkg.IsSignatureValid ? GreenColor : GoldColor);
                lineY += 22;

                canvas.DrawFilledRectangle(AccentColor, x + 16, lineY + 4, 6, 6);
                SmallTextRenderer.Draw(canvas, "Installing to slot: " + BootSlotManager.GetInactiveSlot() + " while preserving the previous version.", x + 30, lineY, AccentColor);
            }
            else if (activeTab == 2)
            {
                // Tab 2: Dual Boot Slots A/B & Storage Environment
                SmallTextRenderer.Draw(canvas, "A/B boot layout and Limine slot diagnostics:", x + 14, y + 10, AccentColor);
                SmallTextRenderer.Draw(canvas, $"Active: Slot {BootSlotManager.ActiveSlot} | Fallback: Slot {BootSlotManager.FallbackSlot} | Status: {(KernelBuildInfo.IsHealthyAndConfirmed ? "CONFIRMED (HEALTHY)" : "PENDING")}", x + 14, y + 26, MutedColor);
                canvas.DrawLine(Border, x + 14, y + 42, x + w - 14, y + 42);

                int lineY = y + 50;

                // Slot A
                Color ca = BootSlotManager.ActiveSlot == BootSlotManager.SlotA ? GreenColor : MutedColor;
                canvas.DrawFilledRectangle(ca, x + 16, lineY + 4, 6, 6);
                SmallTextRenderer.Draw(canvas, $"SLOT A: {BootSlotManager.SlotAPath} [Version: {BootSlotManager.SlotAVersion}, Status: {BootSlotManager.SlotAStatus}]", x + 30, lineY, TextColor);
                lineY += 23;

                // Slot B
                Color cb = BootSlotManager.ActiveSlot == BootSlotManager.SlotB ? GreenColor : MutedColor;
                canvas.DrawFilledRectangle(cb, x + 16, lineY + 4, 6, 6);
                SmallTextRenderer.Draw(canvas, $"SLOT B: {BootSlotManager.SlotBPath} [Version: {BootSlotManager.SlotBVersion}, Status: {BootSlotManager.SlotBStatus}]", x + 30, lineY, TextColor);
                lineY += 23;

                // Watchdog state
                canvas.DrawFilledRectangle(AccentColor, x + 16, lineY + 4, 6, 6);
                SmallTextRenderer.Draw(canvas, $"Boot watchdog: Attempts: {BootSlotManager.BootAttempts}/{BootSlotManager.MaxBootAttempts} (automatic failover after 3 failed boots)", x + 30, lineY, TextColor);
                lineY += 23;

                // Storage environment
                StorageEnvironmentInfo env = cachedEnvInfo;
                Color c4 = env.HasUpdatesDir ? GreenColor : GoldColor;
                canvas.DrawFilledRectangle(c4, x + 16, lineY + 4, 6, 6);
                SmallTextRenderer.Draw(canvas, $"USB /updates folder: {(env.HasUpdatesDir ? "AVAILABLE" : "MISSING")} | Manifest: {(env.HasManifest ? "DETECTED" : "MISSING")} | Kernel: {(env.HasKernelBinary ? "DETECTED" : "MISSING")}", x + 30, lineY, TextColor);
                lineY += 26;

                SmallTextRenderer.Draw(canvas, "Target slot for next update: Slot " + BootSlotManager.GetInactiveSlot(), x + 14, y + h - 20, AccentColor);
            }
            else if (activeTab == 3)
            {
                // Tab 3: History & Snapshots
                SmallTextRenderer.Draw(canvas, "Update and rollback history (/var/log/update.log):", x + 14, y + 10, AccentColor);
                SmallTextRenderer.Draw(canvas, "Restore point: " + (cachedHasRollback ? "ACTIVE (snapshot saved to /var/updates/backup)" : "MISSING"), x + 14, y + 26, MutedColor);
                canvas.DrawLine(Border, x + 14, y + 42, x + w - 14, y + 42);

                List<string> history = cachedHistory;
                if (history.Count == 0)
                {
                    SmallTextRenderer.Draw(canvas, "No update history entries have been recorded.", x + 16, y + 60, MutedColor);
                }
                else
                {
                    int lineY = y + 50;
                    int back = Math.Min(historyScrollBack, Math.Max(0, history.Count - 6));
                    int start = Math.Max(0, history.Count - 6 - back);
                    for (int i = start; i < history.Count && i < start + 6; i++)
                    {
                        Color lineCol = history[i].Contains("ROLLBACK") ? GoldColor : TextColor;
                        SmallTextRenderer.Draw(canvas, history[i], x + 16, lineY, lineCol);
                        lineY += 22;
                    }
                }
            }
        }

        private static void DrawButton(Canvas canvas, string text, int x, int y, int w, int h, Color fill, Color border, Color textColor)
        {
            UiPainter.RoundedPanel(canvas, x, y, w, h, 4, fill, border);
            SmallTextRenderer.DrawCentered(canvas, text, x, y + (h - 10) / 2, w, textColor);
        }
    }
}
