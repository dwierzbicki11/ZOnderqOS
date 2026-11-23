using System;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// Right-side notification center with unread/important filters, bounded history,
    /// dismiss actions and a do-not-disturb mode. The panel keeps a fixed index cache
    /// and rebuilds it only when the notification store changes or a filter changes.
    /// </summary>
    public sealed class NotificationCenter : Widget
    {
        private const int VisibleRows = 8;
        private const int CardHeight = 82;
        private const int CardGap = 7;

        // The list ends 72px above the panel bottom and begins at Y+130.
        // Eight cards do not fit at 800x600; use the same row count for
        // painting, hit testing and keyboard selection/scrolling.
        private int VisibleRowCount
        {
            get
            {
                int availableHeight = System.Math.Max(0, Height - 130 - 72);
                int rows = (availableHeight + CardGap) / (CardHeight + CardGap);
                // On a 320x240 display the header, filters and footer use
                // the entire panel. Zero visible cards is safer than letting
                // keyboard selection target an invisible notification.
                return System.Math.Max(0, System.Math.Min(VisibleRows, rows));
            }
        }

        private static readonly string[] FilterLabels = { "ALL", "UNREAD", "IMPORTANT" };
        private static Color Background => SystemTheme.NotificationBackground;
        private static Color Header => SystemTheme.WindowTitlebar;
        private static Color Panel => SystemTheme.SurfaceElevated;
        private static Color PanelHover => SystemTheme.SurfaceHover;
        private static Color PanelUnread => SystemTheme.SurfaceSelected;
        private static Color Border => SystemTheme.Border;
        private static Color Text => SystemTheme.PrimaryText;
        private static Color Muted => SystemTheme.MutedText;
        private static Color Good => SystemTheme.Success;
        private static Color Warning => SystemTheme.Warning;
        private static Color Danger => SystemTheme.Error;

        private readonly int[] visibleOffsets = new int[NotificationService.Capacity];
        private readonly int screenWidth;
        private readonly int screenHeight;
        private readonly int taskbarHeight;

        private int cachedVersion = -1;
        private int filter;
        private int visibleCount;
        private int selectedIndex;
        private ulong selectedNotificationId;
        private int offset;
        private int hoveredFilter = -1;
        private int hoveredRow = -1;
        private int hoveredDismissRow = -1;
        private int hoveredAction = -1;
        private bool toastHovered;
        private bool toastCloseHovered;
        private ulong lastToastId;
        private int toastSlideFrames;
        private int openingFrames;
        private int lastToastUnreadCount = -1;
        private string lastToastTimeText = string.Empty;
        private string cachedToastRightMeta = string.Empty;

        // Compact non-intrusive Notification Center and Toast geometry (Stage 6)
        private static int PanelWidth(int screenWidth)
        {
            return System.Math.Min(396, System.Math.Max(1, screenWidth - 20));
        }

        private int ToastWidth
        {
            get
            {
                int cap = screenWidth < 960 ? 268 : 312;
                return System.Math.Min(cap, System.Math.Max(1, screenWidth - 24));
            }
        }

        private int ToastX
        {
            get { return System.Math.Max(0, screenWidth - ToastWidth - 14); }
        }

        private int ToastHeight
        {
            get { return System.Math.Min(68, System.Math.Max(0, screenHeight - taskbarHeight)); }
        }

        private int ToastY
        {
            get { return System.Math.Max(0, screenHeight - taskbarHeight - ToastHeight - 12); }
        }

        public NotificationCenter(int screenWidth, int screenHeight, int taskbarHeight)
            : base(System.Math.Max(0, screenWidth - PanelWidth(screenWidth) - 10), 10,
                   PanelWidth(screenWidth), System.Math.Max(1, screenHeight - taskbarHeight - 20))
        {
            this.screenWidth = screenWidth;
            this.screenHeight = screenHeight;
            this.taskbarHeight = taskbarHeight;
            Visible = false;
            RebuildFilter();
        }

        public void Toggle()
        {
            if (Visible)
            {
                // Taskbar toggles must release the same hover state as Escape
                // and outside clicks. Otherwise a reopened panel can show a
                // stale highlighted Clear/DND button before pointer motion.
                Close();
                return;
            }

            Visible = true;
            hoveredFilter = -1;
            hoveredRow = -1;
            hoveredDismissRow = -1;
            hoveredAction = -1;
            toastHovered = false;
            openingFrames = 8;
            UiAnimator.RequestFrames(8);
            EnsureFresh();
            KeepSelectionVisible();
        }

        public void Close()
        {
            Visible = false;
            hoveredFilter = -1;
            hoveredRow = -1;
            hoveredDismissRow = -1;
            hoveredAction = -1;
            toastHovered = false;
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

            // Global Ctrl/Alt shortcuts must not change filters, mark
            // notifications read or dismiss them (Ctrl+Delete in particular).
            // Escape remains available to close the panel.
            bool control = (key.Modifiers & ConsoleModifiers.Control) == ConsoleModifiers.Control;
            bool alt = (key.Modifiers & ConsoleModifiers.Alt) == ConsoleModifiers.Alt;
            if (control || alt)
                return true;
            // Shift is not a filter/navigation command either. Keep all
            // modified shortcuts with the desktop; no hidden selection change.
            if ((key.Modifiers & ConsoleModifiers.Shift) != 0)
                return true;

            if (key.Key == ConsoleKeyEx.LeftArrow)
            {
                filter--;
                if (filter < 0)
                    filter = FilterLabels.Length - 1;
                selectedIndex = 0;
                selectedNotificationId = 0;
                offset = 0;
                RebuildFilter();
                return true;
            }

            if (key.Key == ConsoleKeyEx.RightArrow)
            {
                filter++;
                if (filter >= FilterLabels.Length)
                    filter = 0;
                selectedIndex = 0;
                selectedNotificationId = 0;
                offset = 0;
                RebuildFilter();
                return true;
            }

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

            // Large notification histories should not require dozens of
            // individual arrow presses at 800x600 (only three cards fit).
            // Page/Home/End clamp to real visible entries, not an offscreen row.
            if (key.Key == ConsoleKeyEx.PageUp || key.Key == ConsoleKeyEx.PageDown ||
                key.Key == ConsoleKeyEx.Home || key.Key == ConsoleKeyEx.End)
            {
                EnsureFresh();
                int rows = VisibleRowCount;
                if (rows > 0 && visibleCount > 0)
                {
                    if (key.Key == ConsoleKeyEx.Home)
                        selectedIndex = 0;
                    else if (key.Key == ConsoleKeyEx.End)
                        selectedIndex = visibleCount - 1;
                    else
                    {
                        int delta = key.Key == ConsoleKeyEx.PageDown ? rows : -rows;
                        selectedIndex = System.Math.Max(0,
                            System.Math.Min(visibleCount - 1, selectedIndex + delta));
                    }
                    KeepSelectionVisible();
                    RememberSelection();
                }
                return true;
            }

            if (key.Key == ConsoleKeyEx.Enter || key.Key == ConsoleKeyEx.NumEnter)
            {
                // Shift+Enter (including numpad Enter) is not an acknowledgement.
                if (key.Modifiers == 0)
                    MarkSelectedRead();
                return true;
            }

            if (key.Key == ConsoleKeyEx.Delete)
            {
                if (key.Modifiers == 0)
                    DismissSelected();
                return true;
            }

            // Shift+C/R/D must not clear or alter notifications merely
            // because the keyboard produced an uppercase character.
            // Caps Lock still works because it does not set Shift.
            if (key.Modifiers != 0)
                return true;

            // Only unmodified letters are notification commands.
            char ch = key.KeyChar;
            if (ch == 'd' || ch == 'D')
            {
                NotificationService.DoNotDisturb = !NotificationService.DoNotDisturb;
                EnsureFresh();
                return true;
            }
            if (ch == 'r' || ch == 'R')
            {
                NotificationService.MarkAllRead();
                EnsureFresh();
                return true;
            }
            if (ch == 'c' || ch == 'C')
            {
                NotificationService.ClearAll();
                EnsureFresh();
                return true;
            }

            return true;
        }

        /// <summary>
        /// Returns true when the panel/toast owns the pointer event. This prevents
        /// clicks from falling through onto applications behind the overlay.
        /// </summary>
        public bool UpdateInteractions(int mouseX, int mouseY, bool isClicked, bool wasClicked)
        {
            toastHovered = false;
            toastCloseHovered = false;

            if (!Visible)
            {
                if (ToastWidth < 8 || ToastHeight < 8)
                    return false;

                NotificationEntry toast;
                if (!NotificationService.TryGetActiveToast(out toast))
                    return false;

                int closeX = ToastX + ToastWidth - 26;
                int closeY = ToastY + 6;
                toastCloseHovered = ToastWidth >= 120 && ToastHeight >= 36 &&
                    Hit(mouseX, mouseY, closeX, closeY, 20, 20);
                toastHovered = Hit(mouseX, mouseY, ToastX, ToastY, ToastWidth, ToastHeight);
                if (toastCloseHovered && isClicked && !wasClicked)
                {
                    NotificationService.Dismiss(toast.Id);
                    return true;
                }
                if (toastHovered && isClicked && !wasClicked)
                {
                    NotificationService.MarkRead(toast.Id);
                    Toggle();
                    return true;
                }
                return toastHovered;
            }

            EnsureFresh();
            bool inside = Hit(mouseX, mouseY, X, Y, Width, Height);
            if (!inside)
            {
                if (isClicked && !wasClicked)
                {
                    Close();
                    return true;
                }
                // While the panel is open, even a held press outside its
                // bounds belongs to the modal overlay. Otherwise an older
                // window drag/resize can continue behind the notification UI.
                return true;
            }

            UpdateHover(mouseX, mouseY);
            if (!isClicked || wasClicked)
                return true;

            if (hoveredFilter >= 0)
            {
                filter = hoveredFilter;
                selectedIndex = 0;
                selectedNotificationId = 0;
                offset = 0;
                RebuildFilter();
                return true;
            }

            if (hoveredDismissRow >= 0)
            {
                int visibleIndex = offset + hoveredDismissRow;
                if (visibleIndex >= 0 && visibleIndex < visibleCount)
                {
                    NotificationEntry entry;
                    if (TryGetVisible(visibleIndex, out entry))
                        NotificationService.Dismiss(entry.Id);
                    EnsureFresh();
                }
                return true;
            }

            if (hoveredRow >= 0)
            {
                int visibleIndex = offset + hoveredRow;
                if (visibleIndex >= 0 && visibleIndex < visibleCount)
                {
                    selectedIndex = visibleIndex;
                    NotificationEntry entry;
                    if (TryGetVisible(visibleIndex, out entry))
                    {
                        selectedNotificationId = entry.Id;
                        NotificationService.MarkRead(entry.Id);
                    }
                    EnsureFresh();
                    KeepSelectionVisible();
                }
                return true;
            }

            if (hoveredAction == 0)
            {
                NotificationService.MarkAllRead();
                EnsureFresh();
            }
            else if (hoveredAction == 1)
            {
                NotificationService.ClearAll();
                EnsureFresh();
            }
            else if (hoveredAction == 2)
            {
                NotificationService.DoNotDisturb = !NotificationService.DoNotDisturb;
                EnsureFresh();
            }

            return true;
        }

        public override void Render(Canvas canvas)
        {
            if (!Visible)
            {
                RenderToast(canvas);
                return;
            }

            // No drawable panel on a framebuffer smaller than its border.
            // In particular, Width-2 must never become a negative rectangle.
            if (Width < 3 || Height < 3)
                return;

            EnsureFresh();
            UiPainter.Shadow(canvas, X, Y, Width, Height, UiMetrics.MenuRadius);
            UiPainter.RoundedPanel(canvas, X, Y, Width, Height,
                UiMetrics.MenuRadius, Background, Border);

            RenderHeader(canvas);
            RenderFilters(canvas);
            RenderList(canvas);
            RenderFooter(canvas);
        }

        private void RenderHeader(Canvas canvas)
        {
            int headerHeight = System.Math.Min(72, Height - 2);
            if (headerHeight > 0)
                UiPainter.RoundedTop(canvas, X + 1, Y + 1, Width - 2, headerHeight,
                    UiMetrics.MenuRadius - 1, Header);
            if (Width > 26 && Height >= 4)
                canvas.DrawFilledRectangle(SystemTheme.Accent, X + 13, Y + 2,
                    System.Math.Max(1, (Width - 26) * (8 - openingFrames) / 8), 2);
            if (openingFrames > 0)
                openingFrames--;
            // On a 200px-wide framebuffer the badge used to overlap the
            // notification title. Hide nonessential chrome before it collides.
            if (Width >= 130 && Height >= 54)
                IconManager.DrawScaled(canvas, IconType.About, X + 18, Y + 19, 28, 28);
            if (Width >= 170 && Height >= 54)
                SmallTextRenderer.Draw(canvas, Width < 260 ? "INFO" :
                    Width < 380 ? "NOTIFICATIONS" : "NOTIFICATION CENTER",
                    X + 58, Y + 20, Text);
            if (Width >= 380 && Height >= 54)
                SmallTextRenderer.Draw(canvas, "CTRL+ALT+N  |  D DND  |  R READ",
                    X + 58, Y + 41, Muted);

            if (Width < 100 || Height < 54)
                return;
            int unread = NotificationService.UnreadCount;
            int badgeX = X + Width - 82;
            UiPainter.RoundedPanel(canvas, badgeX, Y + 17, 60, 36, UiMetrics.ButtonRadius,
                unread > 0 ? SystemTheme.AccentSoft : Panel,
                unread > 0 ? SystemTheme.AccentBorder : Border);
            if (unread > 99)
                SmallTextRenderer.DrawCentered(canvas, "99+", badgeX + 4, Y + 31, 52, Text);
            else
            {
                int width = SmallTextRenderer.WidthUInt((ulong)unread);
                SmallTextRenderer.DrawUInt(canvas, (ulong)unread, badgeX + (60 - width) / 2, Y + 31,
                    unread > 0 ? Text : Muted);
            }
        }

        private void RenderFilters(Canvas canvas)
        {
            // The filter row occupies Y+82..Y+118. The footer background
            // begins at Y+Height-57, so 175px is the first nonoverlapping
            // panel height. Use the same threshold in UpdateHover.
            if (Height < 175 || Width < 100)
                return;
            int y = Y + 82;
            int gap = 7;
            int totalWidth = Width - 28;
            int tabWidth = (totalWidth - gap * 2) / 3;
            int startX = X + 14;

            for (int i = 0; i < FilterLabels.Length; i++)
            {
                int tx = startX + i * (tabWidth + gap);
                bool selected = filter == i;
                bool hovered = hoveredFilter == i;
                UiPainter.RoundedPanel(canvas, tx, y, tabWidth, 36, UiMetrics.ButtonRadius,
                    selected ? PanelUnread : hovered ? PanelHover : Panel,
                    selected || hovered ? SystemTheme.AccentBorder : Border);
                if (selected)
                    canvas.DrawFilledRectangle(SystemTheme.Accent, tx, y + 33, tabWidth, 3);
                // Full labels do not fit the three tabs on narrow displays.
                // A centered unbounded string used to paint over neighboring
                // tabs and could obscure which filter was selected.
                string label = FilterLabelForWidth(i, tabWidth);
                int labelWidth = tabWidth - 8;
                if (labelWidth > 0)
                {
                    int labelPixels = SmallTextRenderer.Width(label);
                    int labelX = tx + System.Math.Max(4, (tabWidth - labelPixels) / 2);
                    int clipWidth = System.Math.Min(labelPixels, tx + tabWidth - 4 - labelX);
                    if (clipWidth > 0)
                        SmallTextRenderer.DrawClipped(canvas, label, labelX, y + 15,
                            clipWidth, selected ? Text : Muted);
                }
            }
        }

        // Keep filter labels readable without painting into the next tab.
        // The width is the actual tab width shared by painting and hit tests.
        internal static string FilterLabelForWidth(int index, int tabWidth)
        {
            if (index < 0 || index >= FilterLabels.Length)
                return "";
            if (tabWidth < 30)
                return index == 0 ? "A" : index == 1 ? "N" : "!";
            if (tabWidth < 65)
                return index == 0 ? "ALL" : index == 1 ? "NEW" : "!";
            if (tabWidth < 100)
                return index == 0 ? "ALL" : index == 1 ? "NEW" : "IMPORTANT";
            return FilterLabels[index];
        }

        private void RenderList(Canvas canvas)
        {
            int startY = Y + 130;
            int cardWidth = Width - 28;
            int cardX = X + 14;
            // At very narrow firmware widths the card would have a negative
            // size and its dismiss button would sit outside the panel.
            if (cardWidth < 20)
                return;

            for (int row = 0; row < VisibleRowCount; row++)
            {
                int visibleIndex = offset + row;
                int cy = startY + row * (CardHeight + CardGap);
                if (cy + CardHeight > Y + Height - 72)
                    break;

                if (visibleIndex >= visibleCount)
                {
                    if (row == 0 && visibleCount == 0)
                    {
                        // Empty state uses the same 82px row geometry as
                        // notifications. A 92px placeholder overlapped the
                        // footer when only one row fitted after a resize.
                        UiPainter.RoundedPanel(canvas, cardX, cy, cardWidth, CardHeight,
                            UiMetrics.TileRadius, Panel, Border);
                        // Never paint empty-state text beyond a compact card.
                        if (cardWidth >= 96)
                            IconManager.DrawScaled(canvas, IconType.About, cardX + 18, cy + 27, 28, 28);
                        if (cardWidth > 74)
                        {
                            SmallTextRenderer.DrawClipped(canvas, "NO NOTIFICATIONS",
                                cardX + 60, cy + 29, cardWidth - 68, Text);
                            SmallTextRenderer.DrawClipped(canvas, "No new notifications to display.",
                                cardX + 60, cy + 50, cardWidth - 74, Muted);
                        }
                        else if (cardWidth > 20)
                        {
                            SmallTextRenderer.DrawClipped(canvas, "NONE", cardX + 8, cy + 34,
                                cardWidth - 16, Text);
                        }
                    }
                    continue;
                }

                NotificationEntry entry;
                if (!TryGetVisible(visibleIndex, out entry))
                    continue;

                bool selected = visibleIndex == selectedIndex;
                bool hovered = row == hoveredRow;
                bool unread = !entry.IsRead;
                Color background = unread ? PanelUnread : hovered ? PanelHover : Panel;
                if (selected)
                    background = SystemTheme.SurfaceSelected;

                UiPainter.RoundedPanel(canvas, cardX, cy, cardWidth, CardHeight,
                    UiMetrics.TileRadius, background,
                    selected || hovered ? SystemTheme.AccentBorder : Border);
                Color kindColor = KindColor(entry.Kind);
                canvas.DrawFilledRectangle(kindColor, cardX + 1, cy + 6, 3, CardHeight - 12);
                if (cardWidth >= 94)
                {
                    UiPainter.RoundedFill(canvas, cardX + 12, cy + 13, 28, 28, 5, SystemTheme.IconPlate);
                    IconManager.DrawScaled(canvas, KindIcon(entry.Kind), cardX + 14, cy + 15, 24, 24);
                }

                Color titleColor = unread ? Text : SystemTheme.SecondaryText;
                if (cardWidth > 118)
                    ModernFontAtlas.DrawTextClipped(canvas, entry.Title, cardX + 50, cy + 10,
                        cardWidth - 118, ModernFontSize.Body, titleColor, background);
                else if (cardWidth > 20)
                    ModernFontAtlas.DrawTextClipped(canvas, entry.Title, cardX + 8, cy + 44,
                        cardWidth - 16, ModernFontSize.Small, titleColor, background);
                if (cardWidth > 118)
                    ModernFontAtlas.DrawTextClipped(canvas, entry.Message, cardX + 50, cy + 32,
                        cardWidth - 68, ModernFontSize.Small, Muted, background);
                if (cardWidth > 155)
                    ModernFontAtlas.DrawTextClipped(canvas, entry.Source, cardX + 50, cy + 54,
                        cardWidth - 155, ModernFontSize.Small, kindColor, background);
                if (cardWidth >= 110)
                    ModernFontAtlas.DrawTextRight(canvas, entry.TimeText, cardX + cardWidth - 12, cy + 54, 72, ModernFontSize.Small, Muted, background);

                if (cardWidth >= 46)
                {
                    int dismissX = cardX + cardWidth - 35;
                    int dismissY = cy + 9;
                    bool dismissHover = hoveredDismissRow == row;
                    Color dismissBg = dismissHover ? Danger : SystemTheme.ButtonBackground;
                    UiPainter.RoundedPanel(canvas, dismissX, dismissY, 24, 24,
                        UiMetrics.TileRadius, dismissBg, dismissHover ? Danger : Border);
                    Color xFg = dismissHover ? Color.White : Muted;
                    canvas.DrawLine(xFg, dismissX + 7, dismissY + 7, dismissX + 17, dismissY + 17);
                    canvas.DrawLine(xFg, dismissX + 17, dismissY + 7, dismissX + 7, dismissY + 17);
                }

                if (unread)
                    canvas.DrawFilledRectangle(SystemTheme.Accent, cardX + cardWidth - 12, cy + 39, 5, 5);
            }
        }

        private void RenderFooter(Canvas canvas)
        {
            // The 72px header and 57px footer need separate vertical space.
            // A short panel must not paint destructive Clear/DND buttons over
            // its title or expose hitboxes for controls that are not visible.
            if (Height < 130 || Width < 90)
                return;
            int y = Y + Height - 57;
            UiPainter.RoundedFill(canvas, X + 2, y, Width - 4, 54,
                UiMetrics.ButtonRadius, Header);
            canvas.DrawLine(Border, X + 1, y, X + Width - 2, y);

            int buttonX, buttonWidth;
            FooterButtonBounds(0, out buttonX, out buttonWidth);
            DrawFooterButton(canvas, 0, buttonX, y + 9, buttonWidth, "READ", IconType.About);
            FooterButtonBounds(1, out buttonX, out buttonWidth);
            DrawFooterButton(canvas, 1, buttonX, y + 9, buttonWidth, "CLEAR", IconType.Trash);
            FooterButtonBounds(2, out buttonX, out buttonWidth);
            DrawFooterButton(canvas, 2, buttonX, y + 9, buttonWidth,
                NotificationService.DoNotDisturb ? "DND: ON" : "DND: OFF", IconType.Settings);
        }

        // Render and hit-test share the same geometry, including narrow panels.
        private void FooterButtonBounds(int index, out int x, out int width)
        {
            if (Width >= 440)
            {
                x = X + (index == 0 ? 14 : index == 1 ? 147 : 258);
                width = index == 0 ? 126 : index == 1 ? 104 : Width - 272;
                return;
            }

            const int gap = 4;
            int slotWidth = System.Math.Max(1, (Width - 28 - 2 * gap) / 3);
            x = X + 14 + index * (slotWidth + gap);
            width = index == 2 ? System.Math.Max(1, X + Width - 14 - x) : slotWidth;
        }

        private void DrawFooterButton(Canvas canvas, int index, int x, int y, int width, string label, IconType icon)
        {
            bool hovered = hoveredAction == index;
            bool dndActive = index == 2 && NotificationService.DoNotDisturb;
            UiPainter.RoundedPanel(canvas, x, y, width, 38, UiMetrics.ButtonRadius,
                dndActive ? Color.FromArgb(58, 47, 32) : hovered ? PanelHover : Panel,
                dndActive ? Warning : hovered ? SystemTheme.AccentBorder : Border);
            if (width < 76)
            {
                // Three footer buttons still fit on a 200px display.
                // Center icons rather than drawing text into the next button.
                IconManager.DrawScaled(canvas, icon, x + (width - 18) / 2, y + 10, 18, 18);
                return;
            }
            IconManager.DrawScaled(canvas, icon, x + 9, y + 10, 18, 18);
            SmallTextRenderer.DrawClipped(canvas, label, x + 35, y + 16,
                width - 43, dndActive ? Warning : Text);
        }

        private void RenderToast(Canvas canvas)
        {
            NotificationEntry entry;
            if (!NotificationService.TryGetActiveToast(out entry))
            {
                lastToastId = 0;
                toastSlideFrames = 0;
                return;
            }

            if (entry.Id != lastToastId)
            {
                lastToastId = entry.Id;
                toastSlideFrames = 6;
                UiAnimator.RequestFrames(6);
            }

            int width = ToastWidth;
            int height = ToastHeight;
            if (width < 8 || height < 8)
                return;

            int slidePx = toastSlideFrames > 0 ? toastSlideFrames * 8 : 0;
            if (toastSlideFrames > 0)
                toastSlideFrames--;

            int maxSlide = System.Math.Max(0, screenWidth - ToastX - width);
            if (slidePx > maxSlide)
                slidePx = maxSlide;

            int x = ToastX + slidePx;
            int y = ToastY;
            Color kindColor = KindColor(entry.Kind);
            Color toastBg = toastHovered ? PanelHover : Background;

            if (x >= UiMetrics.MenuRadius && y >= UiMetrics.MenuRadius &&
                (long)x + width + UiMetrics.MenuRadius <= screenWidth &&
                (long)y + height + UiMetrics.MenuRadius <= screenHeight - taskbarHeight)
                UiPainter.Shadow(canvas, x, y, width, height, UiMetrics.TileRadius);
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius,
                toastBg, toastHovered ? SystemTheme.AccentBorder : Border);
            if (height > 14)
                canvas.DrawFilledRectangle(kindColor, x + 1, y + 8, 3, height - 16);

            bool showIcon = width >= 120 && height >= 42;
            if (showIcon)
            {
                UiPainter.RoundedFill(canvas, x + 10, y + 12, 24, 24, 4, SystemTheme.IconPlate);
                IconManager.DrawScaled(canvas, KindIcon(entry.Kind), x + 12, y + 14, 20, 20);
            }

            int textX = showIcon ? x + 42 : x + 10;
            int titleWidth = showIcon ? width - 74 : width - 20;
            int messageWidth = showIcon ? width - 54 : width - 20;
            if (titleWidth > 0 && height >= 24)
                ModernFontAtlas.DrawTextClipped(canvas, entry.Title, textX, y + 9, titleWidth, ModernFontSize.Body, Text, toastBg);
            if (messageWidth > 0 && height >= 44)
                ModernFontAtlas.DrawTextClipped(canvas, entry.Message, textX, y + 29, messageWidth, ModernFontSize.Small, Muted, toastBg);
            if (width >= 140 && height >= 60)
            {
                ModernFontAtlas.DrawTextClipped(canvas, entry.Source, textX, y + 48, Math.Max(20, width - 118), ModernFontSize.Small, kindColor, toastBg);
                int unread = NotificationService.UnreadCount;
                string timeText = entry.TimeText ?? string.Empty;
                if (unread != lastToastUnreadCount || !string.Equals(timeText, lastToastTimeText, StringComparison.Ordinal))
                {
                    lastToastUnreadCount = unread;
                    lastToastTimeText = timeText;
                    cachedToastRightMeta = unread > 1 ? ("+" + (unread - 1) + "  " + timeText) : timeText;
                }
                ModernFontAtlas.DrawTextRight(canvas, cachedToastRightMeta, x + width - 10, y + 48, 76, ModernFontSize.Small, Muted, toastBg);
            }

            // Dedicated manual dismiss button on toast
            if (width >= 120 && height >= 36)
            {
                int cx = x + width - 26;
                int cy = y + 6;
                Color closeBg = toastCloseHovered ? Danger : SystemTheme.ButtonBackground;
                UiPainter.RoundedPanel(canvas, cx, cy, 20, 20, 4, closeBg, toastCloseHovered ? Danger : Border);
                Color xFg = toastCloseHovered ? Color.White : Muted;
                canvas.DrawLine(xFg, cx + 6, cy + 6, cx + 14, cy + 14);
                canvas.DrawLine(xFg, cx + 14, cy + 6, cx + 6, cy + 14);
            }
        }

        private void UpdateHover(int mouseX, int mouseY)
        {
            hoveredFilter = -1;
            hoveredRow = -1;
            hoveredDismissRow = -1;
            hoveredAction = -1;

            // Match RenderFilters: a hidden filter must not steal a click
            // from the footer when the two rows would overlap.
            if (Height >= 175 && Width >= 100)
            {
                int filterY = Y + 82;
                int gap = 7;
                int totalWidth = Width - 28;
                int tabWidth = (totalWidth - gap * 2) / 3;
                int filterX = X + 14;
                for (int i = 0; i < 3; i++)
                {
                    int tx = filterX + i * (tabWidth + gap);
                    if (Hit(mouseX, mouseY, tx, filterY, tabWidth, 36))
                    {
                        hoveredFilter = i;
                        return;
                    }
                }
            }

            int startY = Y + 130;
            int cardWidth = Width - 28;
            int cardX = X + 14;
            if (cardWidth < 20)
                return;
            for (int row = 0; row < VisibleRowCount; row++)
            {
                int visibleIndex = offset + row;
                if (visibleIndex >= visibleCount)
                    break;
                int cy = startY + row * (CardHeight + CardGap);
                if (cy + CardHeight > Y + Height - 72)
                    break;

                if (cardWidth >= 46 &&
                    Hit(mouseX, mouseY, cardX + cardWidth - 35, cy + 9, 24, 24))
                {
                    hoveredDismissRow = row;
                    hoveredRow = row;
                    return;
                }
                if (Hit(mouseX, mouseY, cardX, cy, cardWidth, CardHeight))
                {
                    hoveredRow = row;
                    return;
                }
            }

            if (Height < 130 || Width < 90)
                return;
            int footerY = Y + Height - 48;
            for (int i = 0; i < 3; i++)
            {
                int buttonX, buttonWidth;
                FooterButtonBounds(i, out buttonX, out buttonWidth);
                if (Hit(mouseX, mouseY, buttonX, footerY, buttonWidth, 38))
                {
                    hoveredAction = i;
                    break;
                }
            }
        }

        private void EnsureFresh()
        {
            if (cachedVersion != NotificationService.Version)
                RebuildFilter();
        }

        private void RebuildFilter()
        {
            cachedVersion = NotificationService.Version;
            visibleCount = 0;
            int preservedSelection = -1;
            for (int newestOffset = 0; newestOffset < NotificationService.Count; newestOffset++)
            {
                NotificationEntry entry;
                if (!NotificationService.TryGetNewest(newestOffset, out entry) || entry.IsDismissed)
                    continue;
                if (filter == 1 && entry.IsRead)
                    continue;
                if (filter == 2 && !IsImportant(entry.Kind))
                    continue;

                if (visibleCount < visibleOffsets.Length)
                {
                    visibleOffsets[visibleCount] = newestOffset;
                    if (selectedNotificationId != 0 && entry.Id == selectedNotificationId)
                        preservedSelection = visibleCount;
                    visibleCount++;
                }
            }

            if (visibleCount <= 0)
            {
                selectedIndex = 0;
                selectedNotificationId = 0;
                offset = 0;
                return;
            }

            // If the selected entry survived the filter/store change, keep
            // its ID rather than silently selecting a newly arrived entry.
            if (preservedSelection >= 0)
                selectedIndex = preservedSelection;
            if (selectedIndex >= visibleCount)
                selectedIndex = visibleCount - 1;
            if (selectedIndex < 0)
                selectedIndex = 0;
            KeepSelectionVisible();
            RememberSelection();
        }

        private void RememberSelection()
        {
            NotificationEntry entry;
            selectedNotificationId = TryGetVisible(selectedIndex, out entry) ? entry.Id : 0;
        }

        private bool TryGetVisible(int visibleIndex, out NotificationEntry entry)
        {
            entry = default(NotificationEntry);
            if (visibleIndex < 0 || visibleIndex >= visibleCount)
                return false;
            return NotificationService.TryGetNewest(visibleOffsets[visibleIndex], out entry);
        }

        private void MoveSelection(int delta)
        {
            if (VisibleRowCount <= 0)
                return;
            EnsureFresh();
            if (visibleCount <= 0)
                return;
            selectedIndex += delta;
            if (selectedIndex < 0)
                selectedIndex = visibleCount - 1;
            else if (selectedIndex >= visibleCount)
                selectedIndex = 0;
            KeepSelectionVisible();
            RememberSelection();
        }

        private void KeepSelectionVisible()
        {
            if (VisibleRowCount <= 0)
            {
                offset = 0;
                return;
            }
            if (selectedIndex < offset)
                offset = selectedIndex;
            else if (selectedIndex >= offset + VisibleRowCount)
                offset = selectedIndex - VisibleRowCount + 1;

            int maxOffset = System.Math.Max(0, visibleCount - VisibleRowCount);
            if (offset > maxOffset)
                offset = maxOffset;
            if (offset < 0)
                offset = 0;
        }

        private void MarkSelectedRead()
        {
            // Keyboard input can arrive before the next Render after Post().
            // Refresh offsets before resolving a selected notification.
            EnsureFresh();
            if (VisibleRowCount <= 0)
                return;
            NotificationEntry entry;
            if (TryGetVisible(selectedIndex, out entry))
            {
                NotificationService.MarkRead(entry.Id);
                EnsureFresh();
            }
        }

        private void DismissSelected()
        {
            EnsureFresh();
            if (VisibleRowCount <= 0)
                return;
            NotificationEntry entry;
            if (TryGetVisible(selectedIndex, out entry))
            {
                NotificationService.Dismiss(entry.Id);
                EnsureFresh();
            }
        }

        private static bool IsImportant(NotificationKind kind)
        {
            return kind == NotificationKind.Warning || kind == NotificationKind.Error ||
                   kind == NotificationKind.Security;
        }

        private static Color KindColor(NotificationKind kind)
        {
            if (kind == NotificationKind.Success)
                return Good;
            if (kind == NotificationKind.Warning)
                return Warning;
            if (kind == NotificationKind.Error)
                return Danger;
            if (kind == NotificationKind.Security)
                return Color.FromArgb(170, 128, 224);
            if (kind == NotificationKind.Network)
                return Color.FromArgb(74, 166, 218);
            if (kind == NotificationKind.Storage)
                return Color.FromArgb(106, 179, 140);
            return SystemTheme.Accent;
        }

        private static IconType KindIcon(NotificationKind kind)
        {
            if (kind == NotificationKind.Network)
                return IconType.Network;
            if (kind == NotificationKind.Storage)
                return IconType.DiskManager;
            if (kind == NotificationKind.Error)
                return IconType.Close;
            if (kind == NotificationKind.Security)
                return IconType.Settings;
            return IconType.About;
        }

        private static bool Hit(int px, int py, int x, int y, int width, int height)
        {
            return px >= x && px < x + width && py >= y && py < y + height;
        }
    }
}
