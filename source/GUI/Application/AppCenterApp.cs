using System;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI.Apps
{
    /// <summary>
    /// Browser for applications registered in the current GUI session. Metadata and
    /// launch actions come from AppRegistry, so App Center never keeps a parallel list.
    /// </summary>
    public sealed class AppCenterApp : Application
    {
        private const int MaxVisibleRows = 6;
        private const int RowHeight = 57;
        private const int RowGap = 6;
        private const int ListTopOffset = 207;
        private const int ActionBottomOffset = 107;

        // Calculate from the live window geometry, not a hardcoded 1040x700.
        // Rendering, hit testing and keyboard scrolling must share these values.
        private bool ShowDetails => Window.Width >= 920 && Window.Height >= 690;
        private int ListWidth => ShowDetails ? 640 : Math.Max(1, Window.Width - 36);
        private int ActionY => Window.Y + Window.Height - ActionBottomOffset;
        private int ActionWidth => Math.Max(1, (Window.Width - 46) / 2);
        private int VisibleRows => Math.Max(1, Math.Min(MaxVisibleRows,
            (ActionY - (Window.Y + ListTopOffset) - 8 + RowGap) / (RowHeight + RowGap)));

        // AppCategory values intentionally map to these tab indexes.
        private static readonly string[] CategoryLabels =
        {
            "ALL", "SYSTEM", "TOOLS", "FILES", "GAMES"
        };

        private static readonly Color Surface = Color.FromArgb(19, 24, 30);
        private static readonly Color Header = Color.FromArgb(25, 32, 39);
        private static readonly Color Panel = Color.FromArgb(29, 36, 44);
        private static readonly Color PanelHover = Color.FromArgb(38, 50, 61);
        private static readonly Color PanelSelected = Color.FromArgb(37, 57, 74);
        private static readonly Color Border = Color.FromArgb(55, 68, 80);
        private static readonly Color Text = Color.FromArgb(232, 237, 242);
        private static readonly Color Muted = Color.FromArgb(132, 149, 164);
        private static readonly Color Good = Color.FromArgb(78, 185, 126);
        private static readonly Color Warning = Color.FromArgb(224, 174, 76);

        private readonly AppRegistry registry;
        private readonly Action closeCallback;
        private readonly int[] visibleIndices;

        private int category;
        private int visibleCount;
        private int selectedVisibleIndex;
        private int offset;
        private int hoveredTab = -1;
        private int hoveredRow = -1;
        private int hoveredAction = -1;
        private string searchText = string.Empty;
        private string statusMessage = "READY";
        private Color statusColor = Good;

        public AppCenterApp(int x, int y, AppRegistry appRegistry, Action onClose)
            : base("App Center")
        {
            registry = appRegistry ?? new AppRegistry();
            closeCallback = onClose;
            visibleIndices = new int[Math.Max(1, registry.Count)];
            Window = new Window(x, y, 1040, 700, "App Center - ZOnderqOS");
            Window.CloseAction = Close;
            RebuildFilter();
        }

        public override void Close()
        {
            base.Close();
            closeCallback?.Invoke();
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
                RebuildFilter();
                SetStatus("APPLICATION CATALOG REFRESHED", Good);
                return;
            }

            if (key.Key == ConsoleKeyEx.LeftArrow)
            {
                ChangeCategory(-1);
                return;
            }

            if (key.Key == ConsoleKeyEx.RightArrow)
            {
                ChangeCategory(1);
                return;
            }

            if (key.Key == ConsoleKeyEx.UpArrow)
            {
                MoveSelection(-1);
                return;
            }

            if (key.Key == ConsoleKeyEx.DownArrow)
            {
                MoveSelection(1);
                return;
            }

            if (key.Key == ConsoleKeyEx.Enter)
            {
                LaunchSelected();
                return;
            }

            if (key.Key == ConsoleKeyEx.Backspace)
            {
                if (searchText.Length > 0)
                {
                    searchText = searchText.Substring(0, searchText.Length - 1);
                    RebuildFilter();
                }
                return;
            }

            if (key.Key == ConsoleKeyEx.Delete)
            {
                ResetFilter();
                return;
            }

            char ch = key.KeyChar;
            if (ch >= ' ' && ch != 127 && searchText.Length < 32)
            {
                searchText += ch;
                RebuildFilter();
            }
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            Window.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked);
            if (!Window.Visible || Window.IsMinimized)
            {
                hoveredTab = -1;
                hoveredRow = -1;
                hoveredAction = -1;
                return;
            }

            UpdateHover(mouseX, mouseY);
            if (!leftClicked || leftWasClicked)
                return;

            if (hoveredTab >= 0)
            {
                category = hoveredTab;
                selectedVisibleIndex = 0;
                offset = 0;
                RebuildFilter();
                SetStatus("CATEGORY CHANGED", SystemTheme.Accent);
                return;
            }

            if (hoveredRow >= 0)
            {
                int visibleIndex = offset + hoveredRow;
                if (visibleIndex >= 0 && visibleIndex < visibleCount)
                {
                    selectedVisibleIndex = visibleIndex;
                    KeepSelectionVisible();
                    SetStatus("APPLICATION SELECTED", Good);
                }
                return;
            }

            if (hoveredAction == 0)
                LaunchSelected();
            else if (hoveredAction == 1)
                ResetFilter();
        }

        public override void Render(Canvas canvas)
        {
            if (!IsRunning || Window == null || !Window.Visible || Window.IsMinimized)
                return;

            Window.Render(canvas);
            canvas.DrawFilledRectangle(Surface, Window.X + 1, Window.Y + 39,
                Window.Width - 2, Window.Height - 40);

            RenderHeader(canvas);
            RenderTabs(canvas);
            RenderSearch(canvas);
            KeepSelectionVisible();
            RenderList(canvas);
            if (ShowDetails)
                RenderDetails(canvas);
            RenderActions(canvas);
            RenderStatus(canvas);
        }

        private void RenderHeader(Canvas canvas)
        {
            int x = Window.X + 18;
            int y = Window.Y + 49;
            int width = Window.Width - 36;
            UiPainter.RoundedPanel(canvas, x, y, width, 54, UiMetrics.TileRadius, Header, Border);
            canvas.DrawFilledRectangle(SystemTheme.Accent, x + 12, y + 1, Math.Max(8, width - 24), 2);
            IconManager.DrawBadge(canvas, IconType.AppCenter, x + 14, y + 11, 32, 8);
            UiTypography.Subheading(canvas, "App Center", x + 56, y + 8, 220, Text, Header);
            ModernFontAtlas.DrawTextClipped(canvas, "Local catalog of ZOnderqOS applications",
                x + 56, y + 30, Math.Max(80, width - 260), ModernFontSize.Small, Muted, Header);

            if (Window.Width >= 950)
            {
                UiControls.DrawStatusPill(canvas, x + width - 154, y + 13, 140, 28,
                    "Installed: " + registry.AppCenterCount, SystemTheme.Accent);
            }
        }

        private void RenderTabs(Canvas canvas)
        {
            int x = Window.X + 18;
            int y = Window.Y + 111;
            int totalWidth = Window.Width - 36;
            const int gap = 7;
            int count = CategoryLabels.Length;
            int tabWidth = (totalWidth - gap * (count - 1)) / count;

            for (int i = 0; i < count; i++)
            {
                int tx = x + i * (tabWidth + gap);
                bool selected = category == i;
                bool hovered = hoveredTab == i;
                UiControls.DrawTabPill(canvas, tx, y, tabWidth, 37, CategoryLabels[i], selected, hovered);
            }
        }

        private void RenderSearch(Canvas canvas)
        {
            int x = Window.X + 18;
            int y = Window.Y + 157;
            int width = Window.Width - 36;
            Color inputBg = SystemTheme.InputBackground;
            UiPainter.RoundedPanel(canvas, x, y, width, 39, UiMetrics.ButtonRadius, inputBg,
                string.IsNullOrEmpty(searchText) ? Border : SystemTheme.AccentBorder);
            IconManager.DrawTinted(canvas, IconType.Search, x + 11, y + 10, 18, 18,
                string.IsNullOrEmpty(searchText) ? Muted : SystemTheme.Accent, inputBg);

            if (string.IsNullOrEmpty(searchText))
            {
                ModernFontAtlas.DrawTextClipped(canvas, "Type to filter applications...", x + 38, y + 12,
                    Math.Max(40, width - 160), ModernFontSize.Body, Muted, inputBg);
            }
            else
            {
                ModernFontAtlas.DrawTextClipped(canvas, searchText, x + 38, y + 12,
                    Math.Max(40, width - 160), ModernFontSize.Body, Text, inputBg);
                int caretX = x + 38 + Math.Min(ModernFontAtlas.MeasureWidth(searchText, ModernFontSize.Body) + 4, width - 150);
                canvas.DrawFilledRectangle(SystemTheme.Accent, caretX, y + 11, 2, 16);
            }

            SmallTextRenderer.Draw(canvas, "RESULTS", x + width - 100, y + 17, Muted);
            SmallTextRenderer.DrawUInt(canvas, (ulong)visibleCount, x + width - 42, y + 17, Text);
        }

        private void RenderList(Canvas canvas)
        {
            int x = Window.X + 18;
            int y = Window.Y + 207;
            int width = ListWidth;

            for (int row = 0; row < VisibleRows; row++)
            {
                int visibleIndex = offset + row;
                int ry = y + row * (RowHeight + RowGap);
                bool exists = visibleIndex < visibleCount;
                bool selected = exists && visibleIndex == selectedVisibleIndex;
                bool hovered = exists && row == hoveredRow;

                Color rowBg = selected ? PanelSelected : hovered ? PanelHover : Panel;
                UiPainter.RoundedPanel(canvas, x, ry, width, RowHeight, UiMetrics.TileRadius,
                    rowBg, selected || hovered ? SystemTheme.AccentBorder : Border);

                if (!exists)
                {
                    if (row == 0 && visibleCount == 0)
                        ModernFontAtlas.DrawTextClipped(canvas, "NO APPLICATIONS MATCH THE FILTER", x + 18, ry + 20, width - 36, ModernFontSize.Small, Muted, rowBg);
                    continue;
                }

                AppDescriptor app = registry.GetAt(visibleIndices[visibleIndex]);
                if (app == null)
                    continue;

                if (selected)
                    UiPainter.RoundedFill(canvas, x + 2, ry + 6, 3, RowHeight - 12, 1, SystemTheme.Accent);
                IconManager.DrawBadge(canvas, app.Icon, x + 12, ry + 13, 30, 7);
                ModernFontAtlas.DrawTextClipped(canvas, app.Name, x + 50, ry + 10,
                    Math.Max(20, width - 180), ModernFontSize.Body, Text, rowBg);
                ModernFontAtlas.DrawTextClipped(canvas, app.Description, x + 50, ry + 32,
                    Math.Max(20, width - 180), ModernFontSize.Small, Muted, rowBg);

                int chipX = x + width - 114;
                UiComponents.DrawStatusBadge(canvas, chipX, ry + 17, 100, 22, "BUILT-IN",
                    selected ? SystemTheme.Accent : Good);
            }
        }

        private void RenderDetails(Canvas canvas)
        {
            int x = Window.X + 18 + ListWidth + 13;
            int y = Window.Y + ListTopOffset;
            int width = Window.Width - ListWidth - 49;
            const int height = 372;
            UiComponents.DrawDashboardCard(canvas, x, y, width, height, "APPLICATION DETAILS", SystemTheme.Accent);

            AppDescriptor app = SelectedApp();
            if (app == null)
            {
                UiComponents.DrawEmptyState(canvas, x + 14, y + 54, width - 28, 130,
                    IconType.AppCenter, "NO APPLICATION SELECTED", "Select an app from the list");
                return;
            }

            IconManager.DrawBadge(canvas, app.Icon, x + 16, y + 48, 46, 10);
            UiTypography.Subheading(canvas, app.Name, x + 74, y + 52,
                Math.Max(50, width - 90), Text, Panel);
            UiComponents.DrawStatusBadge(canvas, x + 74, y + 76, 154, 20, "ZONDERQOS BUILT-IN", Good);

            DrawDetailLine(canvas, x, y + 122, width, "CATEGORY", CategoryLabel(app.Category), Text);
            DrawDetailLine(canvas, x, y + 153, width, "STATUS", "INSTALLED", Good);
            DrawDetailLine(canvas, x, y + 184, width, "SOURCE", "SYSTEM", Text);
            DrawDetailLine(canvas, x, y + 215, width, "ACTION", "LAUNCH", SystemTheme.Accent);

            UiPainter.RoundedPanel(canvas, x + 14, y + 258, width - 28, 88, UiMetrics.TileRadius, Surface, Border);
            ModernFontAtlas.DrawTextClipped(canvas, app.Description, x + 26, y + 274,
                Math.Max(40, width - 52), ModernFontSize.Small, Text, Surface);
            ModernFontAtlas.DrawTextClipped(canvas,
                "App Center launches built-in ZonderqOS applications.", x + 26, y + 312,
                Math.Max(40, width - 52), ModernFontSize.Small, Warning, Surface);
        }

        private static string CategoryLabel(AppCategory appCategory)
        {
            int index = (int)appCategory;
            if (index < 1 || index >= CategoryLabels.Length)
                return "OTHER";
            return CategoryLabels[index];
        }

        private static void DrawDetailLine(Canvas canvas, int x, int y, int width,
            string label, string value, Color valueColor)
        {
            SmallTextRenderer.Draw(canvas, label, x + 16, y, Muted);
            SmallTextRenderer.DrawClipped(canvas, value ?? string.Empty, x + 112, y,
                Math.Max(30, width - 128), valueColor);
        }

        private void RenderActions(Canvas canvas)
        {
            int y = ActionY;
            int buttonWidth = ActionWidth;
            DrawAction(canvas, 0, Window.X + 18, y, buttonWidth, "LAUNCH", IconType.Play,
                visibleCount > 0 ? SystemTheme.Accent : Muted);
            DrawAction(canvas, 1, Window.X + 18 + buttonWidth + 10, y, buttonWidth,
                "CLEAR FILTER", IconType.Refresh, Text);
        }

        private void DrawAction(Canvas canvas, int index, int x, int y, int width, string label,
            IconType icon, Color textColor)
        {
            bool hovered = hoveredAction == index;
            UiControls.DrawButton(canvas, x, y, width, 42, label, index == 0, hovered, false, index == 0 && visibleCount == 0);
        }

        private void RenderStatus(Canvas canvas)
        {
            int x = Window.X + 18;
            int y = Window.Y + Window.Height - 42;
            int width = Window.Width - 36;
            UiPainter.RoundedPanel(canvas, x, y, width, 27, UiMetrics.ButtonRadius, Header, Border);
            UiPainter.RoundedFill(canvas, x + 10, y + 10, 7, 7, 3, statusColor);
            ModernFontAtlas.DrawTextClipped(canvas, statusMessage, x + 24, y + 7,
                Math.Max(40, width - 35), ModernFontSize.Small, statusColor, Header);
        }

        private void UpdateHover(int mouseX, int mouseY)
        {
            hoveredTab = -1;
            hoveredRow = -1;
            hoveredAction = -1;

            int tabsX = Window.X + 18;
            int tabsY = Window.Y + 111;
            int totalWidth = Window.Width - 36;
            const int gap = 7;
            int count = CategoryLabels.Length;
            int tabWidth = (totalWidth - gap * (count - 1)) / count;
            for (int i = 0; i < count; i++)
            {
                int tx = tabsX + i * (tabWidth + gap);
                if (Hit(mouseX, mouseY, tx, tabsY, tabWidth, 37))
                {
                    hoveredTab = i;
                    return;
                }
            }

            int listX = Window.X + 18;
            int listY = Window.Y + 207;
            for (int row = 0; row < VisibleRows; row++)
            {
                int visibleIndex = offset + row;
                if (visibleIndex >= visibleCount)
                    break;
                int ry = listY + row * (RowHeight + RowGap);
                if (Hit(mouseX, mouseY, listX, ry, ListWidth, RowHeight))
                {
                    hoveredRow = row;
                    return;
                }
            }

            int buttonWidth = ActionWidth;
            if (Hit(mouseX, mouseY, Window.X + 18, ActionY, buttonWidth, 42))
                hoveredAction = 0;
            else if (Hit(mouseX, mouseY, Window.X + 28 + buttonWidth, ActionY, buttonWidth, 42))
                hoveredAction = 1;
        }

        private void RebuildFilter()
        {
            visibleCount = 0;
            for (int i = 0; i < registry.Count; i++)
            {
                AppDescriptor app = registry.GetAt(i);
                if (app == null || !app.ShowInAppCenter)
                    continue;
                if (category != 0 && (int)app.Category != category)
                    continue;
                if (!string.IsNullOrEmpty(searchText) &&
                    app.Name.IndexOf(searchText, StringComparison.OrdinalIgnoreCase) < 0 &&
                    app.Description.IndexOf(searchText, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (visibleCount < visibleIndices.Length)
                    visibleIndices[visibleCount++] = i;
            }

            if (visibleCount == 0)
            {
                selectedVisibleIndex = 0;
                offset = 0;
                return;
            }

            if (selectedVisibleIndex >= visibleCount)
                selectedVisibleIndex = visibleCount - 1;
            if (selectedVisibleIndex < 0)
                selectedVisibleIndex = 0;
            KeepSelectionVisible();
        }

        private void ChangeCategory(int delta)
        {
            category += delta;
            if (category < 0)
                category = CategoryLabels.Length - 1;
            else if (category >= CategoryLabels.Length)
                category = 0;
            selectedVisibleIndex = 0;
            offset = 0;
            RebuildFilter();
            SetStatus("CATEGORY CHANGED", SystemTheme.Accent);
        }

        private int scrollRemainder;

        public override void HandleScroll(int mouseX, int mouseY, int delta)
        {
            int steps = ZonderqOS.GUI.ScrollInput.ToSteps(delta, 1, ref scrollRemainder);
            if (steps == 0)
                return;
            int maxOffset = Math.Max(0, visibleCount - VisibleRows);
            offset = Math.Max(0, Math.Min(maxOffset, offset + steps));
        }

        private void MoveSelection(int delta)
        {
            if (visibleCount <= 0)
                return;
            selectedVisibleIndex += delta;
            if (selectedVisibleIndex < 0)
                selectedVisibleIndex = visibleCount - 1;
            else if (selectedVisibleIndex >= visibleCount)
                selectedVisibleIndex = 0;
            KeepSelectionVisible();
        }

        private void KeepSelectionVisible()
        {
            if (selectedVisibleIndex < offset)
                offset = selectedVisibleIndex;
            else if (selectedVisibleIndex >= offset + VisibleRows)
                offset = selectedVisibleIndex - VisibleRows + 1;

            int maxOffset = Math.Max(0, visibleCount - VisibleRows);
            if (offset > maxOffset)
                offset = maxOffset;
            if (offset < 0)
                offset = 0;
        }

        private AppDescriptor SelectedApp()
        {
            if (visibleCount <= 0 || selectedVisibleIndex < 0 || selectedVisibleIndex >= visibleCount)
                return null;
            return registry.GetAt(visibleIndices[selectedVisibleIndex]);
        }

        private void LaunchSelected()
        {
            AppDescriptor app = SelectedApp();
            if (app == null)
            {
                SetStatus("NO APPLICATION TO LAUNCH", Warning);
                return;
            }

            if (!app.Launch())
            {
                SetStatus("APPLICATION HAS NO REGISTERED LAUNCHER", Warning);
                return;
            }

            SetStatus("LAUNCHED: " + app.Name, Good);
        }

        private void ResetFilter()
        {
            category = 0;
            searchText = string.Empty;
            selectedVisibleIndex = 0;
            offset = 0;
            RebuildFilter();
            SetStatus("FILTER CLEARED", Good);
        }

        private void SetStatus(string message, Color color)
        {
            statusMessage = message ?? "READY";
            statusColor = color;
        }

        private static bool Hit(int px, int py, int x, int y, int width, int height)
        {
            return px >= x && px < x + width && py >= y && py < y + height;
        }
    }
}
