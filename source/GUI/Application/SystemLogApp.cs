using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI.Apps
{
    public sealed class SystemLogApp : SettingsToolWindow
    {
        private const int MaxCachedLines = 64;
        private readonly string[] cachedLines = new string[MaxCachedLines];
        private int lineCount;
        private int scrollOffset;
        private int sourceMode; // 0 auth.log, 1 system.log, 2 sysmon.log
        private long fileBytes;
        private long clearArmedAt;
        private bool accessDenied;

        public SystemLogApp(int x, int y)
            : base("System Logs", "Logs and audit - ZOnderqOS", x, y, 980, 660)
        {
            RefreshData();
        }

        private string CurrentPath
        {
            get
            {
                if (sourceMode == 0)
                    return "/var/log/auth.log";
                if (sourceMode == 1)
                    return global::ZonderqOS.SystemLogger.LogPath;
                return "/sysmon.log";
            }
        }

        private string CurrentName
        {
            get
            {
                if (sourceMode == 0)
                    return "AUTH / SECURITY";
                if (sourceMode == 1)
                    return "SYSTEM / KERNEL";
                return "SYSTEM GUARDIAN";
            }
        }

        protected override IconType HeaderIcon => IconType.File;

        protected override void RenderContent(Canvas canvas)
        {
            DrawRow(canvas, 0, IconType.File,
                "LOG SOURCE", "Click to switch auth / system / guardian", CurrentName, Accent);
            DrawNumericRow(canvas, 1, IconType.File,
                "FILE SIZE", CurrentPath, fileBytes > 0 ? (ulong)fileBytes / 1024UL : 0UL, " KB");

            int x = Window.X + 22;
            int y = RowY(2);
            int width = Window.Width - 44;
            int height = Window.Height - (y - Window.Y) - 58;
            if (height < 80) height = 80;
            UiComponents.DrawDashboardCard(canvas, x, y, width, height,
                "RECENT LOG ENTRIES  |  UP/DOWN SCROLL  |  DELETE CLEAR (TWICE)", Accent);

            if (accessDenied)
            {
                SmallTextRenderer.Draw(canvas, "NO PERMISSION TO READ THIS LOG", x + 12, y + 56, Danger);
                return;
            }

            int visible = System.Math.Max(1, (height - 54) / 14);
            lastVisibleRows = visible;
            int start = scrollOffset;
            if (start < 0) start = 0;
            int maxStart = System.Math.Max(0, lineCount - visible);
            if (start > maxStart) start = maxStart;

            for (int i = 0; i < visible; i++)
            {
                int index = start + i;
                if (index >= lineCount)
                    break;
                SmallTextRenderer.DrawClipped(canvas, cachedLines[index], x + 12, y + 52 + i * 14,
                    System.Math.Max(20, width - 24), Text);
            }

            if (lineCount == 0)
                SmallTextRenderer.Draw(canvas, "NO ENTRIES", x + 12, y + 56, Muted);
        }

        protected override void RefreshData()
        {
            for (int i = 0; i < cachedLines.Length; i++)
                cachedLines[i] = null;
            lineCount = 0;
            scrollOffset = 0;
            fileBytes = 0;
            accessDenied = false;

            try
            {
                if (sourceMode == 0)
                    global::ZonderqOS.SecurityLogger.Flush();
                else if (sourceMode == 1)
                    global::ZonderqOS.SystemLogger.Flush();

                string path = CurrentPath;
                if (!File.Exists(path))
                    return;

                if (!global::ZonderqOS.PermissionManager.CanRead(path, global::ZonderqOS.SecurityContext.CurrentUser))
                {
                    accessDenied = true;
                    return;
                }

                fileBytes = new FileInfo(path).Length;
                string[] ring = new string[MaxCachedLines];
                int totalLines = 0;

                using (var reader = new StreamReader(path))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        ring[totalLines % MaxCachedLines] = line;
                        totalLines++;
                    }
                }

                int keep = System.Math.Min(totalLines, MaxCachedLines);
                int start = totalLines > MaxCachedLines ? totalLines % MaxCachedLines : 0;
                for (int i = 0; i < keep; i++)
                    cachedLines[lineCount++] = ring[(start + i) % MaxCachedLines];

                scrollOffset = System.Math.Max(0, lineCount - 20);
            }
            catch
            {
                lineCount = 0;
                scrollOffset = 0;
                fileBytes = 0;
            }
        }

        protected override void OnClick(int mouseX, int mouseY)
        {
            int row = HitRow(mouseX, mouseY, 2);
            if (row == 0)
            {
                CycleSource(1);
            }
            else if (row == 1)
            {
                RefreshData();
                SetStatus(accessDenied ? "NO LOG ACCESS" : "LOG REFRESHED", accessDenied ? Danger : Good);
            }
        }

        private int lastVisibleRows = 20;

        protected override void OnScroll(int steps)
        {
            int maxStart = System.Math.Max(0, lineCount - lastVisibleRows);
            int start = System.Math.Min(scrollOffset, maxStart);
            scrollOffset = System.Math.Max(0, System.Math.Min(maxStart, start + steps));
        }

        protected override void OnKeyboard(KeyEvent key)
        {
            if (key.Key == ConsoleKeyEx.UpArrow)
            {
                if (scrollOffset > 0)
                    scrollOffset--;
            }
            else if (key.Key == ConsoleKeyEx.DownArrow)
            {
                if (scrollOffset + 1 < lineCount)
                    scrollOffset++;
            }
            else if (key.Key == ConsoleKeyEx.LeftArrow)
            {
                CycleSource(-1);
            }
            else if (key.Key == ConsoleKeyEx.RightArrow)
            {
                CycleSource(1);
            }
            else if (key.Key == ConsoleKeyEx.Delete)
            {
                RequestClear();
            }
        }

        private void CycleSource(int delta)
        {
            sourceMode += delta;
            if (sourceMode < 0)
                sourceMode = 2;
            else if (sourceMode > 2)
                sourceMode = 0;

            clearArmedAt = 0;
            RefreshData();
            SetStatus("LOG SOURCE CHANGED", Accent);
        }

        private void RequestClear()
        {
            if (global::ZonderqOS.SecurityContext.CurrentUser != "root")
            {
                SetStatus("ONLY ROOT CAN CLEAR LOGS", Danger);
                return;
            }

            long now = Stopwatch.GetTimestamp();
            long frequency = Stopwatch.Frequency;
            bool armed = clearArmedAt > 0 && frequency > 0 && now >= clearArmedAt &&
                         now - clearArmedAt <= frequency * 6L;
            if (!armed)
            {
                clearArmedAt = now;
                SetStatus("PRESS DELETE AGAIN WITHIN 6 S TO CLEAR LOG", Warning);
                return;
            }

            clearArmedAt = 0;
            try
            {
                bool cleared;
                if (sourceMode == 1)
                    cleared = global::ZonderqOS.SystemLogger.Clear();
                else
                {
                    File.WriteAllText(CurrentPath, string.Empty);
                    cleared = true;
                }

                global::ZonderqOS.SecurityLogger.LogEvent("WARN",
                    "System log source cleared from Settings GUI: " + CurrentName + ".");
                RefreshData();
                SetStatus(cleared ? "LOG CLEARED" : "LOG CLEARED IN MEMORY ONLY",
                    cleared ? Warning : Danger);
            }
            catch
            {
                SetStatus("FAILED TO CLEAR LOG", Danger);
            }
        }
    }
}
