using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI;
using ZonderqOS.GUI.Icons;
using ZonderqOS.Security;
using ZonderqOS.SystemCore;

namespace ZonderqOS.GUI.Apps
{
    public sealed class SecurityCenterApp : Application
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
        private const int FooterButtonYOffset = 326;
        private const int LogTailMaxBytes = 4096;
        private const int LogTailMaxLines = 12;
        private int activeTab = 0; // 0 = Dashboard, 1 = Integrity, 2 = Firewall, 3 = Audit Logs
        private readonly Action closeCallback;

        // Status
        private string statusMessage = "Ready to monitor security.";

        // Cached data
        private List<FileIntegrityRecord> cachedRecords = new List<FileIntegrityRecord>();
        private List<FirewallRule> cachedRules = new List<FirewallRule>();
        private readonly List<string> cachedLogLines = new List<string>(16);
        private NativeScratchBuffer<byte> logTailBuffer;
        private readonly string[] logTailRing = new string[LogTailMaxLines];

        // Telemetry string caches to eliminate per-frame allocations on idle redraws
        private int cachedIntTotal = -1;
        private int cachedIntPassed = -1;
        private int cachedIntAnomalies = -1;
        private string cachedDashAnomaliesText = string.Empty;
        private string cachedDashSafeText = string.Empty;
        private string cachedIntCardStatus = string.Empty;

        private FirewallMode cachedFwMode = (FirewallMode)(-1);
        private ulong cachedFwAllowed = ulong.MaxValue;
        private ulong cachedFwBlocked = ulong.MaxValue;
        private int cachedFwLastPort = int.MinValue;
        private string cachedFwLastProto = null;
        private string cachedFwCardStatus = string.Empty;
        private string cachedFwLastBlockText = string.Empty;
        private string cachedFwCountsText = string.Empty;

        private string cachedStatusSource;
        private string cachedStatusLine = "Status: Ready to monitor security.";
        private string cachedLastLogSource;
        private string cachedLastLogShort = "No log entries";

