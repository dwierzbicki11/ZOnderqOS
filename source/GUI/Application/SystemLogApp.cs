using System;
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
        private const int RowHeight = 17;
        private const int QueryLimit = 64;
        private readonly SystemLogEntry[] events = new SystemLogEntry[SystemLogger.Capacity];
        private readonly int[] matches = new int[SystemLogger.Capacity];
        private int eventCount, matchCount, eventScroll, selected, warnings, errors;
        private int category = -1, minimum = -1;
        private long revision = -1;
        private long nextRefresh;
        private string query = string.Empty;
        private string details = string.Empty;
        private long detailSequence;
        private uint detailRepetitions;
        private bool detailHasRaw;
        private readonly string[] detailLines = new string[12];
        private bool searchActive;
        private readonly string[] cachedLines = new string[MaxCachedLines];
        private int lineCount;
        private int scrollOffset;
        private int sourceMode; // RAM events, auth.log, system.log, sysmon.log
        private long fileBytes;
        private long clearArmedAt;
        private bool accessDenied;

        public SystemLogApp(int x, int y)
            : base("Event Viewer", "Event Viewer - ZonderqOS", x, y, 850, 600)
        {
            RefreshData();
            SetStatus("F2 Category   F3 Level   F4 Export   F6 Source", Accent);
        }

        private string CurrentPath
        {
            get
            {
                if (sourceMode == 1)
                    return "/var/log/auth.log";
                if (sourceMode == 2)
                    return global::ZonderqOS.SystemLogger.LogPath;
                return "/sysmon.log";
            }
        }

        private string CurrentName
        {
            get
            {
                if (sourceMode == 0)
                    return "Live events";
                if (sourceMode == 1)
                    return "AUTH / SECURITY";
                if (sourceMode == 2)
                    return "SYSTEM / KERNEL";
                return "SYSTEM GUARDIAN";
            }
        }

        protected override IconType HeaderIcon => IconType.File;
        private static bool CanReadDetails => SecurityContext.IsAuthenticated && SecurityContext.CurrentUid == 0;
        private int EventX => Window.X + 22;
        private int EventY => RowY(0);
        private int EventWidth => Window.Width - 44;
        private int ListTop => EventY + 92;
        private int DetailsTop => Math.Max(ListTop + RowHeight, Window.Y + Window.Height - 186);
        private int VisibleEvents => Math.Max(1, (DetailsTop - ListTop - 4) / RowHeight);

        public override bool NeedsContinuousRedraw => sourceMode == 0 &&
            revision != SystemLogger.Revision && Stopwatch.GetTimestamp() >= nextRefresh;

        protected override void RenderContent(Canvas canvas)
        {
            if (sourceMode == 0)
            {
                RenderEvents(canvas);
                return;
            }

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

        private void RenderEvents(Canvas canvas)
        {
            long now = Stopwatch.GetTimestamp();
            if (revision != SystemLogger.Revision && now >= nextRefresh)
            {
                RefreshEvents();
                nextRefresh = now + Math.Max(1, Stopwatch.Frequency / 4);
            }

            int x = EventX, y = EventY, width = EventWidth;
            int button = Math.Max(1, (width - 18) / 4);
            DrawEventButton(canvas, 0, button, CurrentName);
            DrawEventButton(canvas, 1, button, category < 0 ? "All categories" : SystemLogger.CategoryName((SystemEventCategory)category));
            DrawEventButton(canvas, 2, button, minimum < 0 ? "All levels" : SystemLogger.LevelName((SystemLogLevel)minimum));
            DrawEventButton(canvas, 3, button, "Export");

            canvas.DrawFilledRectangle(searchActive ? PanelHover : Panel, x, y + 34, width, 26);
            SmallTextRenderer.DrawClipped(canvas, "Search", x + 7, y + 41, 47, Accent);
            SmallTextRenderer.DrawClipped(canvas, query, x + 58, y + 41, width - 65, Text);
            SmallTextRenderer.DrawUIntWithSuffix(canvas, (ulong)warnings, " warnings", x + 2, y + 68, Warning);
            SmallTextRenderer.DrawUIntWithSuffix(canvas, (ulong)errors, " errors", x + 100, y + 68, Danger);
            SmallTextRenderer.DrawUIntWithSuffix(canvas, (ulong)matchCount, " matches", x + 188, y + 68, Muted);

            for (int row = 0; row < VisibleEvents && row + eventScroll < matchCount; row++)
            {
                int index = row + eventScroll;
                SystemLogEntry entry = events[matches[index]];
                int rowY = ListTop + row * RowHeight;
                if (index == selected)
                    canvas.DrawFilledRectangle(PanelHover, x, rowY - 2, width, RowHeight);

                Color color = entry.Level >= SystemLogLevel.Error ? Danger :
                    entry.Level == SystemLogLevel.Warning ? Warning : Text;
                SmallTextRenderer.DrawUInt(canvas, (ulong)entry.Sequence, x + 5, rowY, color);
                SmallTextRenderer.DrawClipped(canvas, SystemLogger.LevelName(entry.Level), x + 62, rowY, 53, color);
                SmallTextRenderer.DrawClipped(canvas, SystemLogger.CategoryName(entry.Category), x + 120, rowY, 77, Muted);
                SmallTextRenderer.DrawClipped(canvas, CanReadDetails ? entry.Message : SystemLogger.CodeName(entry.Code),
                    x + 202, rowY, width - 208, Text);
            }

            if (matchCount == 0)
                SmallTextRenderer.DrawClipped(canvas, "No matching events", x + 5, ListTop, width - 10, Muted);

            int detailY = DetailsTop;
            int detailHeight = Window.Y + Window.Height - 43 - detailY;
            if (detailHeight <= 0)
                return;
            canvas.DrawFilledRectangle(Panel, x, detailY, width, detailHeight);
            SmallTextRenderer.DrawClipped(canvas, details, x + 7, detailY + 8, width - 14, Accent);
            if (!CanReadDetails)
                return;
            int availableLines = Math.Min(detailLines.Length, Math.Max(0, (detailHeight - 26) / 13));
            for (int i = 0; i < availableLines && detailLines[i] != null; i++)
                SmallTextRenderer.DrawClipped(canvas, detailLines[i], x + 7, detailY + 24 + i * 13, width - 14, Text);
        }

        private void DrawEventButton(Canvas canvas, int index, int width, string label)
        {
            int x = EventX + index * (width + 6);
            bool hover = Hit(LastMouseX, LastMouseY, x, EventY, width, 26);
            UiControls.DrawButton(canvas, x, EventY, width, 26, label, true, hover, false, false);
        }

        private void RefreshEvents()
        {
            long selectedId = matchCount > 0 ? events[matches[selected]].Sequence : 0;
            eventCount = SystemLogger.CopyRecent(events, out revision);
            warnings = errors = 0;
            for (int i = 0; i < eventCount; i++)
            {
                if (events[i].Level == SystemLogLevel.Warning)
                    warnings++;
                else if (events[i].Level >= SystemLogLevel.Error)
                    errors++;
            }
            ApplyFilters(selectedId);
        }

        private void ApplyFilters(long selectedId = 0)
        {
            matchCount = 0;
            selected = 0;
            bool canReadDetails = CanReadDetails;
            for (int i = 0; i < eventCount; i++)
            {
                SystemLogEntry entry = events[i];
                if ((category >= 0 && (int)entry.Category != category) || (int)entry.Level < minimum)
                    continue;
                if (query.Length != 0 &&
                    SystemLogger.CodeName(entry.Code).IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 &&
                    (!canReadDetails || entry.Message.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) &&
                    (!canReadDetails || entry.Source.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0))
                    continue;

                if (entry.Sequence == selectedId)
                    selected = matchCount;
                matches[matchCount++] = i;
            }
            SelectEvent(selected);
        }

        private void SelectEvent(int index)
        {
            if (matchCount == 0)
            {
                Array.Clear(detailLines);
                eventScroll = 0;
                detailSequence = 0;
                details = string.Empty;
                return;
            }
            selected = Math.Max(0, Math.Min(index, matchCount - 1));
            if (eventScroll > selected)
                eventScroll = selected;
            else if (selected >= eventScroll + VisibleEvents)
                eventScroll = selected - VisibleEvents + 1;
            eventScroll = Math.Min(eventScroll, Math.Max(0, matchCount - VisibleEvents));

            SystemLogEntry entry = events[matches[selected]];
            if (entry.Sequence != detailSequence || entry.RepeatCount != detailRepetitions)
            {
                details = SystemLogger.FormatMetadata(entry);
                detailRepetitions = entry.RepeatCount;
            }

            bool canReadDetails = CanReadDetails;
            if (entry.Sequence == detailSequence && detailHasRaw == canReadDetails)
                return;
            detailSequence = entry.Sequence;
            detailHasRaw = canReadDetails;
            Array.Clear(detailLines);
            if (!canReadDetails)
                return;

            int detailWidth = Math.Max(1, (EventWidth - 14) / 6);
            for (int i = 0, offset = 0; i < detailLines.Length && offset < entry.Message.Length; i++, offset += detailWidth)
                detailLines[i] = entry.Message.Substring(offset, Math.Min(detailWidth, entry.Message.Length - offset));
        }

        private void ExportEvents()
        {
            const string exportPath = "/var/log/event-viewer.txt";
            if (!CanReadDetails || !PermissionManager.CanCreate(exportPath, SecurityContext.CurrentUser) ||
                Storage.FileStoragePolicy.IsReadOnlyMountPath(exportPath))
            {
                SetStatus("Root write access required for export", Danger);
                return;
            }

            try
            {
                using (var stream = new FileStream(exportPath, FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(stream))
                {
                    writer.WriteLine("=== ZonderqOS Event Viewer ===");
                    writer.WriteLine("Warnings=" + warnings + " Errors=" + errors + " Matches=" + matchCount);
                    for (int i = 0; i < matchCount; i++)
                        writer.WriteLine(SystemLogger.FormatMetadata(events[matches[i]]));
                }
                SetStatus("Event metadata saved to /var/log/event-viewer.txt", Good);
            }
            catch
            {
                SetStatus("Export failed. Check free space and whether the file already exists.", Danger);
            }
        }

        public override void Close()
        {
            Array.Clear(events);
            Array.Clear(cachedLines);
            Array.Clear(detailLines);
            query = string.Empty;
            base.Close();
        }

        protected override void RefreshData()
        {
            if (sourceMode == 0)
            {
                RefreshEvents();
                return;
            }
            for (int i = 0; i < cachedLines.Length; i++)
                cachedLines[i] = null;
            lineCount = 0;
            scrollOffset = 0;
            fileBytes = 0;
            accessDenied = false;

            try
            {
                if (sourceMode == 1)
                    global::ZonderqOS.SecurityLogger.Flush();
                else if (sourceMode == 2)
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
            if (sourceMode == 0)
            {
                int button = Math.Max(1, (EventWidth - 18) / 4);
                for (int i = 0; i < 4; i++)
                {
                    if (!Hit(mouseX, mouseY, EventX + i * (button + 6), EventY, button, 26))
                        continue;
                    if (i == 0) CycleSource(1);
                    else if (i == 1) CycleCategory();
                    else if (i == 2) CycleLevel();
                    else ExportEvents();
                    return;
                }
                searchActive = Hit(mouseX, mouseY, EventX, EventY + 34, EventWidth, 26);
                if (Hit(mouseX, mouseY, EventX, ListTop, EventWidth, VisibleEvents * RowHeight))
                    SelectEvent(eventScroll + (mouseY - ListTop) / RowHeight);
                return;
            }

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
            if (key.Key == ConsoleKeyEx.F6)
            {
                CycleSource(1);
                return;
            }

            if (sourceMode == 0)
            {
                switch (key.Key)
                {
                    case ConsoleKeyEx.F2: CycleCategory(); return;
                    case ConsoleKeyEx.F3: CycleLevel(); return;
                    case ConsoleKeyEx.F4: ExportEvents(); return;
                    case ConsoleKeyEx.UpArrow: SelectEvent(selected - 1); return;
                    case ConsoleKeyEx.DownArrow: SelectEvent(selected + 1); return;
                    case ConsoleKeyEx.LeftArrow: if (!searchActive) CycleSource(-1); return;
                    case ConsoleKeyEx.RightArrow: if (!searchActive) CycleSource(1); return;
                    case ConsoleKeyEx.Enter: searchActive = false; return;
                    case ConsoleKeyEx.Backspace:
                        if (searchActive && query.Length > 0)
                        {
                            query = query.Substring(0, query.Length - 1);
                            ApplyFilters();
                        }
                        return;
                }

                if (key.KeyChar >= ' ' && key.KeyChar < 127 && query.Length < QueryLimit)
                {
                    searchActive = true;
                    query += key.KeyChar;
                    ApplyFilters();
                }
                return;
            }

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

        private void CycleCategory()
        {
            category = category >= (int)SystemEventCategory.Boot ? -1 : category + 1;
            ApplyFilters();
        }

        private void CycleLevel()
        {
            minimum = minimum >= (int)SystemLogLevel.Critical ? -1 : minimum + 1;
            ApplyFilters();
        }

        private void CycleSource(int delta)
        {
            sourceMode = (sourceMode + delta + 4) % 4;
            searchActive = false;
            clearArmedAt = 0;
            RefreshData();
            SetStatus(sourceMode == 0 ? "F2 Category   F3 Level   F4 Export   F6 Source" : "LOG SOURCE CHANGED", Accent);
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
                if (sourceMode == 2)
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
