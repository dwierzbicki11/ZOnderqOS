using System;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Apps;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// Keyboard-first global launcher backed directly by AppRegistry. The palette owns
    /// only a fixed result-index buffer, so searching does not allocate result lists on
    /// every keystroke.
    /// </summary>
    public sealed class CommandPalette : Widget
    {
        private const int MaxVisibleResults = 6;
        private const int QueryLimit = 48;
        private const int HeaderHeight = 52;
        private const int SearchHeight = 44;
        private const int RowHeight = 48;
        private const int FooterHeight = 34;
        private const int DesktopTaskbarHeight = 44;

        private static Color Surface => SystemTheme.WindowBackground;
        private static Color Header => SystemTheme.WindowTitlebar;
        private static Color SearchSurface => SystemTheme.InputBackground;
        private static Color Row => SystemTheme.SurfaceElevated;
        private static Color RowSelected => SystemTheme.SurfaceSelected;
        private static Color Border => SystemTheme.Border;
        private static Color Text => SystemTheme.PrimaryText;
        private static Color Muted => SystemTheme.MutedText;

        private readonly AppRegistry registry;
        private readonly int[] resultIndices;
        private string query = string.Empty;
        private int resultCount;
        private int selectedIndex;
        private int firstVisibleIndex;
        private int openingFrames;
        private readonly int visibleRows;
        private readonly int resultRowHeight;

        public CommandPalette(int screenWidth, int screenHeight, AppRegistry appRegistry)
            : base(0, 0, 680, HeaderHeight + SearchHeight + MaxVisibleResults * RowHeight + FooterHeight + 30)
        {
            registry = appRegistry ?? new AppRegistry();
            resultIndices = new int[System.Math.Max(1, registry.Count)];
            // The command palette must fit inside the desktop above the taskbar,
            // including 640x480 and other modes smaller than its design size.
            Width = System.Math.Min(Width, System.Math.Max(1, screenWidth - 16));
            int desktopHeight = System.Math.Max(1, screenHeight - DesktopTaskbarHeight);
            Height = System.Math.Min(Height, System.Math.Max(1, desktopHeight - 16));
            int listSpace = System.Math.Max(1,
                Height - (HeaderHeight + SearchHeight + 20) - FooterHeight);
            visibleRows = System.Math.Max(1,
                System.Math.Min(MaxVisibleResults, listSpace / RowHeight));
            resultRowHeight = System.Math.Min(RowHeight,
                System.Math.Max(1, listSpace / visibleRows));
            X = System.Math.Max(0, (screenWidth - Width) / 2);
            Y = System.Math.Max(0, System.Math.Min(
                System.Math.Max(8, (desktopHeight - Height) / 4), desktopHeight - Height));
            Visible = false;
            RebuildResults();
        }

        public string Query
        {
            get { return query; }
        }

        public void Show()
        {
            query = string.Empty;
            selectedIndex = 0;
            firstVisibleIndex = 0;
            RebuildResults();
            openingFrames = 8;
            UiAnimator.RequestFrames(8);
            Visible = true;
        }

        public void Close()
        {
            Visible = false;
        }

        public bool HandleKeyboard(KeyEvent key)
        {
            if (!Visible || key == null)
                return false;

            if (key.Key == ConsoleKeyEx.Escape)
            {
                Close();
                return true;
            }

            // Modified navigation/Enter must not accidentally launch an app.
            // The overlay consumes these keys without changing its query.
            if ((key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) != 0)
                return true;

            if (key.Key == ConsoleKeyEx.UpArrow)
            {
                MoveSelection(-1);
                return true;
            }

            if (key.Key == ConsoleKeyEx.DownArrow)
            {
                MoveSelection(1);
                return true;
            }

            if (key.Key == ConsoleKeyEx.Home)
            {
                selectedIndex = 0;
                KeepSelectionVisible();
                return true;
            }

            if (key.Key == ConsoleKeyEx.End)
            {
                selectedIndex = System.Math.Max(0, resultCount - 1);
                KeepSelectionVisible();
                return true;
            }

            if (key.Key == ConsoleKeyEx.PageUp)
            {
                selectedIndex = System.Math.Max(0, selectedIndex - visibleRows);
                KeepSelectionVisible();
                return true;
            }

            if (key.Key == ConsoleKeyEx.PageDown)
            {
                selectedIndex = System.Math.Min(System.Math.Max(0, resultCount - 1),
                    selectedIndex + visibleRows);
                KeepSelectionVisible();
                return true;
            }

            if (key.Key == ConsoleKeyEx.Enter || key.Key == ConsoleKeyEx.NumEnter)
            {
                // Shift+Enter (including keypad Enter) must not launch an
                // application behind a modifier chord. Plain Enter is the
                // only confirmation key; Shift remains usable for typing.
                if (key.Modifiers == 0)
                    LaunchSelected();
                return true;
            }

            if (key.Key == ConsoleKeyEx.Backspace)
            {
                if (query.Length > 0)
                {
                    query = query.Substring(0, query.Length - 1);
                    selectedIndex = 0;
                    firstVisibleIndex = 0;
                    RebuildResults();
                }
                return true;
            }

            if (key.Key == ConsoleKeyEx.Delete)
            {
                // Modified Delete is not a request to discard the search.
                if (key.Modifiers == 0 && query.Length > 0)
                {
                    query = string.Empty;
                    selectedIndex = 0;
                    firstVisibleIndex = 0;
                    RebuildResults();
                }
                return true;
            }

            bool control = (key.Modifiers & ConsoleModifiers.Control) == ConsoleModifiers.Control;
            bool alt = (key.Modifiers & ConsoleModifiers.Alt) == ConsoleModifiers.Alt;
            char ch = key.KeyChar;
            if (!control && !alt && ch >= ' ' && ch != 127 && query.Length < QueryLimit)
            {
                query += ch;
                selectedIndex = 0;
                firstVisibleIndex = 0;
                RebuildResults();
                return true;
            }

            return true;
        }

        public bool HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked)
        {
            if (!Visible)
                return false;

            if (!leftClicked || leftWasClicked)
                return true;

            if (!Contains(mouseX, mouseY))
            {
                Close();
                return true;
            }

            int listY = Y + HeaderHeight + SearchHeight + 20;
            if (mouseY >= listY && mouseY < listY + visibleRows * resultRowHeight)
            {
                int row = (mouseY - listY) / resultRowHeight;
                int visibleIndex = firstVisibleIndex + row;
                if (visibleIndex >= 0 && visibleIndex < resultCount)
                {
                    selectedIndex = visibleIndex;
                    LaunchSelected();
                }
            }

            return true;
        }

        public override void Render(Canvas canvas)
        {
            if (!Visible || canvas == null)
                return;

            UiPainter.Shadow(canvas, X, Y, Width, Height, UiMetrics.MenuRadius);
            UiPainter.RoundedPanel(canvas, X, Y, Width, Height,
                UiMetrics.MenuRadius, Surface, SystemTheme.AccentBorder);

            RenderHeader(canvas);
            RenderSearch(canvas);
            RenderResults(canvas);
            RenderFooter(canvas);
        }

        private void RenderHeader(Canvas canvas)
        {
            UiPainter.RoundedTop(canvas, X + 1, Y + 1, Width - 2, HeaderHeight - 1,
                UiMetrics.MenuRadius - 1, Header);
            canvas.DrawFilledRectangle(SystemTheme.Accent, X + 13, Y + 2,
                System.Math.Max(1, (Width - 26) * (8 - openingFrames) / 8), 2);
            if (openingFrames > 0)
                openingFrames--;
            IconManager.DrawBadge(canvas, IconType.Search, X + 14, Y + 11, 30, 8);
            UiTypography.Subheading(canvas, "Command Palette", X + 54, Y + 8, 220, Text, Header);
            if (Width >= 500)
            {
                ModernFontAtlas.DrawTextRight(canvas, "Alt+Space", X + Width - 16, Y + 12, 90, ModernFontSize.Small, Muted, Header);
                ModernFontAtlas.DrawTextClipped(canvas, "Launch application by name or ID", X + 54, Y + 30, 260, ModernFontSize.Small, Muted, Header);
            }
        }

        private void RenderSearch(Canvas canvas)
        {
            int x = X + 14;
            int y = Y + HeaderHeight + 10;
            int width = Width - 28;
            UiPainter.RoundedPanel(canvas, x, y, width, SearchHeight - 8,
                UiMetrics.ButtonRadius, SearchSurface,
                string.IsNullOrEmpty(query) ? Border : SystemTheme.AccentBorder);

            string display = string.IsNullOrEmpty(query) ? "Type e.g. terminal, settings, file, theme..." : query;
            Color color = string.IsNullOrEmpty(query) ? Muted : Text;
            ModernFontAtlas.DrawTextClipped(canvas, display, x + 13, y + 10,
                System.Math.Max(40, width - 42), ModernFontSize.Body, color, SearchSurface);

            if (!string.IsNullOrEmpty(query))
            {
                int caretX = x + 13 + System.Math.Min(ModernFontAtlas.MeasureWidth(query, ModernFontSize.Body) + 3, width - 22);
                canvas.DrawFilledRectangle(SystemTheme.Accent, caretX, y + 10, 2, 16);
            }
        }

        private void RenderResults(Canvas canvas)
        {
            int listY = Y + HeaderHeight + SearchHeight + 20;
            if (resultCount == 0)
            {
                ModernFontAtlas.DrawText(canvas, "No matching applications", X + 20, listY + 14, ModernFontSize.Body, Muted, Surface);
                return;
            }

            for (int row = 0; row < visibleRows; row++)
            {
                int resultIndex = firstVisibleIndex + row;
                if (resultIndex >= resultCount)
                    break;

                AppDescriptor app = registry.GetAt(resultIndices[resultIndex]);
                if (app == null)
                    continue;

                int y = listY + row * resultRowHeight;
                bool selected = resultIndex == selectedIndex;
                Color rbg = selected ? RowSelected : Row;
                UiPainter.RoundedPanel(canvas, X + 14, y, Width - 28,
                    System.Math.Max(1, resultRowHeight - 4),
                    UiMetrics.TileRadius, rbg,
                    selected ? SystemTheme.AccentBorder : Border);
                if (selected)
                    canvas.DrawFilledRectangle(SystemTheme.Accent, X + 14, y + 5, 3,
                        System.Math.Max(1, resultRowHeight - 14));

                int badgeSize = System.Math.Min(28, System.Math.Max(14, resultRowHeight - 10));
                IconManager.DrawBadge(canvas, app.Icon, X + 25, y + (resultRowHeight - 4 - badgeSize) / 2, badgeSize, 6);
                int nameY = y + (resultRowHeight >= 42 ? 6 : 5);
                ModernFontAtlas.DrawTextClipped(canvas, app.Name, X + 62, nameY,
                    System.Math.Max(1, Width - (Width >= 620 ? 240 : 90)),
                    ModernFontSize.Body, selected ? Text : SystemTheme.SecondaryText, rbg);
                if (resultRowHeight >= 42 && Width >= 540)
                    ModernFontAtlas.DrawTextClipped(canvas, app.Description, X + 62, y + 25,
                        System.Math.Max(1, Width - 110), ModernFontSize.Small, Muted, rbg);

                if (Width >= 620)
                {
                    string idText = app.Id ?? string.Empty;
                    ModernFontAtlas.DrawTextRight(canvas, idText, X + Width - 26, y + 14, 150,
                        ModernFontSize.Small, selected ? SystemTheme.Accent : Muted, rbg);
                }
            }
        }

        private void RenderFooter(Canvas canvas)
        {
            int y = Y + Height - FooterHeight;
            canvas.DrawLine(Border, X + 1, y, X + Width - 2, y);
            ModernFontAtlas.DrawText(canvas, Width >= 600
                ? "Up/Down Select  |  Enter Launch  |  Delete Clear  |  Esc Close"
                : "Up/Down  Enter  Esc", X + 18, y + 9, ModernFontSize.Small, Muted, Surface);
            ModernFontAtlas.DrawUInt(canvas, (ulong)resultCount, "", X + Width - 34, y + 9, ModernFontSize.Small, Text, Surface);
        }

        /// <summary>The palette is modal: the wheel moves the selection (one row per notch), clamped.</summary>
        public bool HandleScroll(int mouseX, int mouseY, int delta)
        {
            if (!Visible || resultCount <= 0)
                return true;
            int steps = ScrollInput.ToSteps(delta, 1);
            int next = System.Math.Max(0, System.Math.Min(resultCount - 1, selectedIndex + steps));
            if (next != selectedIndex)
            {
                selectedIndex = next;
                KeepSelectionVisible();
            }
            return true;
        }

        private void MoveSelection(int delta)
        {
            if (resultCount <= 0)
                return;

            selectedIndex += delta;
            if (selectedIndex < 0)
                selectedIndex = resultCount - 1;
            else if (selectedIndex >= resultCount)
                selectedIndex = 0;

            KeepSelectionVisible();
        }

        private void KeepSelectionVisible()
        {
            if (selectedIndex < firstVisibleIndex)
                firstVisibleIndex = selectedIndex;
            else if (selectedIndex >= firstVisibleIndex + visibleRows)
                firstVisibleIndex = selectedIndex - visibleRows + 1;

            int maxFirst = System.Math.Max(0, resultCount - visibleRows);
            if (firstVisibleIndex > maxFirst)
                firstVisibleIndex = maxFirst;
            if (firstVisibleIndex < 0)
                firstVisibleIndex = 0;
        }

        private void LaunchSelected()
        {
            if (selectedIndex < 0 || selectedIndex >= resultCount)
                return;

            AppDescriptor app = registry.GetAt(resultIndices[selectedIndex]);
            if (app == null)
                return;

            string appName = app.Name;
            bool launched = app.Launch();
            if (launched)
            {
                global::ZonderqOS.SystemLogger.Log(global::ZonderqOS.SystemLogLevel.Info,
                    "PALETTE", "Launched application: " + appName);
                Close();
            }
        }

        private void RebuildResults()
        {
            resultCount = 0;
            string trimmed = query == null ? string.Empty : query.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                for (int i = 0; i < registry.Count && resultCount < resultIndices.Length; i++)
                    resultIndices[resultCount++] = i;
                ClampSelection();
                return;
            }

            // Stable multi-pass ranking without temporary collections:
            // exact -> prefix -> name/id contains -> description contains.
            for (int score = 0; score <= 3; score++)
            {
                for (int i = 0; i < registry.Count && resultCount < resultIndices.Length; i++)
                {
                    AppDescriptor app = registry.GetAt(i);
                    if (app != null && MatchScore(app, trimmed) == score)
                        resultIndices[resultCount++] = i;
                }
            }

            ClampSelection();
        }

        private void ClampSelection()
        {
            if (resultCount <= 0)
            {
                selectedIndex = 0;
                firstVisibleIndex = 0;
                return;
            }

            if (selectedIndex >= resultCount)
                selectedIndex = resultCount - 1;
            if (selectedIndex < 0)
                selectedIndex = 0;
            KeepSelectionVisible();
        }

        private static int MatchScore(AppDescriptor app, string value)
        {
            if (app == null || string.IsNullOrEmpty(value))
                return -1;

            if (EqualsIgnoreCase(app.Id, value) || EqualsIgnoreCase(app.Name, value) || EqualsIgnoreCase(app.MenuName, value))
                return 0;

            if (StartsWithIgnoreCase(app.Id, value) || StartsWithIgnoreCase(app.Name, value) ||
                StartsWithIgnoreCase(app.MenuName, value))
                return 1;

            if (ContainsIgnoreCase(app.Id, value) || ContainsIgnoreCase(app.Name, value) ||
                ContainsIgnoreCase(app.MenuName, value))
                return 2;

            if (ContainsIgnoreCase(app.Description, value))
                return 3;

            return -1;
        }

        private static bool EqualsIgnoreCase(string left, string right)
        {
            return string.Equals(left ?? string.Empty, right ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        private static bool StartsWithIgnoreCase(string text, string value)
        {
            return !string.IsNullOrEmpty(text) &&
                   text.StartsWith(value, StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsIgnoreCase(string text, string value)
        {
            return !string.IsNullOrEmpty(text) &&
                   text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool Contains(int mouseX, int mouseY)
        {
            return mouseX >= X && mouseX < X + Width && mouseY >= Y && mouseY < Y + Height;
        }
    }
}