        public SecurityCenterApp(int x, int y, Action onClose) : base("Security Center")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 620, 440, "Security Center - System Protection");
            Window.CloseAction = Close;

            IntegrityGuard.Initialize();
            FirewallManager.Initialize();
            RefreshAllData();
        }

        public override void Close()
        {
            logTailBuffer.Dispose();
            cachedRecords.Clear();
            cachedRules.Clear();
            cachedLogLines.Clear();
            Array.Clear(logTailRing, 0, logTailRing.Length);
            base.Close();
            closeCallback?.Invoke();
        }

        private void RefreshAllData()
        {
            cachedRecords = IntegrityGuard.GetRecords();
            cachedRules = FirewallManager.GetRules();
            RefreshLogs();
        }

        private void RefreshLogs()
        {
            cachedLogLines.Clear();
            SecurityLogger.Flush();
            const string logPath = "/var/log/auth.log";
            if (!PermissionManager.CanRead(logPath, SecurityContext.CurrentUser))
            {
                cachedLogLines.Add("Access denied: permission required to read the audit log.");
                return;
            }
            if (!File.Exists(logPath))
                return;

            try
            {
                if (!logTailBuffer.IsAllocated)
                    logTailBuffer.Allocate(LogTailMaxBytes);
                Span<byte> bufSpan = logTailBuffer.AsSpan();
                int totalRead = 0;
                long offset = 0;
                using (FileStream fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long length = fs.Length;
                    if (length <= 0)
                        return;

                    offset = length > LogTailMaxBytes ? length - LogTailMaxBytes : 0;
                    if (offset > 0)
                        fs.Seek(offset, SeekOrigin.Begin);

                    while (totalRead < LogTailMaxBytes)
                    {
                        int read = fs.Read(bufSpan.Slice(totalRead, LogTailMaxBytes - totalRead));
                        if (read <= 0)
                            break;
                        totalRead += read;
                    }
                }

                if (totalRead <= 0)
                    return;

                string tailText = Encoding.UTF8.GetString(bufSpan.Slice(0, totalRead));
                int pos = 0;
                if (offset > 0)
                {
                    int firstNewline = tailText.IndexOf('\n');
                    if (firstNewline >= 0)
                        pos = firstNewline + 1;
                }

                int ringWrite = 0;
                int ringCount = 0;
                int len = tailText.Length;
                while (pos < len)
                {
                    int nextNewline = tailText.IndexOf('\n', pos);
                    int end = nextNewline >= 0 ? nextNewline : len;
                    int trimStart = pos;
                    while (trimStart < end && char.IsWhiteSpace(tailText[trimStart]))
                        trimStart++;
                    int trimEnd = end;
                    while (trimEnd > trimStart && char.IsWhiteSpace(tailText[trimEnd - 1]))
                        trimEnd--;

                    if (trimEnd > trimStart)
                    {
                        logTailRing[ringWrite] = tailText.Substring(trimStart, trimEnd - trimStart);
                        ringWrite = (ringWrite + 1) % LogTailMaxLines;
                        if (ringCount < LogTailMaxLines)
                            ringCount++;
                    }

                    if (nextNewline < 0)
                        break;
                    pos = nextNewline + 1;
                }

                int ringStart = ringCount == LogTailMaxLines ? ringWrite : 0;
                for (int i = 0; i < ringCount; i++)
                {
                    cachedLogLines.Add(logTailRing[(ringStart + i) % LogTailMaxLines]);
                }
            }
            catch { }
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

                // Tab selection (4 tabs)
                int tabY = wy + 8;
                int tabW = 142;
                int tabH = 26;
                int tabGap = 6;

                for (int t = 0; t < 4; t++)
                {
                    int tx = wx + 12 + t * (tabW + tabGap);
                    if (Hit(mouseX, mouseY, tx, tabY, tabW, tabH))
                    {
                        activeTab = t;
                        RefreshAllData();
                        return;
                    }
                }

                // Tab 0 Dashboard actions
                if (activeTab == 0)
                {
                    int btnY = wy + FooterButtonYOffset;
                    // [ Szybki Skan ]
                    if (Hit(mouseX, mouseY, wx + 16, btnY, 170, 30))
                    {
                        IntegrityGuard.ScanAll();
                        IntegrityGuard.GetReportSummary(out _, out _, out int mod, out int mis, out int perm);
                        int issues = mod + mis + perm;
                        RefreshAllData();
                        statusMessage = issues == 0
                            ? "System files scanned: no anomalies."
                            : "System files scanned: detected " + issues + " anomalies!";
                        return;
                    }
                    // [ Przełącz Zaporę ]
                    if (Hit(mouseX, mouseY, wx + 196, btnY, 170, 30))
                    {
                        if (!RequireRootSession("change firewall mode"))
                            return;
                        FirewallMode next = FirewallManager.Mode == FirewallMode.Enabled ? FirewallMode.Strict : (FirewallManager.Mode == FirewallMode.Strict ? FirewallMode.Disabled : FirewallMode.Enabled);
                        FirewallManager.SetMode(next);
                        RefreshAllData();
                        statusMessage = "Firewall mode changed to: " + ModeLabel(next);
                        return;
                    }
                    // [ Refresh Logi ]
                    if (Hit(mouseX, mouseY, wx + 376, btnY, 150, 30))
                    {
                        RefreshAllData();
                        statusMessage = "Security telemetry refreshed.";
                        return;
                    }
                }
                // Tab 1 Integrity actions
                else if (activeTab == 1)
                {
                    int btnY = wy + FooterButtonYOffset;
                    // [ Skanuj Teraz ]
                    if (Hit(mouseX, mouseY, wx + 16, btnY, 170, 30))
                    {
                        IntegrityGuard.ScanAll();
                        RefreshAllData();
                        statusMessage = "Integrity scan completed.";
                        return;
                    }
                    // [ Zaktualizuj Bazę (Re-baseline) ]
                    if (Hit(mouseX, mouseY, wx + 196, btnY, 210, 30))
                    {
                        if (!RequireRootSession("update SHA-256 hash database"))
                            return;
                        IntegrityGuard.UpdateBaseline();
                        RefreshAllData();
                        statusMessage = "SHA-256 hash database updated.";
                        return;
                    }
                }
                // Tab 2 Firewall actions
                else if (activeTab == 2)
                {
                    // Align with RenderFirewallTab: tabY(wy+8)+tabH(26)+12 = cy(wy+46), mY = cy+24 = wy+70
                    int modeY = wy + 70;
                    if (Hit(mouseX, mouseY, wx + 26, modeY, 130, 24))
                    {
                        if (!RequireRootSession("enable firewall"))
                            return;
                        FirewallManager.SetMode(FirewallMode.Enabled);
                        RefreshAllData();
                        statusMessage = "Firewall mode set to: STANDARD.";
                        return;
                    }
                    if (Hit(mouseX, mouseY, wx + 162, modeY, 130, 24))
                    {
                        if (!RequireRootSession("strict firewall mode"))
                            return;
                        FirewallManager.SetMode(FirewallMode.Strict);
                        RefreshAllData();
                        statusMessage = "Firewall mode set to: STRICT (STEALTH).";
                        return;
                    }
                    if (Hit(mouseX, mouseY, wx + 298, modeY, 130, 24))
                    {
                        if (!RequireRootSession("disable firewall"))
                            return;
                        FirewallManager.SetMode(FirewallMode.Disabled);
                        RefreshAllData();
                        statusMessage = "WARNING: Firewall has been disabled.";
                        return;
                    }

                    // Reset rules
                    int btnY = wy + FooterButtonYOffset;
                    if (Hit(mouseX, mouseY, wx + 16, btnY, 200, 30))
                    {
                        if (!RequireRootSession("reset firewall rules"))
                            return;
                        FirewallManager.ResetDefaultRules();
                        RefreshAllData();
                        statusMessage = "Default firewall rules restored.";
                        return;
                    }
                }
                // Tab 3 Log actions
                else if (activeTab == 3)
                {
                    int btnY = wy + FooterButtonYOffset;
                    if (Hit(mouseX, mouseY, wx + 16, btnY, 150, 30))
                    {
                        RefreshLogs();
                        statusMessage = "Audit log refreshed.";
                        return;
                    }
                }
            }
        }

        private static bool Hit(int mx, int my, int x, int y, int w, int h)
        {
            return mx >= x && mx < x + w && my >= y && my < y + h;
        }

        public override void Render(Canvas canvas)
        {
            if (!Window.Visible || Window.IsMinimized)
                return;

            base.Render(canvas);

            int wx = Window.X;
            int wy = Window.Y + HeaderHeight;
            int ww = Window.Width;
            int wh = Window.Height - HeaderHeight;

            canvas.DrawFilledRectangle(Surface, wx, wy, ww, wh);

            // Tab bar
            int tabY = wy + 8;
            int tabW = 142;
            int tabH = 26;
            int tabGap = 6;

            DrawTab(canvas, "Protection", wx + 12, tabY, tabW, tabH, activeTab == 0);
            DrawTab(canvas, "Integrity", wx + 12 + (tabW + tabGap), tabY, tabW, tabH, activeTab == 1);
            DrawTab(canvas, "Firewall", wx + 12 + (tabW + tabGap) * 2, tabY, tabW, tabH, activeTab == 2);
            DrawTab(canvas, "Audit Log", wx + 12 + (tabW + tabGap) * 3, tabY, tabW, tabH, activeTab == 3);

            canvas.DrawLine(Border, wx + 10, tabY + tabH + 6, wx + ww - 10, tabY + tabH + 6);

            int cy = tabY + tabH + 12;

            if (activeTab == 0) RenderDashboardTab(canvas, wx, cy, ww);
            else if (activeTab == 1) RenderIntegrityTab(canvas, wx, cy, ww);
            else if (activeTab == 2) RenderFirewallTab(canvas, wx, cy, ww);
            else RenderLogsTab(canvas, wx, cy, ww);
        }

        private void DrawTab(Canvas canvas, string title, int x, int y, int w, int h, bool selected)
        {
            UiControls.DrawTabPill(canvas, x, y, w, h, title, selected, false);
        }

        // =========================================================================
        // TAB 0: DASHBOARD OVERVIEW
        // =========================================================================
        private void EnsureIntegrityCache(int total, int passed, int anomalies)
        {
            if (total == cachedIntTotal && passed == cachedIntPassed && anomalies == cachedIntAnomalies)
                return;

            cachedIntTotal = total;
            cachedIntPassed = passed;
            cachedIntAnomalies = anomalies;
            cachedDashAnomaliesText = "Detected " + anomalies + " system file issues. Check the Integrity tab.";
            cachedDashSafeText = "All " + total + " monitored /etc files are authentic. The firewall is active.";
            cachedIntCardStatus = anomalies == 0
                ? "OK: " + passed + "/" + total + " files verified (SHA-256)"
                : "ALERT: " + anomalies + " anomalies detected!";
        }

        private void EnsureFirewallCache()
        {
            FirewallMode mode = FirewallManager.Mode;
            ulong allowed = FirewallManager.AllowedPacketsCount;
            ulong blocked = FirewallManager.BlockedPacketsCount;
            int lastPort = FirewallManager.LastBlockedPort;
            string lastProto = FirewallManager.LastBlockedProtocol ?? "NONE";

            if (mode == cachedFwMode && allowed == cachedFwAllowed &&
                blocked == cachedFwBlocked && lastPort == cachedFwLastPort &&
                string.Equals(lastProto, cachedFwLastProto, StringComparison.Ordinal))
                return;

            cachedFwMode = mode;
            cachedFwAllowed = allowed;
            cachedFwBlocked = blocked;
            cachedFwLastPort = lastPort;
            cachedFwLastProto = lastProto;

            cachedFwCardStatus = "Mode: " + ModeLabel(mode) + " (Block: " + blocked + ")";
            cachedFwLastBlockText = "Last blocked: " + lastPort + " (" + lastProto + ")";
            cachedFwCountsText = "Allowed: " + allowed + " | Blocked: " + blocked;
        }

        private string GetStatusLine()
        {
            if (!object.ReferenceEquals(statusMessage, cachedStatusSource))
            {
                cachedStatusSource = statusMessage;
                cachedStatusLine = "Status: " + (statusMessage ?? string.Empty);
            }
            return cachedStatusLine;
        }

        private string GetLastLogShort()
        {
            string raw = cachedLogLines.Count > 0 ? cachedLogLines[cachedLogLines.Count - 1] : null;
            if (!object.ReferenceEquals(raw, cachedLastLogSource))
            {
                cachedLastLogSource = raw;
                if (string.IsNullOrEmpty(raw))
                    cachedLastLogShort = "No log entries";
                else
                    cachedLastLogShort = raw.Length > 36 ? raw.Substring(0, 36) + "..." : raw;
            }
            return cachedLastLogShort;
        }

        private static string ModeLabel(FirewallMode mode)
        {
            switch (mode)
            {
                case FirewallMode.Enabled: return "ENABLED";
                case FirewallMode.Strict: return "STRICT";
                default: return "DISABLED";
            }
        }

        private static string ProtocolLabel(RuleProtocol proto)
        {
            switch (proto)
            {
                case RuleProtocol.TCP: return "TCP";
                case RuleProtocol.UDP: return "UDP";
                case RuleProtocol.ICMP: return "ICMP";
                default: return "ANY";
            }
        }

        private static string DirectionLabel(RuleDirection dir)
        {
            switch (dir)
            {
                case RuleDirection.Inbound: return "Inbound";
                case RuleDirection.Outbound: return "Outbound";
                default: return "Both";
            }
        }

        private static string ActionLabel(RuleAction act)
        {
            switch (act)
            {
                case RuleAction.Allow: return "ALLOW";
                case RuleAction.Drop: return "DROP";
                default: return "REJECT";
            }
        }

        private void RenderDashboardTab(Canvas canvas, int wx, int cy, int ww)
        {
            IntegrityGuard.GetReportSummary(out int total, out int passed, out int modified, out int missing, out int permIssues);
            int anomalies = modified + missing + permIssues;
            bool isIntegrityClean = (anomalies == 0);
            bool isFirewallActive = (FirewallManager.Mode != FirewallMode.Disabled);
            EnsureIntegrityCache(total, passed, anomalies);
            EnsureFirewallCache();

            // Big Shield Hero Card
            int heroW = ww - 32;
            int heroH = 100;
            Color heroBorder = (!isIntegrityClean) ? RedColor : (!isFirewallActive ? GoldColor : GreenColor);
            UiPainter.RoundedPanel(canvas, wx + 16, cy + 2, heroW, heroH, UiMetrics.TileRadius, Panel, heroBorder);
            canvas.DrawFilledRectangle(heroBorder, wx + 26, cy + 3, Math.Max(8, heroW - 20), 2);

            // Shield icon/badge
            int badgeX = wx + 32;
            int badgeY = cy + 20;
            DrawShieldEmblem(canvas, badgeX, badgeY, heroBorder);

            int textX = badgeX + 56;
            int textMaxW = Math.Max(60, heroW - 86);
            if (!isIntegrityClean)
            {
                ModernFontAtlas.DrawTextClipped(canvas, "THREAT OR INTEGRITY VIOLATION DETECTED!", textX, cy + 16, textMaxW, ModernFontSize.Body, RedColor, Panel);
                ModernFontAtlas.DrawTextClipped(canvas, cachedDashAnomaliesText, textX, cy + 40, textMaxW, ModernFontSize.Small, TextColor, Panel);
                ModernFontAtlas.DrawTextClipped(canvas, "Inspect SHA-256 checksums and file permissions immediately.", textX, cy + 60, textMaxW, ModernFontSize.Small, MutedColor, Panel);
            }
            else if (!isFirewallActive)
            {
                ModernFontAtlas.DrawTextClipped(canvas, "FIREWALL IS DISABLED - TRAFFIC IS UNFILTERED", textX, cy + 16, textMaxW, ModernFontSize.Body, GoldColor, Panel);
                ModernFontAtlas.DrawTextClipped(canvas, "System files match baseline, but network filtering is off.", textX, cy + 40, textMaxW, ModernFontSize.Small, TextColor, Panel);
                ModernFontAtlas.DrawTextClipped(canvas, "Enable the firewall below or in the Firewall tab.", textX, cy + 60, textMaxW, ModernFontSize.Small, MutedColor, Panel);
            }
            else
            {
                ModernFontAtlas.DrawTextClipped(canvas, "SYSTEM IS SECURE AND FULLY PROTECTED", textX, cy + 16, textMaxW, ModernFontSize.Body, GreenColor, Panel);
                ModernFontAtlas.DrawTextClipped(canvas, cachedDashSafeText, textX, cy + 40, textMaxW, ModernFontSize.Small, TextColor, Panel);
                ModernFontAtlas.DrawTextClipped(canvas, "Brute-force protection: PBKDF2-HMAC-SHA256 & AuthenticationGuard.", textX, cy + 60, textMaxW, ModernFontSize.Small, MutedColor, Panel);
            }

            // 4 Telemetry Status Cards
            int cardY = cy + heroH + 14;
            int cardW = (heroW - 18) / 2;
            int cardH = 75;

            // Card 1: Integrity
            UiComponents.DrawDashboardCard(canvas, wx + 16, cardY, cardW, cardH, "ANTI-TAMPER & INTEGRITY", isIntegrityClean ? GreenColor : RedColor);
            ModernFontAtlas.DrawTextClipped(canvas, cachedIntCardStatus, wx + 26, cardY + 32, cardW - 20, ModernFontSize.Small, isIntegrityClean ? GreenColor : RedColor, Panel);
            ModernFontAtlas.DrawTextClipped(canvas, "Database: /etc/integrity.db", wx + 26, cardY + 52, cardW - 20, ModernFontSize.Small, MutedColor, Panel);

            // Card 2: Firewall
            int col2X = wx + 16 + cardW + 18;
            UiComponents.DrawDashboardCard(canvas, col2X, cardY, cardW, cardH, "PACKET FIREWALL", isFirewallActive ? AccentColor : GoldColor);
            ModernFontAtlas.DrawTextClipped(canvas, cachedFwCardStatus, col2X + 10, cardY + 32, cardW - 20, ModernFontSize.Small, isFirewallActive ? GreenColor : GoldColor, Panel);
            ModernFontAtlas.DrawTextClipped(canvas, cachedFwLastBlockText, col2X + 10, cardY + 52, cardW - 20, ModernFontSize.Small, MutedColor, Panel);

            // Card 3: Auth Security
            int row2Y = cardY + cardH + 10;
            UiComponents.DrawDashboardCard(canvas, wx + 16, row2Y, cardW, cardH, "ACCOUNT & LOGIN PROTECTION", GreenColor);
            ModernFontAtlas.DrawTextClipped(canvas, "OK: AuthenticationGuard throttling active", wx + 26, row2Y + 32, cardW - 20, ModernFontSize.Small, TextColor, Panel);
            ModernFontAtlas.DrawTextClipped(canvas, "Policy: min 8 chars, digit and letter", wx + 26, row2Y + 52, cardW - 20, ModernFontSize.Small, MutedColor, Panel);

            // Card 4: Audit Logs
            UiComponents.DrawDashboardCard(canvas, col2X, row2Y, cardW, cardH, "EVENT LOG (AUDIT)", AccentColor);
            ModernFontAtlas.DrawTextClipped(canvas, GetLastLogShort(), col2X + 10, row2Y + 32, cardW - 20, ModernFontSize.Small, TextColor, Panel);
            ModernFontAtlas.DrawTextClipped(canvas, "File: /var/log/auth.log", col2X + 10, row2Y + 52, cardW - 20, ModernFontSize.Small, MutedColor, Panel);

            // Bottom Action Buttons
            int btnY = cy + 280;
            UiControls.DrawButton(canvas, wx + 16, btnY, 170, 30, "Quick Scan", true, false, false, false);
            UiControls.DrawButton(canvas, wx + 196, btnY, 170, 30, "Toggle Firewall", !isFirewallActive, false, false, false);
            UiControls.DrawButton(canvas, wx + 376, btnY, 150, 30, "Refresh Data", false, false, false, false);

            // Status message
            ModernFontAtlas.DrawTextClipped(canvas, GetStatusLine(), wx + 20, btnY + 39, ww - 40, ModernFontSize.Small, MutedColor, Surface);
        }

        private void DrawShieldEmblem(Canvas canvas, int x, int y, Color color)
        {
            // Simple robust 32x40 pixel shield
            for (int r = 0; r < 24; r++)
            {
                canvas.DrawFilledRectangle(color, x + 4, y + r, 28, 1);
            }
            for (int r = 0; r < 14; r++)
            {
                int inset = r;
                int w = Math.Max(2, 28 - inset * 2);
                canvas.DrawFilledRectangle(color, x + 4 + inset, y + 24 + r, w, 1);
            }
            // Inner checkmark in surface color
            canvas.DrawLine(Surface, x + 10, y + 18, x + 16, y + 26);
            canvas.DrawLine(Surface, x + 16, y + 26, x + 26, y + 12);
        }

        // =========================================================================
        // TAB 1: INTEGRITY SCANNER
        // =========================================================================
        private void RenderIntegrityTab(Canvas canvas, int wx, int cy, int ww)
        {
            int panelW = ww - 32;
            int panelH = 265;
            UiPainter.RoundedPanel(canvas, wx + 16, cy + 2, panelW, panelH, 6, Panel, Border);

            SmallTextRenderer.Draw(canvas, "SYSTEM FILE INTEGRITY AND TAMPER-PROTECTION DATABASE (/etc/integrity.db):", wx + 26, cy + 12, GoldColor);

            int startY = cy + 34;
            // Table Header
            SmallTextRenderer.Draw(canvas, "FILE PATH", wx + 26, startY, MutedColor);
            SmallTextRenderer.Draw(canvas, "CHMOD", wx + 210, startY, MutedColor);
            SmallTextRenderer.Draw(canvas, "STATUS", wx + 270, startY, MutedColor);
            SmallTextRenderer.Draw(canvas, "SHA-256 CHECKSUM (PREFIX)", wx + 380, startY, MutedColor);

            canvas.DrawLine(Border, wx + 20, startY + 14, wx + panelW + 10, startY + 14);

            int rowY = startY + 20;
            int rowH = 24;

            for (int i = 0; i < cachedRecords.Count && i < 8; i++)
            {
                FileIntegrityRecord r = cachedRecords[i];
                SmallTextRenderer.Draw(canvas, r.Path, wx + 26, rowY + 4, TextColor);
                SmallTextRenderer.DrawInt(canvas, r.CurrentPerms, wx + 210, rowY + 4, TextColor);

                string st = "MATCH";
                Color stCol = GreenColor;
                if (r.Status == IntegrityStatus.Modified) { st = "MODIFIED"; stCol = RedColor; }
                else if (r.Status == IntegrityStatus.Missing) { st = "MISSING"; stCol = RedColor; }
                else if (r.Status == IntegrityStatus.PermissionMismatch) { st = "CHMOD ERR"; stCol = GoldColor; }

                UiComponents.DrawStatusBadge(canvas, wx + 266, rowY + 1, 98, 19, st, stCol);

                if (!string.IsNullOrEmpty(r.CurrentHash) && r.CurrentHash.Length >= 16)
                {
                    SmallTextRenderer.DrawRange(canvas, r.CurrentHash, 0, 16, wx + 380, rowY + 4, MutedColor);
                    SmallTextRenderer.Draw(canvas, "...", wx + 380 + 96, rowY + 4, MutedColor);
                }
                else
                {
                    SmallTextRenderer.Draw(canvas, "---", wx + 380, rowY + 4, MutedColor);
                }

                canvas.DrawLine(Border, wx + 20, rowY + rowH - 2, wx + panelW + 10, rowY + rowH - 2);
                rowY += rowH;
            }

            // Buttons
            int btnY = cy + 280;
            UiControls.DrawButton(canvas, wx + 16, btnY, 170, 30, "Scan All", true, false, false, false);
            UiControls.DrawButton(canvas, wx + 196, btnY, 210, 30, "Update Baseline", false, false, false, false);

            ModernFontAtlas.DrawTextClipped(canvas, GetStatusLine(), wx + 20, btnY + 39, ww - 40, ModernFontSize.Small, MutedColor, Surface);
        }

        // =========================================================================
        // TAB 2: FIREWALL CONTROLS & RULES
        // =========================================================================
        private void RenderFirewallTab(Canvas canvas, int wx, int cy, int ww)
        {
            // Mode selector card
            int cardW = ww - 32;
            UiPainter.RoundedPanel(canvas, wx + 16, cy + 2, cardW, 55, 6, Panel, Border);

            SmallTextRenderer.Draw(canvas, "FIREWALL PROTECTION MODE:", wx + 26, cy + 10, GoldColor);
            int mY = cy + 24;

            DrawModeBtn(canvas, "STANDARD", wx + 26, mY, 130, 24, FirewallManager.Mode == FirewallMode.Enabled);
            DrawModeBtn(canvas, "STRICT (STEALTH)", wx + 162, mY, 130, 24, FirewallManager.Mode == FirewallMode.Strict);
            DrawModeBtn(canvas, "DISABLED", wx + 298, mY, 130, 24, FirewallManager.Mode == FirewallMode.Disabled);

            EnsureFirewallCache();
            SmallTextRenderer.Draw(canvas, cachedFwCountsText, wx + 440, mY + 6, TextColor);

            // Rules table
            int tableY = cy + 65;
            int tableH = 205;
            UiPainter.RoundedPanel(canvas, wx + 16, tableY, cardW, tableH, 6, Panel, Border);

            SmallTextRenderer.Draw(canvas, "PACKET FILTERING RULES:", wx + 26, tableY + 10, AccentColor);

            int startY = tableY + 28;
            SmallTextRenderer.Draw(canvas, "PORT", wx + 26, startY, MutedColor);
            SmallTextRenderer.Draw(canvas, "PROTO", wx + 85, startY, MutedColor);
            SmallTextRenderer.Draw(canvas, "DIRECTION", wx + 145, startY, MutedColor);
            SmallTextRenderer.Draw(canvas, "ACTION", wx + 230, startY, MutedColor);
            SmallTextRenderer.Draw(canvas, "RULE DESCRIPTION", wx + 300, startY, MutedColor);

            canvas.DrawLine(Border, wx + 20, startY + 14, wx + cardW + 10, startY + 14);

            int rowY = startY + 18;
            int rowH = 20;

            for (int i = 0; i < cachedRules.Count && i < 7; i++)
            {
                FirewallRule r = cachedRules[i];
                if (r.Port == 0)
                    SmallTextRenderer.Draw(canvas, "ANY", wx + 26, rowY + 2, TextColor);
                else
                    SmallTextRenderer.DrawInt(canvas, r.Port, wx + 26, rowY + 2, TextColor);

                SmallTextRenderer.Draw(canvas, ProtocolLabel(r.Protocol), wx + 85, rowY + 2, TextColor);
                SmallTextRenderer.Draw(canvas, DirectionLabel(r.Direction), wx + 145, rowY + 2, TextColor);

                Color actColor = r.Action == RuleAction.Allow ? GreenColor : RedColor;
                SmallTextRenderer.Draw(canvas, ActionLabel(r.Action), wx + 230, rowY + 2, actColor);

                string desc = r.Description ?? string.Empty;
                if (desc.Length > 36)
                {
                    SmallTextRenderer.DrawRange(canvas, desc, 0, 36, wx + 300, rowY + 2, MutedColor);
                    SmallTextRenderer.Draw(canvas, "...", wx + 300 + 216, rowY + 2, MutedColor);
                }
                else
                {
                    SmallTextRenderer.Draw(canvas, desc, wx + 300, rowY + 2, MutedColor);
                }

                rowY += rowH;
            }

            // Buttons
            int btnY = cy + 280;
            UiControls.DrawButton(canvas, wx + 16, btnY, 200, 30, "Restore Defaults", false, false, false, false);
            ModernFontAtlas.DrawTextClipped(canvas, GetStatusLine(), wx + 20, btnY + 39, ww - 40, ModernFontSize.Small, MutedColor, Surface);
        }

        private void DrawModeBtn(Canvas canvas, string text, int x, int y, int w, int h, bool active)
        {
            UiControls.DrawButton(canvas, x, y, w, h, text, active, false, false, false);
        }

        // =========================================================================
        // TAB 3: AUDIT LOGS
        // =========================================================================
        private void RenderLogsTab(Canvas canvas, int wx, int cy, int ww)
        {
            int panelW = ww - 32;
            int panelH = 265;
            UiPainter.RoundedPanel(canvas, wx + 16, cy + 2, panelW, panelH, 6, Panel, Border);

            SmallTextRenderer.Draw(canvas, "SECURITY EVENT LOG (/var/log/auth.log):", wx + 26, cy + 12, GoldColor);

            int startY = cy + 34;
            int lineH = 18;

            if (cachedLogLines.Count == 0)
            {
                SmallTextRenderer.Draw(canvas, "No entries have been recorded in the authentication log.", wx + 26, startY + 20, MutedColor);
            }
            else
            {
                for (int i = 0; i < cachedLogLines.Count && i < 11; i++)
                {
                    string line = cachedLogLines[i];
                    Color lineCol = TextColor;
                    if (line.Contains("[CRITICAL]") || line.Contains("[ERROR]")) lineCol = RedColor;
                    else if (line.Contains("[WARN]")) lineCol = GoldColor;
                    else if (line.Contains("[INFO]")) lineCol = AccentColor;

                    SmallTextRenderer.Draw(canvas, line, wx + 26, startY + i * lineH, lineCol);
                }
            }

            int btnY = cy + 280;
            UiControls.DrawButton(canvas, wx + 16, btnY, 150, 30, "Refresh Logs", true, false, false, false);
            ModernFontAtlas.DrawTextClipped(canvas, GetStatusLine(), wx + 20, btnY + 39, ww - 40, ModernFontSize.Small, MutedColor, Surface);
        }

        private static bool IsRootSession() =>
            SecurityContext.IsAuthenticated
            && SecurityContext.CurrentUid == 0
            && string.Equals(SecurityContext.CurrentUser, "root", StringComparison.Ordinal);

        private bool RequireRootSession(string action)
        {
            if (IsRootSession())
                return true;

            SecurityLogger.LogEvent("WARN", "Unauthorized SecurityCenter action '" + action + "' by " + (SecurityContext.CurrentUser ?? "?"));
            statusMessage = "Access denied: root session required (" + action + ").";
            return false;
        }

        private void DrawButton(Canvas canvas, string text, int x, int y, int w, int h, Color color)
        {
            UiPainter.RoundedPanel(canvas, x, y, w, h, 4, color, Border);
            SmallTextRenderer.DrawCentered(canvas, text, x, y + (h / 2) - 4, w, TextColor);
        }
    }
}
