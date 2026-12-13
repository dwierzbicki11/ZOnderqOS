using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Graphics.Fonts;
using Cosmos.Kernel.System.Storage;
using ZonderqOS.GUI.Icons;
using Font = Cosmos.Kernel.System.Graphics.Fonts.Font;

using ZonderqOS.SystemCore;
namespace ZonderqOS.GUI.Apps
{
    public class FileManagerApp : Application
    {
        private readonly Action<string> nanoLauncher;
        private readonly FileManagerView view;
        private readonly List<FileEntry> entries = new List<FileEntry>();
        // Sorted directory snapshot: typing in the filename filter must not
        // re-enumerate a potentially slow FAT32 volume on every keystroke.
        private readonly List<FileEntry> cachedEntries = new List<FileEntry>();
        private bool hasLoadedDirectory;
        // The path represented by cachedEntries can differ from currentPath
        // while NavigateTo is validating a new directory.
        private string loadedDirectoryPath;
        private readonly List<SidebarEntry> sidebarEntries = new List<SidebarEntry>();

        private string currentPath = "/root";
        private string searchText = "";
        private string status = "";
        private int selectedIndex = -1;
        private int scrollIndex;
        private int lastClickIndex = -1;
        private long lastClickTimestamp;
        private int lastClickX, lastClickY;
        private bool contextMenuVisible;
        private int contextMenuSelection = -1;
        private int contextMenuX;
        private int contextMenuY;
        private int dialogMode;
        private string dialogName = "";

        // Extended Beta Sprint 2 & V4 state: Grid/List/Details views, sorting, Back/Forward history,
        // breadcrumbs cache, transfer progress overlay, and rename/delete/properties target metadata.
        private bool listViewMode;
        private FileManagerViewMode viewMode = FileManagerViewMode.Grid;
        private int sortMode; // 0 = Name, 1 = Size, 2 = Type
        private readonly List<string> backHistory = new List<string>(32);
        private readonly List<string> forwardHistory = new List<string>(32);
        private bool suppressHistoryPush;
        private FileEntry modalTargetEntry;
        private string propertiesSummaryLine1 = "";
        private string propertiesSummaryLine2 = "";
        private string propertiesSummaryLine3 = "";
        private string propertiesSummaryLine4 = "";

        // V4 Copy/Move progress overlay state
        private bool transferOverlayVisible;
        private string transferTitle = "";
        private string transferDetail = "";
        private int transferPercent;

        // V4 Zero-allocation interactive breadcrumb layout cache
        private readonly BreadcrumbSegment[] breadcrumbRaw = new BreadcrumbSegment[FileManagerBreadcrumbs.MaxSegments];
        private readonly BreadcrumbSegment[] breadcrumbVisible = new BreadcrumbSegment[FileManagerBreadcrumbs.MaxSegments];
        private readonly int[] breadcrumbX = new int[FileManagerBreadcrumbs.MaxSegments];
        private readonly int[] breadcrumbW = new int[FileManagerBreadcrumbs.MaxSegments];
        private int breadcrumbVisibleCount;
        private string cachedBreadcrumbPath = "";
        private int cachedBreadcrumbWidth = -1;

        internal const int ListHeaderHeight = 24;
        internal const int ListRowHeight = 26;
        internal const int ListRowHeightV4 = 38;
        internal const int DetailsHeaderHeightV4 = 30;
        internal const int DetailsRowHeightV4 = 30;

        internal const int ToolbarTop = 4;
        internal const int ToolbarHeight = 40;
        internal const int ContentTop = 50;
        internal const int FooterHeight = 24;
        internal const int SidebarWidth = 176;
        internal const int TileWidth = 112;
        internal const int TileHeight = 94;
        internal const int TileGap = 6;
        internal const int SidebarSectionHeight = 22;
        internal const int SidebarItemHeight = 36;
        internal const int ContextMenuWidth = 240;
        internal const int ContextMenuItemHeight = 29;
        internal const int ContextMenuItemCount = 7;
        internal const int ContextMenuHeight = ContextMenuItemHeight * ContextMenuItemCount;

        // The menu must remain usable even when the window is resized to its
        // minimum size (320x220, with a 300x170 client view).
        internal int ContextMenuWidthForView => Math.Min(ContextMenuWidth, Math.Max(1, view.Width - 8));
        // A 200px firmware framebuffer can leave a 106px client. Compact
        // rows to a 9px glyph instead of overflowing the footer with a
        // forced 16px minimum. Below that size, do not open an invisible menu.
        internal bool CanShowContextMenu => view.Width >= 32 &&
            view.Height >= FooterHeight + 12 + 9 * ContextMenuItemCount;
        internal int ContextMenuItemHeightForView =>
            Math.Max(9, Math.Min(ContextMenuItemHeight,
                (view.Height - FooterHeight - 12) / ContextMenuItemCount));
        internal int ContextMenuHeightForView => ContextMenuItemHeightForView * ContextMenuItemCount;

        // Shared grid geometry for painting, hit-testing, keyboard navigation
        // and scrolling. A two-pixel disagreement can hide a clickable column.
        // A 240px framebuffer leaves a 220px client. The fixed 176px
        // sidebar used to paint the file grid outside that client, making
        // files inaccessible. Collapse it below 220px, otherwise shrink it
        // just enough to preserve one full 112px file tile.
        internal int SidebarWidthForView => view.Width < 220
            ? 0 : Math.Min(SidebarWidth, view.Width - TileWidth - 12);
        // Four 36px buttons spaced 42px apart; hide any that would
        // cross the client boundary and share this count with hit-testing.
        // Guard the negative range explicitly: C# integer division rounds
        // toward zero, so (43 - 44) / 42 + 1 would incorrectly draw a button.
        internal int ToolbarButtonCountForView => view.Width < 44 || view.Height < 44 ? 0 :
            Math.Min(4, (view.Width - 44) / 42 + 1);
        // A client narrower than the 12px chrome inset has no drawable grid.
        // Returning a fake 1px width would paint outside the framebuffer.
        internal int GridWidthForView => Math.Max(0, view.Width - SidebarWidthForView - 12);
        // Do not invent a 40px grid when the client is shorter than the
        // toolbar + footer. A 200x200 framebuffer can leave only 24px.
        internal int GridHeightForView => Math.Max(0, view.Height - FooterHeight - ContentTop - 8);
        // Use a final partial row only when >=40px is available. Compact
        // tiles fit inside that space; smaller fragments stay noninteractive.
        internal const int MinPartialTileHeight = 40;
        internal int GridRowsForView => GridWidthForView <= 0 || GridHeightForView < MinPartialTileHeight ? 0 :
            (int)Math.Max(1L, ((long)GridHeightForView + TileHeight + TileGap - MinPartialTileHeight) /
                (TileHeight + TileGap));

        // Use the authenticated user's real home, not /root for every login.
        // UserManager returns /root for unknown accounts; do not treat that
        // fallback as a non-root user's home or expose a misleading shortcut.
        private static string ResolveSessionHome()
        {
            if (!SecurityContext.IsAuthenticated ||
                string.IsNullOrEmpty(SecurityContext.CurrentUser))
                return "/";

            if (SecurityContext.CurrentUser == "root")
                return "/root";

            // Home-directory lookup itself can fail while account metadata
            // is on a removed or failing disk. Keep all filesystem-dependent
            // operations inside the same fail-closed boundary.
            try
            {
                string home = UserManager.GetHomeDirectory(SecurityContext.CurrentUser);
                if (!FileClipboard.IsSafeAbsolutePath(home) || home == "/root" ||
                    !Directory.Exists(home))
                    return "/";

                string normalizedHome = home.TrimEnd('/', '\\');
                return normalizedHome.Length == 0 ? "/" : normalizedHome;
            }
            catch (Exception)
            {
                return "/";
            }
        }

        public FileManagerApp(int x, int y, Action<string> openFile) : base("File Manager")
        {
            nanoLauncher = openFile;
            ZonderqOS.Storage.VolumeMountEngine.EnsureClipboardHooksBound();
            currentPath = ResolveSessionHome();
            Window = new Window(x, y, 1240, 680, "ZonderqOS File Manager");
            Window.CloseAction = Close;
            // The first frame may be rendered before Update() runs.
            // Initialize the client to the already-constrained Window size,
            // otherwise an 800px view can spill outside a 320px desktop.
            view = new FileManagerView(10, 40,
                Math.Max(1, Window.Width - 20), Math.Max(1, Window.Height - 50), this);
            Window.AddChild(view);
            RebuildSidebar();
            Refresh();
        }

        public FileManagerApp(int x, int y, Action<string> openFile, string initialPath) : this(x, y, openFile)
        {
            if (!string.IsNullOrWhiteSpace(initialPath) &&
                FileClipboard.IsSafeAbsolutePath(initialPath) &&
                OptionalDirectoryExists(initialPath))
            {
                NavigateTo(initialPath);
            }
        }

        public override void Close()
        {
            entries.Clear();
            cachedEntries.Clear();
            sidebarEntries.Clear();
            base.Close();
        }

        // Alt+F4 dismisses the File Manager's own modal UI before closing
        // its window. Never lose a pending filename or activate a hidden
        // context-menu action as a side effect of the global shortcut.
        public bool DismissTransientUi()
        {
            if (dialogMode != 0)
            {
                dialogMode = 0;
                dialogName = "";
                status = "Cancelled";
                ResetClickSequence();
                return true;
            }

            if (contextMenuVisible)
            {
                contextMenuVisible = false;
                contextMenuSelection = -1;
                ResetClickSequence();
                return true;
            }

            return false;
        }

        public override void Update()
        {
            // A first click after switching back from another window is not
            // the second click of an old File Manager double-click.
            if (!Window.IsActive)
            {
                ResetClickSequence();
                // A menu from a background File Manager must not linger when
                // the user switches windows with Alt+Tab or the taskbar.
                contextMenuVisible = false;
                // A hidden menu must not retain its keyboard highlight when
                // focus returns: the next context invocation starts neutral.
                contextMenuSelection = -1;
            }

            SyncViewGeometry();
        }

        private void SyncViewGeometry()
        {
            // Snapshot before reflow: Window.MoveTo also moves child widgets.
            // Capturing after it would miss a display-induced window move and
            // preserve an obsolete file double-click anchor.
            int previousViewX = view.X;
            int previousViewY = view.Y;
            int previousViewWidth = view.Width;
            int previousViewHeight = view.Height;
            // Keyboard input may be the first event after a resolution change.
            // Reflow the owning window BEFORE measuring its client; otherwise
            // Enter/Ctrl+V can use stale tile geometry from the old display.
            Window.EnsureDesktopBounds();
            view.X = Window.X + 10;
            view.Y = Window.Y + 40;
            view.Width = Math.Max(1, Window.Width - 20);
            view.Height = Math.Max(1, Window.Height - 50);

            // Moving the window invalidates screen-space double-click anchors.
            // Even a small titlebar drag must not turn a later file click
            // into an accidental open on the same tile index.
            if (view.X != previousViewX || view.Y != previousViewY)
                ResetClickSequence();

            // Recalculate visible rows/columns only when the client size
            // changes. A selected file must not disappear after shrinking,
            // and a larger window must not show an empty scrolled page.
            if (view.Width != previousViewWidth || view.Height != previousViewHeight)
            {
                // A click before a resize must not complete a double-click
                // on a different tile occupying the same index afterward.
                ResetClickSequence();
                EnsureSelectionVisible();
            }

            // A filename editor needs at least a visible 48x18 input
            // field (64x66 client including dialog insets). After a display
            // shrink, do not keep an invisible modal that still accepts Enter
            // and can create a file without showing its name.
            if (dialogMode != 0 && (view.Width < 64 || view.Height < 66))
            {
                dialogMode = 0;
                dialogName = "";
                status = "Create cancelled: window too small";
                ResetClickSequence();
            }

            // The menu may have been opened before a window resize. Refit
            // its origin to the current client area so it remains clickable.
            // The compact context menu can remain visible for Refresh/Go up
            // even if no file tile fits. A pending creation dialog, however,
            // must not accept Enter after the destination grid disappears.
            if (dialogMode != 0 && GridRowsForView == 0)
            {
                dialogMode = 0;
                dialogName = "";
                status = "Create cancelled: destination not visible";
                ResetClickSequence();
            }
            if (contextMenuVisible && !CanShowContextMenu)
            {
                // A resize can dismiss the menu without a mouse/key event.
                // Invalidate its click anchor before the next tile press.
                contextMenuVisible = false;
                contextMenuSelection = -1;
                ResetClickSequence();
            }
            if (contextMenuVisible)
            {
                contextMenuX = Math.Max(4, Math.Min(contextMenuX,
                    view.Width - ContextMenuWidthForView - 4));
                contextMenuY = Math.Max(4, Math.Min(contextMenuY,
                    view.Height - ContextMenuHeightForView - FooterHeight - 4));
            }
        }

        public override void HandleMouse(int x, int y, bool clicked, bool wasClicked)
        {
            HandleMouse(x, y, clicked, wasClicked, false, false);
        }

        public override void HandleMouse(int mouseX, int mouseY, bool left, bool oldLeft, bool right, bool oldRight)
        {
            // A mode change or an external move may precede this input frame.
            // Refit modal menus before interpreting their screen-space hitboxes.
            SyncViewGeometry();
            int x = mouseX - view.X;
            int y = mouseY - view.Y;

            // The context menu owns the next press, even outside its bounds.
            // Consume dismissal before Window.HandleMouse: otherwise a click
            // on the titlebar can close the window, or a click on the sidebar
            // can mount/unmount a volume hidden beneath the menu.
            // Right-button ownership wins over any fresh left press, even
            // if right was already held on a previous frame. A chord must
            // never execute Copy/Cut/Paste/New from the context menu.
            if (right && dialogMode == 0 && contextMenuVisible)
            {
                if (!oldRight || (left && !oldLeft))
                {
                    contextMenuVisible = false;
                    contextMenuSelection = -1;
                    ResetClickSequence();
                }
                return;
            }
            if (left && !oldLeft && dialogMode == 0 && contextMenuVisible)
            {
                if (ContextClick(x, y))
                    return;
                contextMenuVisible = false;
                contextMenuSelection = -1;
                ResetClickSequence();
                return;
            }
            // Do not forward a held left button to Window.HandleMouse while
            // the context menu is open. An interrupted title-bar drag or
            // resize must not resume behind Copy/Cut/Paste.
            if (left && dialogMode == 0 && contextMenuVisible)
                return;

            // The create-file/folder dialog is modal. In particular, a
            // click on the caption close/minimize controls must not dismiss
            // the owning window while the filename editor is active.
            if (dialogMode != 0)
            {
                if ((left && !oldLeft) || (right && !oldRight))
                    ResetClickSequence();
                return;
            }

            // A right-button hold must never turn a fresh left press into a
            // volume mount/unmount, toolbar action or file double-click.
            // This includes a chord begun before any context menu is open.
            // Consume it before Window.HandleMouse can drag/close the window.
            if (right && left)
            {
                ResetClickSequence();
                return;
            }

            Window.HandleMouse(mouseX, mouseY, left, oldLeft);
            if (!Window.Visible || Window.IsMinimized || !IsRunning)
                return;

            // Window.HandleMouse can move or resize the window immediately.
            // Never dispatch a file/sidebar/toolbar click using the previous
            // frame's client origin or dimensions.
            SyncViewGeometry();
            x = mouseX - view.X;
            y = mouseY - view.Y;
            if (x < 0 || y < 0 || x >= view.Width || y >= view.Height)
            {
                if (left && !oldLeft)
                    ResetClickSequence();
                return;
            }

            int contentBottom = view.Height - FooterHeight - 8;

            if (right && !oldRight)
            {
                // A context click is not part of a left-button double-click.
                ResetClickSequence();
                if (dialogMode != 0)
                    return;

                if (SidebarWidthForView > 0 && x < SidebarWidthForView + 4 && y >= ContentTop && y < contentBottom)
                {
                    SidebarRightClick(x, y);
                    return;
                }

                if (x >= SidebarWidthForView + 6 && y >= ContentTop && y < contentBottom)
                {
                    if (!CanShowContextMenu)
                    {
                        status = "Enlarge window for context menu";
                        return;
                    }
                    selectedIndex = HitEntryIndex(x, y);
                    // A fixed sidebar offset used to push the 240px menu off the
                    // right edge of narrow windows. Prefer viewport bounds.
                    contextMenuX = Math.Max(4, Math.Min(x, view.Width - ContextMenuWidthForView - 4));
                    contextMenuY = Math.Max(4, Math.Min(y,
                        view.Height - ContextMenuHeightForView - FooterHeight - 4));
                    contextMenuSelection = -1;
                    contextMenuVisible = true;
                    return;
                }
            }

            if (!left || oldLeft || dialogMode != 0)
                return;

            if (y >= ToolbarTop && y < ToolbarTop + ToolbarHeight)
            {
                // Blank toolbar chrome also breaks an earlier tile click.
                // Otherwise the next file click could open a stale selection.
                ResetClickSequence();
                // The toolbar background extends beyond the painted 30px
                // buttons. Only their actual Y+7..Y+37 rectangles may
                // navigate or refresh a filesystem; blank chrome is inert.
                if (y >= 7 && y < 37)
                    Toolbar(x);
                return;
            }

            if (y < ContentTop || y >= contentBottom)
            {
                ResetClickSequence();
                return;
            }

            if (SidebarWidthForView > 0 && x < SidebarWidthForView + 4)
            {
                SidebarClick(x, y);
                return;
            }

            int gridLeft = SidebarWidthForView + 8;
            int cmdOffset = FileManagerViewLayout.GetCommandBarOffset(GridWidthForView, GridHeightForView);
            if (cmdOffset > 0 && x >= gridLeft && y >= ContentTop && y < ContentTop + FileManagerViewLayout.CommandBarHeightV4)
            {
                ResetClickSequence();
                HandleCommandBarClick(x - gridLeft, y - ContentTop);
                return;
            }

            FileManagerInspectorMetrics inspector = FileManagerViewLayout.ComputeInspector(
                gridLeft, GridWidthForView, view.Width, view.Height);
            if (inspector.Visible && x >= inspector.X && y >= ContentTop + cmdOffset)
            {
                ResetClickSequence();
                HandleInspectorClick(x - inspector.X, y - (ContentTop + cmdOffset));
                return;
            }

            if (viewMode == FileManagerViewMode.Details && x >= gridLeft &&
                x < gridLeft + inspector.ContentWidth &&
                y >= ContentTop + cmdOffset &&
                y < ContentTop + cmdOffset + DetailsHeaderHeightV4)
            {
                ResetClickSequence();
                HandleDetailsHeaderClick(x - gridLeft, inspector.ContentWidth);
                return;
            }

            int index = HitEntryIndex(x, y);
            if (index < 0 || index >= entries.Count)
            {
                selectedIndex = -1;
                ResetClickSequence();
                return;
            }

            long now = Stopwatch.GetTimestamp();
            long elapsed = now - lastClickTimestamp;
            if (selectedIndex == index && lastClickIndex == index &&
                lastClickTimestamp > 0 && elapsed >= 0 &&
                elapsed <= Stopwatch.Frequency / 2 &&
                System.Math.Abs((long)mouseX - lastClickX) <= 12 &&
                System.Math.Abs((long)mouseY - lastClickY) <= 12)
            {
                // Clear the old click before opening: navigating to a new
                // directory must not turn the next single click on the same
                // tile index into a second double-click.
                ResetClickSequence();
                OpenEntry(index);
            }
            else
            {
                selectedIndex = index;
                lastClickIndex = index;
                lastClickTimestamp = now;
                lastClickX = mouseX;
                lastClickY = mouseY;
            }

            EnsureSelectionVisible();
        }

        private void ResetClickSequence()
        {
            lastClickIndex = -1;
            lastClickTimestamp = 0;
        }

        private int HitEntryIndex(int x, int y)
        {
            int contentBottom = view.Height - FooterHeight - 8;
            if (GridRowsForView == 0 ||
                x < SidebarWidthForView + 8 || y < ContentTop || y >= contentBottom)
                return -1;

            int gridLeft = SidebarWidthForView + 8;
            int columns = Columns();
            int relativeX = x - gridLeft;
            int relativeY = y - ContentTop;
            int strideX = TileWidth + TileGap;
            int strideY = TileHeight + TileGap;
            // On very small firmware framebuffers, the grid may be shorter
            // than a full tile. On larger windows its last partial row may
            // be deliberately omitted by Grid(). A broad content-area test
            // alone must not make those unpainted pixels clickable.
            if (relativeX < 0 || relativeX >= GridWidthForView ||
                relativeY < 0 || relativeY >= GridHeightForView)
                return -1;

            int cmdOffset = FileManagerViewLayout.GetCommandBarOffset(GridWidthForView, GridHeightForView);
            FileManagerInspectorMetrics inspector = FileManagerViewLayout.ComputeInspector(
                gridLeft, GridWidthForView, view.Width, view.Height);
            int activeContentW = inspector.Visible ? inspector.ContentWidth : GridWidthForView;
            if (relativeX >= activeContentW)
                return -1;

            int filesRelY = relativeY - cmdOffset;
            int filesHeight = GridHeightForView - cmdOffset;
            if (filesRelY < 0 || filesHeight < MinPartialTileHeight)
                return -1;

            if (viewMode == FileManagerViewMode.Details)
            {
                if (filesRelY < DetailsHeaderHeightV4)
                    return -1;
                int detRow = (filesRelY - DetailsHeaderHeightV4) / DetailsRowHeightV4;
                int maxDetRows = Math.Max(1, (filesHeight - DetailsHeaderHeightV4) / DetailsRowHeightV4);
                if (detRow < 0 || detRow >= maxDetRows)
                    return -1;
                long detIndex = (long)scrollIndex + detRow;
                return detIndex >= 0 && detIndex < entries.Count ? (int)detIndex : -1;
            }
            if (listViewMode)
            {
                int rowH = filesHeight >= 140 ? ListRowHeightV4 : ListRowHeight;
                int hdrH = filesHeight >= 140 ? 6 : ListHeaderHeight;
                if (filesRelY < hdrH)
                    return -1;
                int listRow = (filesRelY - hdrH) / rowH;
                int maxListRows = Math.Max(1, (filesHeight - hdrH) / rowH);
                if (listRow < 0 || listRow >= maxListRows)
                    return -1;
                long listIndex = (long)scrollIndex + listRow;
                return listIndex >= 0 && listIndex < entries.Count ? (int)listIndex : -1;
            }

            columns = Math.Max(1, (activeContentW + TileGap) / strideX);
            int col = relativeX / strideX;
            int row = filesRelY / strideY;
            // Grid() paints only rows that have >=40px of space. Any
            // smaller trailing fragment is deliberately noninteractive.
            int visibleRows = GridRowsForView;
            if (cmdOffset > 0)
            {
                visibleRows = Math.Min(visibleRows,
                    (int)Math.Max(1L, ((long)filesHeight + TileHeight + TileGap - MinPartialTileHeight) / strideY));
            }

            if (col < 0 || col >= columns || row < 0 || row >= visibleRows)
                return -1;
            if (relativeX % strideX >= TileWidth || filesRelY % strideY >= TileHeight)
                return -1;

            // Hit testing must use the same bounded tile index as rendering.
            // Large scroll offsets or unusual display modes must not wrap an
            // off-screen tile back onto an unrelated entry.
            long index = (long)scrollIndex + (long)row * columns + col;
            return index >= 0 && index < entries.Count ? (int)index : -1;
        }

        private bool ContextClick(int x, int y)
        {
            if (x < contextMenuX || x >= contextMenuX + ContextMenuWidthForView ||
                y < contextMenuY || y >= contextMenuY + ContextMenuHeightForView)
                return false;

            int item = (y - contextMenuY) / ContextMenuItemHeightForView;
            ExecuteContextAction(item);
            return true;
        }

        private bool ContextActionEnabled(int item)
        {
            // At 99-121px of client height the compact menu still fits,
            // but the file grid has no paintable rows. Only read-only
            // navigation/refresh may be offered until the view grows.
            if (GridRowsForView == 0 && item >= 0 && item <= 4)
                return false;
            if (item == 0 || item == 1)
                return selectedIndex >= 0 && selectedIndex < entries.Count;
            if (item == 2)
                return FileClipboard.HasItem;
            return item >= 3 && item < ContextMenuItemCount;
        }

        private void ExecuteContextAction(int item)
        {
            contextMenuVisible = false;
            contextMenuSelection = -1;
            // Context actions may move, create or refresh tiles. A pending
            // mouse click must never complete a double-click on their new
            // positions, including when the chosen action is disabled.
            ResetClickSequence();
            // A visually disabled menu item must never perform an action.
            if (!ContextActionEnabled(item))
                return;

            if (item == 0)
                CopySelected(false);
            else if (item == 1)
                CopySelected(true);
            else if (item == 2)
                PasteClipboard();
            else if (item == 3)
                BeginCreate(1);
            else if (item == 4)
                BeginCreate(2);
            else if (item == 5)
                RefreshAll();
            else if (item == 6)
                GoUp();
        }

        private void Toolbar(int x)
        {
            ResetClickSequence();
            // Match the painted 36px controls at x=8,50,92,134 exactly.
            // The old broad x<42/84/... hit boxes also activated controls
            // from their unpainted margins, including hidden buttons on a
            // narrow framebuffer.
            if (x < 8)
                return;
            int offset = x - 8;
            int button = offset / 42;
            if (button >= ToolbarButtonCountForView || offset % 42 >= 36)
            {
                if (x >= 180)
                    HandleToolbarPathBarChips(x);
                return;
            }

            if (button == 0)
                GoUp();
            else if (button == 1)
                NavigateTo(ResolveSessionHome());
            else if (button == 2)
                RefreshAll();
            else if (button == 3)
            {
                searchText = "";
                ApplySearchFilter();
                status = "Search cleared";
            }
        }

        private void SidebarClick(int x, int y)
        {
            ResetClickSequence();
            SidebarEntry entry = GetSidebarEntryAt(y);
            if (entry == null || entry.IsSection)
                return;

            if (entry.IsVolume)
            {
                // Only the painted 20x22 M/U button may change mount state.
                // Clicking its label or the neighboring padding must never
                // detach a FAT32 volume (or implicitly mount a new one).
                if (entry.PartitionIndex > 0 && IsVolumeActionHit(entry, x, y))
                {
                    if (entry.IsMounted)
                        UnmountVolume(entry);
                    else
                        MountVolume(entry, false);
                    return;
                }

                if (entry.IsMounted && !string.IsNullOrEmpty(entry.Path))
                {
                    NavigateTo(entry.Path);
                    return;
                }

                if (entry.PartitionIndex > 0)
                {
                    status = "Use the M button to mount " + entry.Label;
                    return;
                }
            }

            if (entry.Navigable && !string.IsNullOrEmpty(entry.Path))
            {
                NavigateTo(entry.Path);
                return;
            }

            status = string.IsNullOrEmpty(entry.Detail)
                ? entry.Label
                : entry.Label + ": " + entry.Detail;
        }

        private bool IsVolumeActionHit(SidebarEntry target, int x, int y)
        {
            // Match RenderSidebar: sidebar origin X+4, action at width-27,
            // button Y+7, 20x22. Reject padding and clipped rows.
            int actionLeft = 4 + SidebarWidthForView - 27;
            if (x < actionLeft || x >= actionLeft + 20)
                return false;

            int rowY = ContentTop + 8;
            int sidebarBottom = ContentTop + GridHeightForView;
            for (int i = 0; i < sidebarEntries.Count; i++)
            {
                SidebarEntry entry = sidebarEntries[i];
                int rowHeight = entry.IsSection ? SidebarSectionHeight : SidebarItemHeight;
                if (rowY + rowHeight > sidebarBottom)
                    break;
                if (entry == target)
                    return entry.IsVolume && entry.PartitionIndex > 0 &&
                        y >= rowY + 7 && y < rowY + 29;
                rowY += rowHeight;
            }
            return false;
        }

        private void SidebarRightClick(int x, int y)
        {
            SidebarEntry entry = GetSidebarEntryAt(y);
            if (entry == null || !entry.IsVolume || entry.PartitionIndex <= 0)
                return;

            // Right-click is informational, not a destructive mount toggle.
            // A stray context click must never unmount an open FAT32 volume.
            // Explicit left-click on the M/U control remains available.
            status = entry.IsMounted
                ? "Mounted: " + (string.IsNullOrEmpty(entry.Path) ? entry.Label : entry.Path) +
                    " (use U button to unmount)"
                : "Not mounted: " + entry.Label + " (use M button to mount)";
        }

        private SidebarEntry GetSidebarEntryAt(int y)
        {
            // When the sidebar is collapsed, no invisible volume action
            // may be hit-tested from the blank left client margin.
            if (SidebarWidthForView <= 0)
                return null;

            // Match FileManagerView.RenderSidebar's fully-visible row limit.
            // A partially clipped volume row must not be clickable when the
            // window is shrunk, especially for mount/unmount actions.
            int sidebarBottom = ContentTop + GridHeightForView;
            int itemY = ContentTop + 8;
            for (int i = 0; i < sidebarEntries.Count; i++)
            {
                SidebarEntry entry = sidebarEntries[i];
                int height = entry.IsSection ? SidebarSectionHeight : SidebarItemHeight;
                if (itemY + height > sidebarBottom)
                    break;
                if (y >= itemY && y < itemY + height)
                    return entry;

                itemY += height;
            }

            return null;
        }

        private void MountVolume(SidebarEntry entry, bool openAfterMount)
        {
            if (entry == null || !entry.IsVolume || entry.PartitionIndex <= 0)
                return;

            string mountPoint;
            string error;
            if (!StorageMountManager.TryMount(entry.PartitionIndex, out mountPoint, out error))
            {
                status = "Mount error: " + (string.IsNullOrEmpty(error) ? "unknown error" : error);
                RebuildSidebar();
                return;
            }

            status = "Mounted Partition " + entry.PartitionIndex + " at " + mountPoint;
            RebuildSidebar();

            if (openAfterMount)
                NavigateTo(mountPoint);
            else
                RefreshKeepStatus();
        }

        private void UnmountVolume(SidebarEntry entry)
        {
            if (entry == null || !entry.IsVolume || entry.PartitionIndex <= 0)
                return;

            string mountPoint = StorageMountManager.GetMountPoint(entry.PartitionIndex);
            bool viewingVolume = !string.IsNullOrEmpty(mountPoint) &&
                IsInsidePath(currentPath, mountPoint);

            string error;
            if (!StorageMountManager.TryUnmount(entry.PartitionIndex, out error))
            {
                status = "Unmount error: " + (string.IsNullOrEmpty(error) ? "unknown error" : error);
                RebuildSidebar();
                RefreshKeepStatus();
                return;
            }

            // The detach has succeeded. A stale cached listing must never
            // remain interactive if BOTH the home and root fallback scans fail
            // (for example, during a simultaneous storage error). Clear only
            // snapshots of the detached volume; unrelated directories retain
            // their selection and cached view on a transient refresh failure.
            if (viewingVolume)
            {
                entries.Clear();
                cachedEntries.Clear();
                hasLoadedDirectory = false;
                loadedDirectoryPath = null;
                selectedIndex = -1;
                scrollIndex = 0;
                contextMenuVisible = false;
                contextMenuSelection = -1;
                ResetClickSequence();
                // /root is not guaranteed to exist on every disk-backed boot.
                string home = ResolveSessionHome();
                // The volume is already detached: probing the home directory
                // may itself throw on a failing filesystem. Fall back to root
                // without leaving the GUI in an exception state.
                bool homeAvailable = false;
                try
                {
                    homeAvailable = Directory.Exists(home);
                }
                catch (Exception)
                {
                    homeAvailable = false;
                }
                currentPath = homeAvailable ? home : "/";
                searchText = "";
            }

            string unmountStatus = "Unmounted Partition " + entry.PartitionIndex;
            status = unmountStatus;
            RebuildSidebar();
            if (!RefreshInternal(unmountStatus) && viewingVolume && currentPath != "/")
            {
                // A disappearing home directory must not strand the file
                // manager on a detached volume. Root is the safe fallback;
                // never attempt to remount or write to the removed device.
                currentPath = "/";
                RefreshInternal(unmountStatus);
            }
        }

        private static bool IsInsidePath(string path, string root)
        {
            if (!FileClipboard.IsSafeAbsolutePath(path) ||
                !FileClipboard.IsSafeAbsolutePath(root))
                return false;
            if (path == root)
                return true;
            if (root == "/")
                return false;
            return path.StartsWith(root + "/", StringComparison.Ordinal);
        }

        private static bool CanReadInSession(string path)
        {
            if (!SecurityContext.IsAuthenticated ||
                string.IsNullOrEmpty(SecurityContext.CurrentUser) ||
                !FileClipboard.IsSafeAbsolutePath(path))
                return false;

            // ACL metadata may be unavailable after FAT32 removal or a
            // partially failed permission-store read. Never turn that error
            // into permission to reuse filenames from a cached directory.
            try
            {
                return PermissionManager.CanRead(path, SecurityContext.CurrentUser);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void NavigateTo(string path)
        {
            // Keep the old location if a filesystem or ACL operation throws
            // after the destination has been assigned. A failed navigation
            // must not leave the path bar pointing at a different directory
            // from the last successfully loaded snapshot.
            string previousPath = currentPath;
            string previousSearch = searchText;
            try
            {
                if (!CanReadInSession(path))
                {
                    if (string.Equals(path, currentPath, StringComparison.Ordinal))
                        ClearDeniedListing();
                    status = "Permission denied: cannot open folder";
                    return;
                }

                if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
                {
                    status = "Location unavailable";
                    return;
                }

                // Do not strand the user in an unreadable directory. A failed
                // scan must leave both the old path and its cached listing intact.
                currentPath = path.Replace('\\', '/');
                searchText = "";
                if (!RefreshInternal(""))
                {
                    currentPath = previousPath;
                    searchText = previousSearch;
                }
                else
                {
                    RecordNavigationHistory(previousPath, currentPath);
                }
            }
            catch (Exception ex)
            {
                currentPath = previousPath;
                searchText = previousSearch;
                status = "Navigation error: " + ex.Message;
            }
        }

        private int scrollRemainder;

        /// <summary>Mouse wheel: scrolls the file view by whole rows without moving the selection.</summary>
        public override void HandleScroll(int mouseX, int mouseY, int delta)
        {
            if (contextMenuVisible)
                return;
            int cols = Columns();
            int rows = GridRowsForView;
            if (cols < 1 || rows < 1 || entries.Count == 0)
                return;

            int rowSteps = ScrollInput.ToSteps(delta, cols == 1 ? 3 : 1, ref scrollRemainder);
            if (rowSteps == 0)
                return;

            int lastRow = (entries.Count - 1) / cols;
            long maxScroll = Math.Max(0L, ((long)lastRow - rows + 1) * cols);
            long next = (long)scrollIndex + (long)rowSteps * cols;
            next = Math.Max(0L, Math.Min(maxScroll, next));
            scrollIndex = (int)(next - next % cols);
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            // A display-mode change or resize may precede the next Update().
            // Refit the client before keyboard selection, Enter and clipboard
            // shortcuts so hidden tiles cannot be acted on through stale bounds.
            SyncViewGeometry();
            // A modified Enter must not create files; modifier shortcuts must
            // never leak into the filename editor or a modal context menu.
            bool modified = (key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) != 0;
            if (dialogMode != 0)
            {
                if (key.Key == ConsoleKeyEx.Escape)
                {
                    dialogMode = 0;
                    dialogName = "";
                    status = "Cancelled";
                    ResetClickSequence();
                    return;
                }

                if (modified)
                    return;

                if ((key.Key == ConsoleKeyEx.Enter || key.Key == ConsoleKeyEx.NumEnter) &&
                    key.Modifiers == 0)
                {
                    if (dialogMode >= 3)
                    {
                        FinishExtendedDialog();
                        return;
                    }
                    FinishCreate();
                    return;
                }

                if (dialogMode >= 4)
                    return;

                if (key.Key == ConsoleKeyEx.Backspace)
                {
                    if (dialogName.Length > 0)
                        dialogName = dialogName.Substring(0, dialogName.Length - 1);
                    return;
                }

                if (key.KeyChar != '\0' && !char.IsControl(key.KeyChar) &&
                    (key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) == 0 &&
                    dialogName.Length < 64)
                    dialogName += key.KeyChar;
                return;
            }

            // Navigate the open context menu with the keyboard, skipping
            // disabled Copy/Cut/Paste rows. Enter uses the same action path
            // as a mouse click; Escape still dismisses without side effects.
            if (contextMenuVisible)
            {
                if (key.Key == ConsoleKeyEx.Escape)
                {
                    contextMenuVisible = false;
                    contextMenuSelection = -1;
                    // Keyboard dismissal must cancel the click anchor just
                    // like dismissal by mouse or loss of window focus.
                    ResetClickSequence();
                    return;
                }

                // A context menu is modal: no typing into the search filter,
                // navigation, refresh or clipboard writes behind the overlay.
                if (modified)
                    return;

                if (key.Key == ConsoleKeyEx.UpArrow || key.Key == ConsoleKeyEx.DownArrow)
                {
                    int direction = key.Key == ConsoleKeyEx.UpArrow ? -1 : 1;
                    int candidate = contextMenuSelection;
                    for (int attempt = 0; attempt < ContextMenuItemCount; attempt++)
                    {
                        candidate = candidate < 0
                            ? (direction > 0 ? 0 : ContextMenuItemCount - 1)
                            : (candidate + direction + ContextMenuItemCount) % ContextMenuItemCount;
                        if (ContextActionEnabled(candidate))
                        {
                            contextMenuSelection = candidate;
                            break;
                        }
                    }
                    return;
                }

                if ((key.Key == ConsoleKeyEx.Enter || key.Key == ConsoleKeyEx.NumEnter) &&
                    key.Modifiers == 0)
                {
                    if (contextMenuSelection >= 0)
                        ExecuteContextAction(contextMenuSelection);
                    return;
                }

                return;
            }

            // Ctrl+C/X/V are file actions, but Ctrl+Alt combinations
            // belong to the global desktop shortcut layer.
            bool control = (key.Modifiers & ConsoleModifiers.Control) != 0 &&
                (key.Modifiers & (ConsoleModifiers.Alt | ConsoleModifiers.Shift)) == 0;
            if (control)
            {
                if (key.Key == ConsoleKeyEx.C)
                {
                    CopySelected(false);
                    return;
                }
                if (key.Key == ConsoleKeyEx.X)
                {
                    CopySelected(true);
                    return;
                }
                if (key.Key == ConsoleKeyEx.V)
                {
                    PasteClipboard();
                    return;
                }
                if (key.Key == ConsoleKeyEx.L)
                {
                    ToggleViewMode();
                    return;
                }
                if (key.Key == ConsoleKeyEx.S)
                {
                    CycleSortMode();
                    return;
                }
                if (key.Key == ConsoleKeyEx.R)
                {
                    BeginRenameSelected();
                    return;
                }
                if (key.Key == ConsoleKeyEx.D)
                {
                    BeginDeleteSelected();
                    return;
                }
                if (key.Key == ConsoleKeyEx.I)
                {
                    ShowSelectedProperties();
                    return;
                }
                if (key.Key == ConsoleKeyEx.B)
                {
                    GoBack();
                    return;
                }
                if (key.Key == ConsoleKeyEx.N)
                {
                    GoForward();
                    return;
                }
                if (key.Key == ConsoleKeyEx.D1)
                {
                    SetViewMode(FileManagerViewMode.Grid);
                    return;
                }
                if (key.Key == ConsoleKeyEx.D2)
                {
                    SetViewMode(FileManagerViewMode.List);
                    return;
                }
                if (key.Key == ConsoleKeyEx.D3)
                {
                    SetViewMode(FileManagerViewMode.Details);
                    return;
                }
            }

            if (HandleAltNavigationShortcut(key))
                return;

            if (modified)
                return;

            if (key.Key == ConsoleKeyEx.Escape)
            {
                // The context-menu Escape path returned above, so this
                // branch handles the filename filter or window itself.
                // Escape clears an active filename filter before closing the
                // entire file manager. Keep the user in the current folder.
                if (searchText.Length > 0)
                {
                    searchText = "";
                    ApplySearchFilter();
                    return;
                }

                Close();
                return;
            }

            if (key.Key == ConsoleKeyEx.Backspace)
            {
                // Backspace edits the live filename filter first. Without this,
                // a typo unexpectedly navigated to the parent directory.
                if (searchText.Length > 0)
                {
                    searchText = searchText.Substring(0, searchText.Length - 1);
                    ApplySearchFilter();
                }
                else
                {
                    GoUp();
                }
                return;
            }

            // Keyboard selection changes invalidate a pending mouse double-click.
            // Otherwise a later single click at the same tile index can open
            // a file unexpectedly after arrow/Home/End/Page navigation.
            if (key.Key == ConsoleKeyEx.LeftArrow || key.Key == ConsoleKeyEx.RightArrow ||
                key.Key == ConsoleKeyEx.UpArrow || key.Key == ConsoleKeyEx.DownArrow ||
                key.Key == ConsoleKeyEx.Home || key.Key == ConsoleKeyEx.End ||
                key.Key == ConsoleKeyEx.PageUp || key.Key == ConsoleKeyEx.PageDown)
                ResetClickSequence();

            if (key.Key == ConsoleKeyEx.LeftArrow)
            {
                Select(-1);
                return;
            }

            if (key.Key == ConsoleKeyEx.RightArrow)
            {
                Select(1);
                return;
            }

            if (key.Key == ConsoleKeyEx.UpArrow)
            {
                Select(listViewMode ? -1 : -Columns());
                return;
            }

            if (key.Key == ConsoleKeyEx.DownArrow)
            {
                Select(listViewMode ? 1 : Columns());
                return;
            }

            if (key.Key == ConsoleKeyEx.Home)
            {
                SelectBoundary(false);
                return;
            }

            if (key.Key == ConsoleKeyEx.End)
            {
                SelectBoundary(true);
                return;
            }

            if (key.Key == ConsoleKeyEx.PageUp)
            {
                SelectPage(-1);
                return;
            }

            if (key.Key == ConsoleKeyEx.PageDown)
            {
                SelectPage(1);
                return;
            }

            if ((key.Key == ConsoleKeyEx.Enter || key.Key == ConsoleKeyEx.NumEnter) &&
                    key.Modifiers == 0)
            {
                ResetClickSequence();
                if (selectedIndex >= 0)
                    OpenEntry(selectedIndex);
                return;
            }

            if (key.Key == ConsoleKeyEx.F5)
            {
                RefreshAll();
                return;
            }

            if (key.Key == ConsoleKeyEx.F2)
            {
                BeginRenameSelected();
                return;
            }

            if (key.Key == ConsoleKeyEx.F3)
            {
                ToggleViewMode();
                return;
            }

            if (key.Key == ConsoleKeyEx.F4)
            {
                ShowSelectedProperties();
                return;
            }

            if (key.Key == ConsoleKeyEx.F6)
            {
                CycleSortMode();
                return;
            }

            if (key.Key == ConsoleKeyEx.F7)
            {
                BeginCreate(2);
                return;
            }

            if (key.Key == ConsoleKeyEx.F8)
            {
                BeginCreate(1);
                return;
            }

            if (key.Key == ConsoleKeyEx.Delete)
            {
                BeginDeleteSelected();
                return;
            }

            if (key.KeyChar != '\0' && !char.IsControl(key.KeyChar) &&
                (key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) == 0)
            {
                if (searchText.Length < 48)
                {
                    searchText += key.KeyChar;
                    ApplySearchFilter();
                }
            }
        }

        private void CopySelected(bool cut)
        {
            if (GridRowsForView == 0)
            {
                status = "Enlarge window to select files";
                return;
            }
            if (selectedIndex < 0 || selectedIndex >= entries.Count)
            {
                status = cut ? "Select an item to cut" : "Select an item to copy";
                return;
            }

            try
            {
                // If ACLs changed while this window was open, do not use a
                // cached filename to bypass the now-denied parent listing.
                if (!CanReadInSession(currentPath))
                {
                    ClearDeniedListing();
                    status = "Permission denied: cannot list folder";
                    return;
                }
    
                FileEntry entry = entries[selectedIndex];
                // A denied file must not appear successfully copied in the GUI.
                // Clipboard.TryPaste repeats full recursive checks at mutation
                // time; this early gate protects the selection action itself.
                if (!CanReadInSession(entry.FullPath) ||
                    (cut && !PermissionManager.CanWrite(entry.FullPath, SecurityContext.CurrentUser)))
                {
                    status = "Permission denied: cannot " + (cut ? "cut" : "copy") + " item";
                    return;
                }
    
                // A cut changes the source parent directory as well as the entry.
                // Reject it before staging the clipboard or showing success.
                if (cut)
                {
                    string sourceParent = Path.GetDirectoryName(entry.FullPath)?.Replace('\\', '/');
                    string user = SecurityContext.CurrentUser;
                    if (!FileClipboard.IsSafeAbsolutePath(sourceParent) ||
                        !PermissionManager.CanWrite(sourceParent, user) ||
                        (user != "root" &&
                         !IsInsidePath(sourceParent, UserManager.GetHomeDirectory(user))))
                    {
                        status = "Permission denied: cannot cut from source folder";
                        return;
                    }
                }
    
                // A FAT32 directory snapshot can outlive an external rename or
                // deletion. Never stage a stale item in the clipboard; Exists can
                // also return false on transient I/O failure, so preserve the
                // last good listing and let the user explicitly refresh with F5.
                if (!(entry.IsDirectory ? Directory.Exists(entry.FullPath) : File.Exists(entry.FullPath)))
                {
                    status = "Item unavailable; press F5 to refresh";
                    return;
                }
    
                FileClipboard.Set(entry.FullPath, entry.IsDirectory, cut);
                status = (cut ? "Cut: " : "Copied: ") + entry.Name + " - choose destination and paste";
            }
            catch (Exception ex)
            {
                // A removed FAT32 volume or an ACL/storage exception must
                // never escape into the desktop event loop.
                status = (cut ? "Cut error: " : "Copy error: ") + ex.Message;
            }

        }

        private void PasteClipboard()
        {
            // Never mutate FAT32 through a paste shortcut when the current
            // window is too short to paint any file tile or destination list.
            if (GridRowsForView == 0)
            {
                status = "Enlarge window before pasting files";
                return;
            }
            string destinationPath = null;
            bool wasCut = FileClipboard.IsCut;
            string sourceName = FileClipboard.DisplayName;
            transferOverlayVisible = true;
            transferTitle = (wasCut ? "Moving " : "Copying ") + (sourceName ?? "item");
            transferDetail = "Destination: " + currentPath;
            transferPercent = 0;
            FileClipboard.ProgressCallback = (copied, total, pct) =>
            {
                transferPercent = UiChartMath.ClampPercent(pct);
                transferDetail = FormatFileBytes(copied) + " / " + FormatFileBytes(total) + " -> " + currentPath;
                status = (wasCut ? "Moving: " : "Copying: ") + pct + "% (" + FormatFileBytes(copied) + " / " + FormatFileBytes(total) + ")";
            };
            try
            {
                string error;

                if (!FileClipboard.TryPaste(currentPath, out destinationPath, out error))
                {
                    status = "Paste error: " + (string.IsNullOrEmpty(error) ? "unknown error" : error);
                    // A cross-volume cut can leave a complete recovery copy after
                    // source deletion or permission metadata fails. Refresh the
                    // directory so the retained file is visible immediately.
                    if (!string.IsNullOrEmpty(destinationPath))
                        RefreshKeepStatus();
                    return;
                }

                string targetName = Path.GetFileName((destinationPath ?? "").TrimEnd('/', '\\'));
                if (string.IsNullOrEmpty(targetName))
                    targetName = sourceName;

                status = (wasCut ? "Moved: " : "Pasted: ") + targetName;
                RefreshKeepStatus();
            }
            catch (Exception ex)
            {
                // Preflight and filesystem adapters can throw before
                // FileClipboard.TryPaste reaches its internal mutation guard.
                // Keep the GUI responsive and reveal a retained destination
                // when the clipboard operation already produced one.
                status = "Paste error: " + ex.Message;
                if (!string.IsNullOrEmpty(destinationPath))
                    RefreshKeepStatus();
            }
            finally
            {
                FileClipboard.ProgressCallback = null;
                transferOverlayVisible = false;
            }

        }

        private int Columns()
        {
            return (int)Math.Max(1L, ((long)GridWidthForView + TileGap) / (TileWidth + TileGap));
        }

        private void SelectBoundary(bool last)
        {
            if (entries.Count == 0)
                return;
            if (GridRowsForView == 0)
                return;

            ResetClickSequence();
            contextMenuVisible = false;
            contextMenuSelection = -1;
            selectedIndex = last ? entries.Count - 1 : 0;
            EnsureSelectionVisible();
        }

        private void SelectPage(int direction)
        {
            // Page navigation advances by exactly the number of tiles
            // painted in the current viewport, not a fixed row count.
            int rows = GridRowsForView;
            if (rows == 0)
                return;
            // Multiply in 64 bits: extreme framebuffer sizes must not wrap a
            // page jump into the opposite direction.
            long jump = (long)direction * Columns() * rows;
            Select(jump > int.MaxValue ? int.MaxValue :
                jump < int.MinValue ? int.MinValue : (int)jump);
        }

        private void Select(int delta)
        {
            if (entries.Count == 0)
                return;
            if (GridRowsForView == 0)
                return;

            // Keyboard selection must not complete a pending mouse double-click.
            ResetClickSequence();
            contextMenuVisible = false;
            contextMenuSelection = -1;
            if (selectedIndex < 0)
                selectedIndex = delta >= 0 ? 0 : entries.Count - 1;
            else
                // Page and row jumps can be large on unusual display modes.
                // Clamp in 64 bits so a keyboard move never wraps to another tile.
                selectedIndex = (int)Math.Max(0L, Math.Min((long)entries.Count - 1,
                    (long)selectedIndex + delta));

            EnsureSelectionVisible();
        }

        private void EnsureSelectionVisible()
        {
            int cols = Columns();
            int rows = GridRowsForView;
            if (rows == 0)
            {
                // A tiny framebuffer can leave no painted file tiles at all.
                // Never retain an invisible selection: Enter or Ctrl+X/C
                // must not act on a file that the user cannot see.
                selectedIndex = -1;
                scrollIndex = 0;
                contextMenuVisible = false;
                contextMenuSelection = -1;
                ResetClickSequence();
                return;
            }
            long visible = (long)cols * rows;

            if (selectedIndex >= 0)
            {
                if (selectedIndex < scrollIndex)
                    scrollIndex = selectedIndex;
                else if (selectedIndex >= scrollIndex + visible)
                    scrollIndex = (int)Math.Max(0L, Math.Min((long)int.MaxValue,
                        (long)selectedIndex - visible + cols));
            }

            scrollIndex -= scrollIndex % cols;
            if (scrollIndex < 0)
                scrollIndex = 0;

            // A partially filled last row still needs a full row-aligned
            // scroll position. For 10 files, 3 columns and 3 visible rows,
            // the old (count - visible) clamp gave 1, rounded down to 0,
            // leaving file #10 unreachable even when selected.
            int lastRow = entries.Count > 0 ? (entries.Count - 1) / cols : 0;
            long maxScroll = Math.Max(0L, ((long)lastRow - rows + 1) * cols);
            if (scrollIndex > maxScroll)
                scrollIndex = (int)Math.Min((long)int.MaxValue, maxScroll);
        }

        private void GoUp()
        {
            if (currentPath == "/")
            {
                status = "Already at root";
                return;
            }

            try
            {
                string parent = Directory.GetParent(currentPath)?.FullName;
                NavigateTo(string.IsNullOrEmpty(parent) ? "/" : parent);
            }
            catch (Exception ex)
            {
                status = "Parent error: " + ex.Message;
            }
        }

        private void OpenEntry(int index)
        {
            if (GridRowsForView == 0 || index < 0 || index >= entries.Count)
                return;

            try
            {
                // A previously loaded directory can become unreadable without
                // closing the window. Do not launch an editor from stale entries.
                bool folderReadable;
                try
                {
                    folderReadable = CanReadInSession(currentPath);
                }
                catch (Exception)
                {
                    // A detached volume or unreadable ACL metadata must not
                    // leave cached filenames available to keyboard actions.
                    ClearDeniedListing();
                    status = "Cannot verify folder permissions";
                    return;
                }
                if (!folderReadable)
                {
                    ClearDeniedListing();
                    status = "Permission denied: cannot list folder";
                    return;
                }

                FileEntry entry = entries[index];
                if (entry.IsDirectory)
                {
                    NavigateTo(entry.FullPath);
                }
                else if (nanoLauncher != null)
                {
                    // Opening a file launches a separate editor. Enforce the
                    // same ACL here instead of assuming listing grants read.
                    if (!CanReadInSession(entry.FullPath))
                    {
                        status = "Permission denied: cannot open file";
                        return;
                    }
    
                    // A file may have been removed or replaced by a directory
                    // after the last scan. Do not open a stale path in an editor:
                    // some editors interpret a missing file as a new document.
                    if (!File.Exists(entry.FullPath))
                    {
                        status = "File unavailable; press F5 to refresh";
                        return;
                    }
    
                    try
                    {
                        nanoLauncher(entry.FullPath);
                        status = "Opened " + entry.Name;
                    }
                    catch (Exception ex)
                    {
                        // An I/O failure while opening a file must not tear down
                        // the entire desktop or invalidate the last good listing.
                        status = "Open error: " + ex.Message;
                    }
                }
            }
            catch (Exception ex)
            {
                // Permission metadata and a detached FAT32 device can fail
                // while opening a cached tile. Do not crash the desktop.
                status = "Open error: " + ex.Message;
            }

        }

        private void BeginCreate(int mode)
        {
            if (GridRowsForView == 0)
            {
                status = "Enlarge window before creating files";
                return;
            }
            dialogMode = mode;
            dialogName = "";
            status = mode == 1 ? "New file: type a name" : "New folder: type a name";
        }

        private void FinishCreate()
        {
            // Defend the actual write path as well as the menu/keyboard
            // entry points. A mode change can hide the destination between
            // opening the dialog and pressing Enter.
            if (GridRowsForView == 0)
            {
                dialogMode = 0;
                dialogName = "";
                status = "Create cancelled: destination not visible";
                return;
            }
            // Validate the exact name the user typed. Trimming here used to
            // silently create "report" when the dialog showed "report ".
            // The FAT32 policy below rejects trailing spaces instead.
            string name = dialogName ?? "";
            if (string.IsNullOrWhiteSpace(name))
            {
                status = "Name cannot be empty";
                return;
            }

            // FAT32 cannot represent reserved DOS filename characters or
            // control bytes. Reject them before Path.Combine and any write,
            // rather than relying on driver-specific exception behavior.
            // A trailing dot is also ambiguous on FAT-compatible volumes.
            if (!FileManagerNamePolicy.IsSafeNewEntryName(name))
            {
                status = "Invalid name";
                return;
            }

            string path = Path.Combine(currentPath, name).Replace('\\', '/');
            if (VirtualFs.IsReadOnlyPath(path))
            {
                status = "Read-only virtual filesystem";
                dialogMode = 0;
                dialogName = "";
                return;
            }

            // The FAT driver does not enforce ZonderqOS's user ACL by itself.
            // A non-root session must not create files in /etc or in a
            // read-only subfolder merely by using the graphical file manager.
            // Never turn a missing identity into a privileged root write.
            // The desktop event dispatcher checks sessions too, but a modal
            // dialog can outlive the frame that originally opened it.
            if (!SecurityContext.IsAuthenticated ||
                string.IsNullOrEmpty(SecurityContext.CurrentUser))
            {
                status = "Authentication required to create files";
                dialogMode = 0;
                dialogName = "";
                return;
            }

            string user = SecurityContext.CurrentUser;
            try
            {
                // The dialog may have been opened before the directory's read
                // permission was revoked. Do not create an invisible file from a
                // stale destination, even when write permission remains.
                if (!CanReadInSession(currentPath))
                {
                    if (string.Equals(loadedDirectoryPath, currentPath, StringComparison.Ordinal))
                        ClearDeniedListing();
                    status = "Permission denied: cannot create in unreadable folder";
                    dialogMode = 0;
                    dialogName = "";
                    return;
                }
    
                if (user != "root" &&
                    (!IsInsidePath(currentPath, UserManager.GetHomeDirectory(user)) ||
                     !PermissionManager.CanWrite(currentPath, user)))
                {
                    status = "Permission denied: cannot create in this folder";
                    return;
                }

                if (File.Exists(path) || Directory.Exists(path))
                {
                    status = "Already exists";
                    return;
                }

                // A case-sensitive adapter must not create a second FAT32
                // entry differing only by case (file vs folder included).
                // Read the directory afresh instead of trusting cached tiles.
                // A detached or failing FAT32 driver may return null rather
                // than throw. An incomplete scan cannot prove a name is free:
                // fail closed instead of attempting a potentially colliding write.
                string[] existingFiles = Directory.GetFiles(currentPath);
                string[] existingDirectories = Directory.GetDirectories(currentPath);
                if (existingFiles == null || existingDirectories == null)
                {
                    status = "Cannot verify FAT32 names; create cancelled";
                    return;
                }
                if (FileManagerNamePolicy.HasCaseInsensitiveCollision(name,
                    existingFiles, existingDirectories))
                {
                    status = "Already exists (FAT32 name)";
                    return;
                }

                // FAT32 enumeration can take long enough for an administrator
                // to revoke the destination ACL after the first preflight.
                // Recheck immediately before mutation; the FAT driver itself
                // does not enforce ZonderqOS permissions. This narrows the
                // race, but does not make ACL checks atomic with FAT writes.
                bool stillReadable = CanReadInSession(currentPath);
                if (!stillReadable ||
                    (user != "root" &&
                     (!IsInsidePath(currentPath, UserManager.GetHomeDirectory(user)) ||
                      !PermissionManager.CanWrite(currentPath, user))))
                {
                    if (!stillReadable &&
                        string.Equals(loadedDirectoryPath, currentPath, StringComparison.Ordinal))
                        ClearDeniedListing();
                    status = "Permission denied: destination changed during create";
                    dialogMode = 0;
                    dialogName = "";
                    return;
                }

                if (dialogMode == 1)
                {
                    // Atomic exclusive create: a file appearing after the
                    // case-insensitive scan must never be truncated.
                    FileManagerFileCreation.CreateEmptyFile(path);
                    status = "Created file: " + name;
                }
                else
                {
                    Directory.CreateDirectory(path);
                    status = "Created folder: " + name;
                }

                // The Cosmos FAT driver does not assign Unix-style owners.
                // Without an ACL for a new folder, the next create inside it
                // would be rejected as root:600 by the parent write guard.
                // A failed metadata save must never delete the file just
                // created; report it and leave the data available for repair.
                if (user != "root")
                {
                    try
                    {
                        PermissionManager.SetPermission(path, user, dialogMode == 1 ? 644 : 700);
                    }
                    catch (Exception aclError)
                    {
                        status = "Created, but ACL update failed: " + aclError.Message;
                    }
                }

                dialogMode = 0;
                dialogName = "";
                RefreshKeepStatus();
            }
            catch (Exception ex)
            {
                status = "Create error: " + ex.Message;
                dialogMode = 0;
                dialogName = "";
            }
        }

        private void RefreshAll()
        {
            ZonderqOS.Storage.VolumeMountEngine.RescanStorageAndPruneDetached(out _, out _, out _);
            RebuildSidebar();
            Refresh();
        }

        private void Refresh()
        {
            RefreshInternal("");
        }

        private void RefreshKeepStatus()
        {
            RefreshInternal(status);
        }

        // A denied refresh is different from a transient FAT32 read error:
        // keeping cached filenames after access was revoked leaks the old
        // directory listing. Preserve snapshots on I/O failure, not ACL denial.
        private void ClearDeniedListing()
        {
            entries.Clear();
            cachedEntries.Clear();
            hasLoadedDirectory = false;
            loadedDirectoryPath = null;
            // A create dialog belongs to the directory whose ACL was just
            // denied. Do not keep its pending filename alive after revocation;
            // a later Enter must not silently create a file in that folder.
            dialogMode = 0;
            dialogName = "";
            selectedIndex = -1;
            scrollIndex = 0;
            contextMenuVisible = false;
            contextMenuSelection = -1;
            ResetClickSequence();
        }

        private bool RefreshInternal(string keep)
        {
            try
            {
                string targetPath = currentPath;
                // The first boot may have no /root yet. Only that initial
                // scan may fall back to /. A removed FAT32 volume or a later
                // unreadable folder must NOT silently replace the user's
                // current directory and cached listing with root.
                if (!hasLoadedDirectory && targetPath == "/root" &&
                    !Directory.Exists(targetPath))
                    targetPath = "/";

                // A refresh (F5) is also a read. Never bypass the ACL by
                // scanning a path which the current session cannot enter.
                bool initialReadAllowed;
                try
                {
                    initialReadAllowed = CanReadInSession(targetPath);
                }
                catch (Exception)
                {
                    // ACL metadata may fail on a detached FAT32 volume.
                    // Never keep a cached listing for the same unreadable path.
                    if (string.Equals(loadedDirectoryPath, targetPath, StringComparison.Ordinal))
                        ClearDeniedListing();
                    status = "Cannot verify folder permissions";
                    return false;
                }
                if (!initialReadAllowed)
                {
                    // A denied attempt to navigate elsewhere must not erase
                    // the old readable directory. Only clear a snapshot when
                    // its own permissions have been revoked.
                    if (string.Equals(loadedDirectoryPath, targetPath, StringComparison.Ordinal))
                        ClearDeniedListing();
                    status = "Permission denied: cannot list folder";
                    return false;
                }

                // Directory.GetFiles can fail after GetDirectories succeeded
                // (e.g. FAT32 media removed or an I/O error). Scan and sort
                // into a temporary snapshot; never erase the last usable view
                // until the complete read has succeeded.
                string[] directories = Directory.GetDirectories(targetPath);
                string[] files = Directory.GetFiles(targetPath);
                // A null enumeration is not an empty directory. Publishing
                // the other half would silently hide files or folders after
                // a transient FAT32/driver failure. Keep the cached snapshot.
                if (directories == null || files == null)
                    throw new IOException("Incomplete directory enumeration");
                // Reserve the snapshot once: large FAT32 directories otherwise
                // repeatedly grow the List on the GUI thread during Add().
                // Avoid overflowing int when the driver reports extreme counts.
                long totalEntries = (long)directories.Length + files.Length;
                if (totalEntries > int.MaxValue)
                    throw new IOException("Directory listing too large");
                List<FileEntry> scanned = new List<FileEntry>((int)totalEntries);
                Add(scanned, directories, true, targetPath);
                Add(scanned, files, false, targetPath);

                // ACLs may change while FAT32 enumerates a large directory.
                // The initial check only protects the start of the scan:
                // verify permission again before publishing names into the
                // visible and cached lists. A revoked current folder must
                // never gain a fresh snapshot from an in-flight F5.
                bool finalReadAllowed;
                try
                {
                    finalReadAllowed = CanReadInSession(targetPath);
                }
                catch (Exception)
                {
                    if (string.Equals(loadedDirectoryPath, targetPath, StringComparison.Ordinal))
                        ClearDeniedListing();
                    status = "Cannot verify folder permissions";
                    return false;
                }
                if (!finalReadAllowed)
                {
                    if (string.Equals(loadedDirectoryPath, targetPath, StringComparison.Ordinal))
                        ClearDeniedListing();
                    status = "Permission denied: cannot list folder";
                    return false;
                }

                // A removable volume may detach during enumeration. Reject it
                // before the potentially expensive sort, not only at publish time.
                // Keep the final check below: the volume can detach during sort.
                if (!OptionalDirectoryExists(targetPath))
                {
                    if (string.Equals(loadedDirectoryPath, targetPath, StringComparison.Ordinal))
                        ClearDeniedListing();
                    status = "Location unavailable; press F5 to refresh";
                    return false;
                }

                // Sorting can be expensive for large FAT32 directories. Do not
                // spend CPU sorting names that a revoked ACL forbids publishing.
                // The second permission check above must precede this work.
                Sort(scanned);

                // Sorting a large directory also takes time. ACLs can be
                // revoked after the post-enumeration check while merge sort
                // runs. Revalidate immediately before publishing the snapshot.
                // Never expose freshly sorted names if access was withdrawn.
                bool publishReadAllowed;
                try
                {
                    publishReadAllowed = CanReadInSession(targetPath);
                }
                catch (Exception)
                {
                    if (string.Equals(loadedDirectoryPath, targetPath, StringComparison.Ordinal))
                        ClearDeniedListing();
                    status = "Cannot verify folder permissions";
                    return false;
                }
                if (!publishReadAllowed)
                {
                    if (string.Equals(loadedDirectoryPath, targetPath, StringComparison.Ordinal))
                        ClearDeniedListing();
                    status = "Permission denied: cannot list folder";
                    return false;
                }

                // The FAT32 volume may disappear after enumeration and ACL checks.
                // A successful permission lookup does not prove the directory is
                // still backed by a mounted device. Never publish a new snapshot
                // from a detached location; preserve the old view on I/O failure.
                if (!OptionalDirectoryExists(targetPath))
                {
                    if (string.Equals(loadedDirectoryPath, targetPath, StringComparison.Ordinal))
                        ClearDeniedListing();
                    status = "Location unavailable; press F5 to refresh";
                    return false;
                }

                // An explicit F5 or a successful paste should not jump back
                // to the first tile in a large directory. Compare the actual
                // cached path, not currentPath: NavigateTo changes currentPath
                // before it asks us to scan the new location.
                bool sameDirectory = hasLoadedDirectory &&
                    string.Equals(loadedDirectoryPath, targetPath, StringComparison.Ordinal);
                string selectedPath = sameDirectory && selectedIndex >= 0 && selectedIndex < entries.Count
                    ? entries[selectedIndex].FullPath : null;
                int previousScroll = sameDirectory ? scrollIndex : 0;
                // If new names sort before the old viewport, keeping only
                // the numeric scroll offset unexpectedly jumps to other files.
                string firstVisiblePath = sameDirectory && scrollIndex >= 0 && scrollIndex < entries.Count
                    ? entries[scrollIndex].FullPath : null;

                currentPath = targetPath;
                loadedDirectoryPath = targetPath;
                hasLoadedDirectory = true;
                entries.Clear();
                entries.AddRange(scanned);
                cachedEntries.Clear();
                cachedEntries.AddRange(scanned);
                selectedIndex = -1;
                ResetClickSequence();
                scrollIndex = previousScroll;
                contextMenuVisible = false;
                contextMenuSelection = -1;

                if (!string.IsNullOrEmpty(searchText))
                    Filter();

                // Entries are reconstructed on every scan, so reference
                // equality cannot restore the old selection. A removed file
                // remains unselected; never select a different tile merely
                // because it now occupies the same index.
                // Prefer an exact path on case-sensitive virtual filesystems.
                // If no exact match survives, accept a case-only rename on
                // FAT32 without losing the selected tile or viewport anchor.
                if (!string.IsNullOrEmpty(selectedPath) || !string.IsNullOrEmpty(firstVisiblePath))
                {
                    int selectedFolded = -1;
                    int firstVisibleExact = -1;
                    int firstVisibleFolded = -1;
                    for (int i = 0; i < entries.Count; i++)
                    {
                        string entryPath = entries[i].FullPath;
                        if (string.Equals(entryPath, selectedPath, StringComparison.Ordinal))
                            selectedIndex = i;
                        else if (selectedFolded < 0 &&
                            string.Equals(entryPath, selectedPath, StringComparison.OrdinalIgnoreCase))
                            selectedFolded = i;

                        if (string.Equals(entryPath, firstVisiblePath, StringComparison.Ordinal))
                            firstVisibleExact = i;
                        else if (firstVisibleFolded < 0 &&
                            string.Equals(entryPath, firstVisiblePath, StringComparison.OrdinalIgnoreCase))
                            firstVisibleFolded = i;
                    }
                    if (selectedIndex < 0)
                        selectedIndex = selectedFolded;
                    if (firstVisibleExact >= 0)
                        scrollIndex = firstVisibleExact;
                    else if (firstVisibleFolded >= 0)
                        scrollIndex = firstVisibleFolded;
                }
                // The viewport is row-aligned and clamped to the actual
                // number of tiles. A removed anchor falls back to the old
                // numeric position; a surviving selection stays visible.
                EnsureSelectionVisible();

                status = string.IsNullOrEmpty(keep)
                    ? (string.IsNullOrEmpty(searchText)
                        ? entries.Count + " item(s)"
                        : "Search: " + searchText + " (" + entries.Count + " item(s))")
                    : keep;
                return true;
            }
            catch (Exception ex)
            {
                // A transient I/O error should preserve the last usable view,
                // but a detached volume must not leave clickable stale tiles.
                // Directory.Exists is read-only and returns false for missing
                // or inaccessible paths; only invalidate the snapshot when
                // it belongs to the directory that just failed to refresh.
                if (string.Equals(loadedDirectoryPath, currentPath, StringComparison.Ordinal))
                {
                    bool directoryAvailable;
                    try
                    {
                        directoryAvailable = Directory.Exists(currentPath);
                    }
                    catch (Exception)
                    {
                        // A failed existence probe cannot establish that the
                        // cached FAT32 directory is still safe to display.
                        directoryAvailable = false;
                    }
                    if (!directoryAvailable)
                        ClearDeniedListing();
                }
                status = "Read error: " + ex.Message;
                return false;
            }
        }

        private void ApplySearchFilter()
        {
            // Filtering must not resurrect names cached before an ACL change.
            // A detached FAT32 volume or failed ACL metadata read can throw
            // here even though no explicit directory scan is performed.
            // Fail closed without letting a keystroke tear down the desktop.
            bool canRead;
            try
            {
                canRead = CanReadInSession(currentPath);
            }
            catch (Exception)
            {
                ClearDeniedListing();
                status = "Cannot verify folder permissions";
                return;
            }
            if (!canRead)
            {
                ClearDeniedListing();
                status = "Permission denied: cannot list folder";
                return;
            }

            // A failed navigation can temporarily leave currentPath different
            // from the last successfully loaded directory. Never display
            // cached filenames from that other path under the new location.
            if (!hasLoadedDirectory ||
                !string.Equals(loadedDirectoryPath, currentPath, StringComparison.Ordinal))
            {
                entries.Clear();
                selectedIndex = -1;
                scrollIndex = 0;
                contextMenuVisible = false;
                contextMenuSelection = -1;
                ResetClickSequence();
                status = "Refresh folder before searching";
                return;
            }

            // Build a private result first: large cached directories can take
            // time to filter. Do not mutate the visible tiles until a final
            // ACL check confirms that the snapshot is still readable.
            FileEntry previousSelection = selectedIndex >= 0 && selectedIndex < entries.Count
                ? entries[selectedIndex] : null;
            // The cached snapshot is already sorted. Reserve only the capacity
            // needed for the unfiltered case; filtered queries can be much
            // smaller and should not allocate a full directory-sized array.
            List<FileEntry> filtered = string.IsNullOrEmpty(searchText)
                ? new List<FileEntry>(cachedEntries.Count)
                : new List<FileEntry>();
            int restoredSelection = -1;
            if (string.IsNullOrEmpty(searchText))
            {
                filtered.AddRange(cachedEntries);
                // Reuse the cached snapshot's ordering when restoring selection.
                restoredSelection = previousSelection == null ? -1 : cachedEntries.IndexOf(previousSelection);
            }
            else
            {
                for (int i = 0; i < cachedEntries.Count; i++)
                {
                    FileEntry candidate = cachedEntries[i];
                    if (candidate.Name.IndexOf(searchText, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        // Capture the selected tile while filtering rather than
                        // scanning the large result a second time with IndexOf.
                        if (object.ReferenceEquals(candidate, previousSelection))
                            restoredSelection = filtered.Count;
                        filtered.Add(candidate);
                    }
                }
            }

            bool publishAllowed;
            try
            {
                publishAllowed = CanReadInSession(currentPath);
            }
            catch (Exception)
            {
                ClearDeniedListing();
                status = "Cannot verify folder permissions";
                return;
            }
            if (!publishAllowed)
            {
                ClearDeniedListing();
                status = "Permission denied: cannot list folder";
                return;
            }

            // Cached filenames may survive a removable FAT32 volume being
            // detached after the last successful scan. An ACL grant alone
            // does not prove the backing directory still exists. Fail closed
            // before re-publishing cached tiles from a search keystroke.
            if (!OptionalDirectoryExists(currentPath))
            {
                ClearDeniedListing();
                status = "Location unavailable; press F5 to refresh";
                return;
            }

            scrollIndex = 0;
            contextMenuVisible = false;
            contextMenuSelection = -1;
            ResetClickSequence();
            entries.Clear();
            entries.AddRange(filtered);
            selectedIndex = restoredSelection;
            if (selectedIndex < 0 && searchText.Length > 0 && entries.Count > 0)
                selectedIndex = 0;
            EnsureSelectionVisible();
            status = string.IsNullOrEmpty(searchText)
                ? entries.Count + " item(s)"
                : "Search: " + searchText + " (" + entries.Count + " item(s))";
        }

        private static bool OptionalDirectoryExists(string path)
        {
            try
            {
                return Directory.Exists(path);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void RebuildSidebar()
        {
            sidebarEntries.Clear();
            sidebarEntries.Add(SidebarEntry.Section("PLACES"));
            sidebarEntries.Add(SidebarEntry.Location("Home", ResolveSessionHome(), IconType.Start, "USER FILES"));
            sidebarEntries.Add(SidebarEntry.Location("Root", "/", IconType.Folder, "FILESYSTEM"));

            // Optional shortcuts are best-effort: a detached FAT32 volume
            // can make even an existence probe throw. Do not crash the
            // desktop while rebuilding the sidebar after mount/unmount.
            if (OptionalDirectoryExists("/home"))
                sidebarEntries.Add(SidebarEntry.Location("Users", "/home", IconType.Folder, "/HOME"));
            if (OptionalDirectoryExists("/mnt"))
                sidebarEntries.Add(SidebarEntry.Location("Mounts", "/mnt", IconType.Folder, "/MNT"));
            if (OptionalDirectoryExists("/media"))
                sidebarEntries.Add(SidebarEntry.Location("Media", "/media", IconType.Folder, "/MEDIA"));

            sidebarEntries.Add(SidebarEntry.Section("VOLUMES"));

            // Stage storage rows before publishing: an exception halfway through
            // enumeration must not leave a misleading partial list plus fallback.
            List<SidebarEntry> volumeRows = new List<SidebarEntry>();
            try
            {
                int partitionCount = StorageManager.Partitions.Count;
                if (partitionCount > 0)
                {
                    for (int i = 0; i < partitionCount && i < 5; i++)
                    {
                        var partition = StorageManager.Partitions[i];
                        ulong bytes = SafeCapacityBytes((ulong)partition.BlockCount, (ulong)partition.BlockSize);
                        string mountPoint = StorageMountManager.GetMountPoint(i);
                        bool mounted = i == 0 || !string.IsNullOrEmpty(mountPoint);
                        string label = i == 0 ? "System" : "Partition " + i;
                        string detail = FormatCapacity(bytes) + (mounted ? "  MOUNTED" : "  READY");

                        volumeRows.Add(SidebarEntry.Volume(label, i, mountPoint, IconType.HardDisk, detail, mounted));
                    }
                }
                else
                {
                    volumeRows.Add(SidebarEntry.Device("No volumes", IconType.HardDisk, "NONE DETECTED"));
                }
            }
            catch
            {
                volumeRows.Clear();
                volumeRows.Add(SidebarEntry.Device("Volumes", IconType.HardDisk, "UNAVAILABLE"));
            }
            sidebarEntries.AddRange(volumeRows);

            sidebarEntries.Add(SidebarEntry.Section("DEVICES"));

            List<SidebarEntry> deviceRows = new List<SidebarEntry>();
            try
            {
                int deviceCount = StorageManager.DeviceCount;
                for (int i = 0; i < deviceCount && i < 5; i++)
                {
                    var device = StorageManager.GetDevice(i);
                    ulong bytes = SafeCapacityBytes((ulong)device.BlockCount, (ulong)device.BlockSize);
                    deviceRows.Add(SidebarEntry.Device("Disk " + i, IconType.HardDisk,
                        FormatCapacity(bytes) + "  DEVICE"));
                }

                if (deviceCount == 0)
                    deviceRows.Add(SidebarEntry.Device("No disks", IconType.HardDisk, "NONE DETECTED"));
            }
            catch
            {
                deviceRows.Clear();
                deviceRows.Add(SidebarEntry.Device("Storage", IconType.HardDisk, "UNAVAILABLE"));
            }
            sidebarEntries.AddRange(deviceRows);
        }

        // Corrupt or synthetic device geometry must not wrap a large disk into
        // a misleading tiny capacity in the sidebar. This is display-only:
        // it never changes mount selection or filesystem writes.
        private static ulong SafeCapacityBytes(ulong blocks, ulong blockSize)
        {
            if (blockSize != 0 && blocks > ulong.MaxValue / blockSize)
                return ulong.MaxValue;
            return blocks * blockSize;
        }

        private static string FormatCapacity(ulong bytes)
        {
            ulong megabytes = bytes / (1024UL * 1024UL);
            if (megabytes >= 1024)
            {
                ulong wholeGb = megabytes / 1024;
                ulong tenths = (megabytes % 1024) * 10 / 1024;
                return wholeGb + "." + tenths + " GB";
            }

            return megabytes + " MB";
        }

        private void Add(List<FileEntry> destination, string[] paths, bool directory, string parentPath)
        {
            if (paths == null || string.IsNullOrEmpty(parentPath))
                return;

            // The containing directory is identical for every enumerated item.
            // Normalize it once rather than allocating a new string for every
            // FAT32 entry; large folders are scanned on the GUI thread.
            string canonicalParent = parentPath.Replace('\\', '/').TrimEnd('/');
            if (canonicalParent.Length == 0)
                canonicalParent = "/";

            for (int i = 0; i < paths.Length; i++)
            {
                string path = paths[i];
                // A damaged or detached FAT32 volume may yield an empty entry.
                // Ignore it rather than crashing the entire desktop on TrimEnd.
                if (string.IsNullOrWhiteSpace(path))
                    continue;
                // A single malformed directory entry must not discard an
                // otherwise readable FAT32 directory snapshot. Keep the
                // failure isolated to the entry rather than the whole scan.
                try
                {
                    // Reject control characters from corrupted FAT32 metadata.
                    bool invalidCharacter = false;
                    for (int character = 0; character < path.Length; character++)
                    {
                        if (path[character] < ' ' || path[character] == '\u007f')
                        {
                            invalidCharacter = true;
                            break;
                        }
                    }
                    if (invalidCharacter)
                        continue;

                    // FAT32 paths normally already use '/'. Avoid allocating a
                    // duplicate string for every entry in a large directory.
                    string normalized = path.IndexOf('\\') >= 0
                        ? path.Replace('\\', '/') : path;
                    // Enumeration results must never become relative or traversal
                    // paths. A malformed FAT32 entry must not create a tile
                    // which can escape the directory through OpenEntry().
                    if (!FileClipboard.IsSafeAbsolutePath(normalized))
                        continue;
                    // A corrupt FAT32 enumeration must not inject a valid but
                    // unrelated absolute path into this directory's tiles.
                    // Require a direct child, not merely a shared prefix.
                    // Trim a trailing separator once: directory enumeration can
                    // contain thousands of entries, and repeating TrimEnd
                    // allocates an extra string for every trailing slash.
                    string cleanPath = normalized.Length > 0 && normalized[normalized.Length - 1] == '/'
                        ? normalized.TrimEnd('/') : normalized;
                    int lastSlash = cleanPath.LastIndexOf('/');
                    if (lastSlash < 0)
                        continue;
                    string entryParent = lastSlash == 0 ? "/" : cleanPath.Substring(0, lastSlash);
                    if (!string.Equals(entryParent, canonicalParent, StringComparison.OrdinalIgnoreCase))
                        continue;
                    // The separator index is already known. Avoid Path.GetFileName's
                    // extra parsing on every FAT32 entry (including trailing slashes).
                    string name = cleanPath.Substring(lastSlash + 1);
                    if (string.IsNullOrWhiteSpace(name) || name == "." || name == "..")
                        continue;

                    // Store the validated child path without trailing separators.
                    // Keep this Add outside the comment: otherwise every folder
                    // appears empty despite successful FAT32 enumeration.
                    destination.Add(new FileEntry(name, cleanPath, directory));
                }
                catch (Exception)
                {
                    // Invalid path syntax can occur on damaged removable media.
                    // Do not fabricate a clickable entry from invalid metadata.
                    continue;
                }
            }
        }

        private void Sort(List<FileEntry> destination)
        {
            // A large directory used to freeze the GUI with insertion sort
            // (quadratic comparisons). Stable bottom-up merge sort avoids
            // recursion and does not depend on Cosmos List<T>.Sort support.
            int count = destination.Count;
            if (count < 2)
                return;

            // FAT32 enumeration may already be in display order. Avoid a
            // scratch allocation and merge passes for such directories.
            bool alreadySorted = true;
            for (int i = 1; i < count; i++)
            {
                if (Compare(destination[i - 1], destination[i]) > 0)
                {
                    alreadySorted = false;
                    break;
                }
            }
            if (alreadySorted)
                return;

            // Enumerate the List only once. Repeated indexed List reads/writes
            // on every merge pass kept the GUI busy on large FAT32 folders.
            // Alternate two arrays and publish only the final sorted snapshot.
            FileEntry[] source = destination.ToArray();
            FileEntry[] target = new FileEntry[count];
            for (int run = 1; run < count; run = run > count / 2 ? count : run * 2)
            {
                int start = 0;
                while (start < count)
                {
                    int middle = start + Math.Min(run, count - start);
                    int end = middle + Math.Min(run, count - middle);
                    int left = start;
                    int right = middle;

                    if (middle == end ||
                        Compare(source[middle - 1], source[middle]) <= 0)
                    {
                        for (int write = start; write < end; write++)
                            target[write] = source[write];
                    }
                    else
                    {
                        for (int write = start; write < end; write++)
                        {
                            if (left < middle && (right >= end ||
                                Compare(source[left], source[right]) <= 0))
                                target[write] = source[left++];
                            else
                                target[write] = source[right++];
                        }
                    }
                    start = end;
                }

                FileEntry[] previous = source;
                source = target;
                target = previous;
            }

            for (int i = 0; i < count; i++)
                destination[i] = source[i];
        }

        private int Compare(FileEntry a, FileEntry b)
        {
            if (a.IsDirectory != b.IsDirectory)
                return a.IsDirectory ? -1 : 1;

            int cmp = 0;
            if (sortMode == 1 && !a.IsDirectory)
                cmp = a.GetSizeBytes().CompareTo(b.GetSizeBytes());
            else if (sortMode == 2 && !a.IsDirectory)
                cmp = string.Compare(a.FileTypeLabel, b.FileTypeLabel, StringComparison.OrdinalIgnoreCase);

            if (cmp != 0)
                return cmp;

            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        }

        private void Filter()
        {
            // Compact matching entries in place. Repeated RemoveAt(i) shifts
            // the remaining list on each miss (quadratic for large folders).
            // IndexOf avoids allocating lowercase copies of every filename.
            int write = 0;
            for (int read = 0; read < entries.Count; read++)
            {
                FileEntry entry = entries[read];
                if (entry.Name.IndexOf(searchText, StringComparison.OrdinalIgnoreCase) >= 0)
                    entries[write++] = entry;
            }
            if (write < entries.Count)
                entries.RemoveRange(write, entries.Count - write);
        }

        public string CurrentPath { get { return currentPath; } }
        public string SearchText { get { return searchText; } }
        public string Status { get { return status; } }
        public int SelectedIndex { get { return selectedIndex; } }
        public int ScrollIndex { get { return scrollIndex; } }
        public List<FileEntry> Entries { get { return entries; } }
        public List<SidebarEntry> SidebarEntries { get { return sidebarEntries; } }
        public bool ContextMenuVisible { get { return contextMenuVisible; } }
        public int ContextMenuSelection { get { return contextMenuSelection; } }
        public int ContextMenuX { get { return contextMenuX; } }
        public int ContextMenuY { get { return contextMenuY; } }
        public int DialogMode { get { return dialogMode; } }
        public string DialogName { get { return dialogName; } }
        public bool IsListViewMode { get { return listViewMode; } }
        public FileManagerViewMode ViewMode { get { return viewMode; } }
        public string ViewModeLabel { get { return FileManagerViewLayout.GetLabel(viewMode); } }
        public int SortMode { get { return sortMode; } }
        public string SortModeLabel { get { return sortMode == 1 ? "SIZE" : (sortMode == 2 ? "TYPE" : "NAME"); } }
        public bool CanGoBack { get { return backHistory.Count > 0; } }
        public bool CanGoForward { get { return forwardHistory.Count > 0; } }
        public FileEntry ModalTargetEntry { get { return modalTargetEntry; } }
        public string PropertiesLine1 { get { return propertiesSummaryLine1; } }
        public string PropertiesLine2 { get { return propertiesSummaryLine2; } }
        public string PropertiesLine3 { get { return propertiesSummaryLine3; } }
        public string PropertiesLine4 { get { return propertiesSummaryLine4; } }
        public bool IsTransferOverlayVisible { get { return transferOverlayVisible; } }
        public string TransferTitle { get { return transferTitle; } }
        public string TransferDetail { get { return transferDetail; } }
        public int TransferPercent { get { return transferPercent; } }

        internal BreadcrumbSegment[] VisibleBreadcrumbs { get { return breadcrumbVisible; } }
        internal int[] VisibleBreadcrumbX { get { return breadcrumbX; } }
        internal int[] VisibleBreadcrumbW { get { return breadcrumbW; } }
        internal int VisibleBreadcrumbCount { get { return breadcrumbVisibleCount; } }

        internal void EnsureBreadcrumbs(int availableWidth)
        {
            string path = currentPath ?? "/";
            if (availableWidth == cachedBreadcrumbWidth &&
                string.Equals(path, cachedBreadcrumbPath, StringComparison.Ordinal))
                return;

            cachedBreadcrumbPath = path;
            cachedBreadcrumbWidth = availableWidth;
            int rawCount = FileManagerBreadcrumbs.BuildSegments(path, breadcrumbRaw);
            breadcrumbVisibleCount = FileManagerBreadcrumbs.ComputeVisibleLayout(
                breadcrumbRaw, rawCount, availableWidth, 7, 10, 14,
                breadcrumbVisible, breadcrumbX, breadcrumbW);
        }

        internal void CountEntryKinds(out int folderCount, out int fileCount)
        {
            folderCount = 0;
            fileCount = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].IsDirectory)
                    folderCount++;
                else
                    fileCount++;
            }
        }

        public void SetViewMode(FileManagerViewMode mode)
        {
            viewMode = mode;
            listViewMode = mode != FileManagerViewMode.Grid;
            scrollIndex = 0;
            EnsureSelectionVisible();
            status = "View: " + FileManagerViewLayout.GetLabel(viewMode);
        }

        public void ToggleViewMode()
        {
            SetViewMode(FileManagerViewLayout.Next(viewMode));
        }

        public void SetSortMode(int mode)
        {
            sortMode = ((mode % 3) + 3) % 3;
            Sort(cachedEntries);
            ApplySearchFilter();
            status = "Sorted by: " + SortModeLabel;
        }

        public void CycleSortMode()
        {
            SetSortMode((sortMode + 1) % 3);
        }

        private void RecordNavigationHistory(string previousPath, string newPath)
        {
            if (suppressHistoryPush)
                return;
            if (string.IsNullOrEmpty(previousPath) ||
                string.Equals(previousPath, newPath, StringComparison.Ordinal))
                return;

            if (backHistory.Count >= 32)
                backHistory.RemoveAt(0);
            backHistory.Add(previousPath);
            forwardHistory.Clear();
        }

        public void GoBack()
        {
            if (backHistory.Count == 0)
            {
                status = "No previous folder in history";
                return;
            }

            string target = backHistory[backHistory.Count - 1];
            backHistory.RemoveAt(backHistory.Count - 1);
            string origin = currentPath;
            suppressHistoryPush = true;
            try
            {
                NavigateTo(target);
                if (!string.Equals(currentPath, origin, StringComparison.Ordinal))
                {
                    if (forwardHistory.Count >= 32)
                        forwardHistory.RemoveAt(0);
                    forwardHistory.Add(origin);
                }
            }
            finally
            {
                suppressHistoryPush = false;
            }
        }

        public void GoForward()
        {
            if (forwardHistory.Count == 0)
            {
                status = "No forward folder in history";
                return;
            }

            string target = forwardHistory[forwardHistory.Count - 1];
            forwardHistory.RemoveAt(forwardHistory.Count - 1);
            string origin = currentPath;
            suppressHistoryPush = true;
            try
            {
                NavigateTo(target);
                if (!string.Equals(currentPath, origin, StringComparison.Ordinal))
                {
                    if (backHistory.Count >= 32)
                        backHistory.RemoveAt(0);
                    backHistory.Add(origin);
                }
            }
            finally
            {
                suppressHistoryPush = false;
            }
        }

        private bool HandleAltNavigationShortcut(KeyEvent key)
        {
            if ((key.Modifiers & ConsoleModifiers.Alt) == 0 ||
                (key.Modifiers & ConsoleModifiers.Control) != 0)
                return false;

            if (key.Key == ConsoleKeyEx.LeftArrow)
            {
                GoBack();
                return true;
            }
            if (key.Key == ConsoleKeyEx.RightArrow)
            {
                GoForward();
                return true;
            }
            return false;
        }

        private void BeginRenameSelected()
        {
            if (GridRowsForView == 0 || selectedIndex < 0 || selectedIndex >= entries.Count)
            {
                status = "Select a file or folder to rename";
                return;
            }

            FileEntry entry = entries[selectedIndex];
            if (ZonderqOS.Storage.FileStoragePolicy.IsProtectedSystemPath(entry.FullPath, out string protReason))
            {
                status = "Blocked: " + protReason;
                return;
            }
            if (ZonderqOS.Storage.FileStoragePolicy.IsReadOnlyMountPath(entry.FullPath))
            {
                status = "Read-only storage media: cannot rename";
                return;
            }

            modalTargetEntry = entry;
            dialogMode = 3;
            dialogName = entry.Name ?? "";
            status = "Rename '" + entry.Name + "': type new name and press Enter";
        }

        private void BeginDeleteSelected()
        {
            if (GridRowsForView == 0 || selectedIndex < 0 || selectedIndex >= entries.Count)
            {
                status = "Select a file or folder to delete";
                return;
            }

            FileEntry entry = entries[selectedIndex];
            if (ZonderqOS.Storage.FileStoragePolicy.IsProtectedSystemPath(entry.FullPath, out string protReason))
            {
                status = "Blocked: " + protReason;
                return;
            }
            if (ZonderqOS.Storage.FileStoragePolicy.IsReadOnlyMountPath(entry.FullPath))
            {
                status = "Read-only storage media: cannot delete";
                return;
            }

            modalTargetEntry = entry;
            dialogMode = 4;
            dialogName = entry.Name ?? "";
            status = "Confirm delete '" + entry.Name + "' (ENTER confirm, ESC cancel)";
        }

        private void ShowSelectedProperties()
        {
            if (GridRowsForView == 0 || selectedIndex < 0 || selectedIndex >= entries.Count)
            {
                status = "Select an item to view properties";
                return;
            }

            FileEntry entry = entries[selectedIndex];
            modalTargetEntry = entry;
            string sizeDesc;
            if (entry.IsDirectory)
            {
                int childCount = 0;
                try
                {
                    string[] subDirs = Directory.GetDirectories(entry.FullPath);
                    string[] subFiles = Directory.GetFiles(entry.FullPath);
                    childCount = (subDirs != null ? subDirs.Length : 0) + (subFiles != null ? subFiles.Length : 0);
                }
                catch { }
                sizeDesc = childCount + " item(s)";
            }
            else
            {
                long bytes = entry.GetSizeBytes();
                sizeDesc = entry.GetFormattedSize() + " (" + bytes + " bytes)";
            }

            var acl = PermissionManager.GetPermission(entry.FullPath);
            bool ro = ZonderqOS.Storage.FileStoragePolicy.IsReadOnlyMountPath(entry.FullPath);
            bool prot = ZonderqOS.Storage.FileStoragePolicy.IsProtectedSystemPath(entry.FullPath, out _);
            string fsKind = VirtualFs.IsVirtualPath(entry.FullPath) ? "VirtualFS" : "FAT32";

            propertiesSummaryLine1 = "Type: " + entry.FileTypeLabel + "   |   Size: " + sizeDesc;
            propertiesSummaryLine2 = "Path: " + entry.FullPath;
            propertiesSummaryLine3 = "Owner: " + acl.Owner + " (mode " + acl.Perms + ")   |   FS: " + fsKind;
            propertiesSummaryLine4 = "Access: " + (ro ? "Read-Only" : "Read/Write") + (prot ? "  [PROTECTED SYSTEM]" : "");

            dialogMode = 5;
            dialogName = entry.Name ?? "";
            status = "Properties: " + entry.Name;
        }

        private void FinishExtendedDialog()
        {
            if (dialogMode == 3)
                FinishRename();
            else if (dialogMode == 4)
                FinishDeleteConfirmed();
            else
            {
                dialogMode = 0;
                dialogName = "";
                modalTargetEntry = null;
            }
        }

        private void FinishRename()
        {
            FileEntry target = modalTargetEntry;
            string newName = dialogName ?? "";
            if (target == null)
            {
                dialogMode = 0;
                dialogName = "";
                return;
            }

            if (!ZonderqOS.Storage.FileStoragePolicy.ValidateEntryName(newName, out string nameErr))
            {
                status = "Rename error: " + nameErr;
                return;
            }

            if (string.Equals(newName, target.Name, StringComparison.Ordinal))
            {
                dialogMode = 0;
                dialogName = "";
                modalTargetEntry = null;
                status = "Name unchanged";
                return;
            }

            if (!SecurityContext.IsAuthenticated || string.IsNullOrEmpty(SecurityContext.CurrentUser))
            {
                status = "Authentication required to rename";
                dialogMode = 0;
                dialogName = "";
                return;
            }

            string user = SecurityContext.CurrentUser;
            string sourcePath = target.FullPath;
            string destPath = Path.Combine(currentPath, newName).Replace('\\', '/');

            try
            {
                if (ZonderqOS.Storage.FileStoragePolicy.IsProtectedSystemPath(sourcePath, out string protErr))
                {
                    status = "Blocked: " + protErr;
                    dialogMode = 0;
                    return;
                }
                if (ZonderqOS.Storage.FileStoragePolicy.IsReadOnlyMountPath(sourcePath) ||
                    ZonderqOS.Storage.FileStoragePolicy.IsReadOnlyMountPath(destPath))
                {
                    status = "Read-only storage media: rename denied";
                    dialogMode = 0;
                    return;
                }
                if (!PermissionManager.CanWrite(sourcePath, user) ||
                    !PermissionManager.CanWrite(currentPath, user))
                {
                    status = "Permission denied: cannot rename item";
                    dialogMode = 0;
                    return;
                }

                bool caseOnlyRename = string.Equals(newName, target.Name, StringComparison.OrdinalIgnoreCase);
                if (!caseOnlyRename)
                {
                    string[] existingFiles = Directory.GetFiles(currentPath);
                    string[] existingDirs = Directory.GetDirectories(currentPath);
                    if (existingFiles == null || existingDirs == null)
                    {
                        status = "Cannot verify FAT32 names; rename cancelled";
                        return;
                    }
                    if (FileManagerNamePolicy.HasCaseInsensitiveCollision(newName, existingFiles, existingDirs))
                    {
                        status = "Target name already exists (FAT32 collision)";
                        return;
                    }
                }

                ZonderqOS.Storage.FileStoragePolicy.BeginWriteScope(currentPath);
                try
                {
                    if (target.IsDirectory)
                        Directory.Move(sourcePath, destPath);
                    else
                        File.Move(sourcePath, destPath);
                    PermissionManager.MovePermissionsUnder(sourcePath, destPath);
                }
                finally
                {
                    ZonderqOS.Storage.FileStoragePolicy.EndWriteScope(currentPath);
                }

                status = "Renamed '" + target.Name + "' to '" + newName + "'";
                dialogMode = 0;
                dialogName = "";
                modalTargetEntry = null;
                RefreshKeepStatus();
            }
            catch (Exception ex)
            {
                status = "Rename error: " + ex.Message;
                dialogMode = 0;
                dialogName = "";
                modalTargetEntry = null;
            }
        }

        private void FinishDeleteConfirmed()
        {
            FileEntry target = modalTargetEntry;
            dialogMode = 0;
            dialogName = "";
            modalTargetEntry = null;
            if (target == null)
                return;

            if (!SecurityContext.IsAuthenticated || string.IsNullOrEmpty(SecurityContext.CurrentUser))
            {
                status = "Authentication required to delete";
                return;
            }

            string user = SecurityContext.CurrentUser;
            string targetPath = target.FullPath;

            try
            {
                if (ZonderqOS.Storage.FileStoragePolicy.IsProtectedSystemPath(targetPath, out string protErr))
                {
                    status = "Blocked: " + protErr;
                    return;
                }
                if (ZonderqOS.Storage.FileStoragePolicy.IsReadOnlyMountPath(targetPath))
                {
                    status = "Read-only storage media: delete denied";
                    return;
                }
                bool allowed = target.IsDirectory
                    ? PermissionManager.CanDeleteRecursive(targetPath, user)
                    : PermissionManager.CanWrite(targetPath, user);
                if (!allowed || !PermissionManager.CanWrite(currentPath, user))
                {
                    status = "Permission denied: cannot delete '" + target.Name + "'";
                    return;
                }

                ZonderqOS.Storage.FileStoragePolicy.BeginWriteScope(currentPath);
                try
                {
                    if (target.IsDirectory)
                    {
                        Directory.Delete(targetPath, true);
                        PermissionManager.RemovePermissionsUnder(targetPath);
                    }
                    else
                    {
                        File.Delete(targetPath);
                        PermissionManager.RemovePermission(targetPath);
                    }
                }
                finally
                {
                    ZonderqOS.Storage.FileStoragePolicy.EndWriteScope(currentPath);
                }

                status = "Deleted: " + target.Name;
                RefreshKeepStatus();
            }
            catch (Exception ex)
            {
                status = "Delete error: " + ex.Message;
            }
        }

        internal bool HandleToolbarPathBarChips(int x)
        {
            if (view.Width < 308)
                return false;

            int pathX = 180;
            int pathW = view.Width - 188;
            bool showSearchField = view.Width >= 520;
            int searchW = showSearchField ? Math.Min(230, Math.Max(148, pathW / 3)) : 0;
            int crumbAreaW = showSearchField ? Math.Max(60, pathW - searchW - 8) : pathW;

            if (showSearchField && x >= pathX + crumbAreaW + 8 && x < pathX + pathW)
            {
                if (!string.IsNullOrEmpty(searchText) && x >= pathX + pathW - 26)
                {
                    searchText = "";
                    ApplySearchFilter();
                    status = "Search cleared";
                }
                else
                {
                    status = "Type on keyboard to filter files (ESC clears)";
                }
                return true;
            }

            if (x >= pathX && x < pathX + crumbAreaW)
            {
                EnsureBreadcrumbs(Math.Max(24, crumbAreaW - 12));
                int relX = x - (pathX + 6);
                for (int i = 0; i < breadcrumbVisibleCount; i++)
                {
                    if (relX >= breadcrumbX[i] && relX < breadcrumbX[i] + breadcrumbW[i])
                    {
                        string target = breadcrumbVisible[i].FullPath;
                        if (!string.IsNullOrEmpty(target) &&
                            !string.Equals(target, currentPath, StringComparison.Ordinal))
                        {
                            NavigateTo(target);
                        }
                        return true;
                    }
                }
            }

            return false;
        }

        internal void HandleCommandBarClick(int localX, int localY)
        {
            if (localY < 4 || localY >= FileManagerViewLayout.CommandBarHeightV4 - 4)
                return;

            int barW = GridWidthForView;
            // Right-aligned view switcher [Grid][List][Details] + Sort button
            int sortW = barW >= 620 ? 84 : 68;
            int tabW = barW >= 620 ? 58 : 48;
            int rightCursor = barW - 8;

            int sortX = rightCursor - sortW;
            if (localX >= sortX && localX < sortX + sortW) { CycleSortMode(); return; }
            rightCursor = sortX - 8;

            int detailsX = rightCursor - tabW;
            if (localX >= detailsX && localX < detailsX + tabW) { SetViewMode(FileManagerViewMode.Details); return; }
            int listX = detailsX - tabW - 4;
            if (localX >= listX && localX < listX + tabW) { SetViewMode(FileManagerViewMode.List); return; }
            int gridX = listX - tabW - 4;
            if (localX >= gridX && localX < gridX + tabW) { SetViewMode(FileManagerViewMode.Grid); return; }

            int leftLimit = gridX - 8;
            int cx = 8;

            // Back / Forward
            if (cx + 28 <= leftLimit)
            {
                if (localX >= cx && localX < cx + 28) { GoBack(); return; }
                cx += 32;
            }
            if (cx + 28 <= leftLimit)
            {
                if (localX >= cx && localX < cx + 28) { GoForward(); return; }
                cx += 38;
            }

            // + Folder / + File
            int newFolderW = barW >= 780 ? 80 : 62;
            if (cx + newFolderW <= leftLimit)
            {
                if (localX >= cx && localX < cx + newFolderW) { BeginCreate(2); return; }
                cx += newFolderW + 6;
            }
            int newFileW = barW >= 780 ? 64 : 52;
            if (cx + newFileW <= leftLimit)
            {
                if (localX >= cx && localX < cx + newFileW) { BeginCreate(1); return; }
                cx += newFileW + 10;
            }

            // Copy / Cut / Paste
            int actW = barW >= 820 ? 54 : 44;
            if (cx + actW <= leftLimit)
            {
                if (localX >= cx && localX < cx + actW) { CopySelected(false); return; }
                cx += actW + 4;
            }
            if (cx + actW <= leftLimit)
            {
                if (localX >= cx && localX < cx + actW) { CopySelected(true); return; }
                cx += actW + 4;
            }
            int pasteW = barW >= 820 ? 58 : 48;
            if (cx + pasteW <= leftLimit)
            {
                if (localX >= cx && localX < cx + pasteW) { PasteClipboard(); return; }
                cx += pasteW + 10;
            }

            // Rename / Props / Delete
            int renW = barW >= 860 ? 64 : 50;
            if (cx + renW <= leftLimit)
            {
                if (localX >= cx && localX < cx + renW) { BeginRenameSelected(); return; }
                cx += renW + 4;
            }
            int propW = barW >= 860 ? 56 : 46;
            if (cx + propW <= leftLimit)
            {
                if (localX >= cx && localX < cx + propW) { ShowSelectedProperties(); return; }
                cx += propW + 4;
            }
            int delW = barW >= 860 ? 60 : 48;
            if (cx + delW <= leftLimit)
            {
                if (localX >= cx && localX < cx + delW) { BeginDeleteSelected(); return; }
            }
        }

        internal void HandleInspectorClick(int localX, int localY)
        {
            int gridLeft = SidebarWidthForView + 8;
            FileManagerInspectorMetrics inspector = FileManagerViewLayout.ComputeInspector(
                gridLeft, GridWidthForView, view.Width, view.Height);
            if (!inspector.Visible)
                return;

            int panelW = inspector.Width;
            int panelH = GridHeightForView - FileManagerViewLayout.GetCommandBarOffset(GridWidthForView, GridHeightForView);
            int btnW = (panelW - 30) / 2;
            int btnY1 = panelH - 72;
            int btnY2 = panelH - 36;

            bool hasSelection = selectedIndex >= 0 && selectedIndex < entries.Count;
            if (hasSelection)
            {
                if (localY >= btnY1 && localY < btnY1 + 28)
                {
                    if (localX >= 12 && localX < 12 + btnW) { OpenEntry(selectedIndex); return; }
                    if (localX >= 18 + btnW && localX < 18 + btnW * 2) { BeginRenameSelected(); return; }
                }
                if (localY >= btnY2 && localY < btnY2 + 28)
                {
                    if (localX >= 12 && localX < 12 + btnW) { ShowSelectedProperties(); return; }
                    if (localX >= 18 + btnW && localX < 18 + btnW * 2) { BeginDeleteSelected(); return; }
                }
            }
            else if (FileClipboard.HasItem && localY >= btnY2 && localY < btnY2 + 28 &&
                     localX >= 12 && localX < panelW - 12)
            {
                PasteClipboard();
            }
        }

        internal void HandleDetailsHeaderClick(int localX, int tableW)
        {
            int accessColW = tableW >= 540 ? 116 : 0;
            int sizeColW = 86;
            int typeColW = Math.Min(138, Math.Max(0, tableW - accessColW - sizeColW - 190));
            int nameColW = Math.Max(60, tableW - accessColW - sizeColW - typeColW - 36);

            int nameEnd = 34 + nameColW;
            int typeEnd = nameEnd + typeColW;
            int sizeEnd = typeEnd + sizeColW;

            if (localX < nameEnd)
                SetSortMode(0);
            else if (typeColW >= 56 && localX < typeEnd)
                SetSortMode(2);
            else if (localX < sizeEnd)
                SetSortMode(1);
        }

        internal static string FormatFileBytes(long bytes)
        {
            if (bytes < 0) return "--";
            if (bytes < 1024L) return bytes + " B";
            if (bytes < 1024L * 1024L) return (bytes / 1024L) + " KB";
            long wholeMb = bytes / (1024L * 1024L);
            long tenths = ((bytes % (1024L * 1024L)) * 10L) / (1024L * 1024L);
            return wholeMb + "." + tenths + " MB";
        }
    }

    public sealed class FileEntry
    {
        public readonly string Name;
        public readonly string FullPath;
        public readonly bool IsDirectory;
        public readonly IconType Icon;
        public readonly string Extension;
        public readonly string FileTypeLabel;
        private long cachedSizeBytes = -2;

        public FileEntry(string name, string fullPath, bool isDirectory)
        {
            Name = name;
            FullPath = fullPath;
            IsDirectory = isDirectory;
            Icon = FileEntryIconResolver.Resolve(name, isDirectory);
            Extension = isDirectory ? "" : (Path.GetExtension(name ?? "") ?? "").ToLowerInvariant();
            FileTypeLabel = ResolveTypeLabel(Extension, isDirectory);
        }

        public long GetSizeBytes()
        {
            if (IsDirectory)
                return 0;
            if (cachedSizeBytes >= 0)
                return cachedSizeBytes;
            try
            {
                long len = new FileInfo(FullPath).Length;
                cachedSizeBytes = len >= 0 ? len : 0;
            }
            catch
            {
                cachedSizeBytes = 0;
            }
            return cachedSizeBytes;
        }

        public string GetFormattedSize()
        {
            if (IsDirectory)
                return "<DIR>";
            return FileManagerApp.FormatFileBytes(GetSizeBytes());
        }

        private static string ResolveTypeLabel(string ext, bool isDirectory)
        {
            if (isDirectory) return "Folder";
            switch (ext)
            {
                case ".txt": return "Text Document";
                case ".md": return "Markdown";
                case ".conf":
                case ".cfg":
                case ".ini": return "Configuration";
                case ".log": return "Log File";
                case ".sh": return "Shell Script";
                case ".bas": return "BASIC Source";
                case ".cs": return "C# Source";
                case ".elf":
                case ".efi": return "Executable";
                case ".png": return "PNG Image";
                case ".bmp": return "BMP Image";
                case ".jpg":
                case ".jpeg": return "JPEG Image";
                case ".gif": return "GIF Image";
                case ".webp": return "WebP Image";
                case ".zpkg":
                case ".zip": return "Package";
                default: return string.IsNullOrEmpty(ext) ? "File" : (ext.Substring(1).ToUpperInvariant() + " File");
            }
        }
    }

    public sealed class SidebarEntry
    {
        public readonly string Label;
        public readonly string Path;
        public readonly string Detail;
        public readonly IconType Icon;
        public readonly bool Navigable;
        public readonly bool IsSection;
        public readonly bool IsVolume;
        public readonly int PartitionIndex;
        public readonly bool IsMounted;

        private SidebarEntry(string label, string path, IconType icon, string detail, bool navigable,
            bool isSection, bool isVolume, int partitionIndex, bool isMounted)
        {
            Label = label;
            Path = path;
            Icon = icon;
            Detail = detail;
            Navigable = navigable;
            IsSection = isSection;
            IsVolume = isVolume;
            PartitionIndex = partitionIndex;
            IsMounted = isMounted;
        }

        public static SidebarEntry Section(string label)
        {
            return new SidebarEntry(label, null, IconType.List, "", false, true, false, -1, false);
        }

        public static SidebarEntry Location(string label, string path, IconType icon, string detail)
        {
            return new SidebarEntry(label, path, icon, detail, true, false, false, -1, false);
        }

        public static SidebarEntry Device(string label, IconType icon, string detail)
        {
            return new SidebarEntry(label, null, icon, detail, false, false, false, -1, false);
        }

        public static SidebarEntry Volume(string label, int partitionIndex, string path, IconType icon,
            string detail, bool mounted)
        {
            return new SidebarEntry(label, path, icon, detail, mounted, false, true, partitionIndex, mounted);
        }
    }

    internal sealed class FileManagerView : Widget
    {
        private readonly FileManagerApp app;
        private readonly Font font = PCScreenFont.DefaultFont;

        private static Color Chrome => SystemTheme.WindowBackground;
        private static Color ChromeRaised => SystemTheme.SurfaceElevated;
        private static Color ChromeBorder => SystemTheme.Border;
        private static Color Accent => SystemTheme.Accent;
        private static Color ContentBackground => SystemTheme.Surface;
        private static Color SidebarBackground => SystemTheme.SidebarSurface;
        private static Color FooterText => SystemTheme.SecondaryText;
        private static Color MainText => SystemTheme.PrimaryText;
        private static Color SecondaryText => SystemTheme.MutedText;

        public FileManagerView(int x, int y, int width, int height, FileManagerApp owner) : base(x, y, width, height)
        {
            app = owner;
        }

        public override void Render(Canvas canvas)
        {
            if (!Visible)
                return;

            canvas.DrawFilledRectangle(Chrome, X, Y, Width, Height);
            canvas.DrawRectangle(ChromeBorder, X, Y, Width, Height);

            RenderToolbar(canvas);

            int footerY = Y + Height - FileManagerApp.FooterHeight - 4;
            int contentY = Y + FileManagerApp.ContentTop;
            int contentH = app.GridHeightForView;
            int sidebarX = X + 4;
            int sidebarW = app.SidebarWidthForView;
            int gridX = X + sidebarW + 8;
            int gridW = app.GridWidthForView;

            if (sidebarW > 0 && contentH > 0)
            {
                UiPainter.RoundedPanel(canvas, sidebarX, contentY, sidebarW, contentH,
                    UiMetrics.TileRadius, SidebarBackground, ChromeBorder);
                RenderSidebar(canvas, sidebarX, contentY, sidebarW, contentH);
            }

            if (contentH > 0 && gridW > 0)
            {
                int cmdOffset = FileManagerViewLayout.GetCommandBarOffset(gridW, contentH);
                if (cmdOffset > 0)
                {
                    RenderCommandBarV4(canvas, gridX, contentY, gridW, FileManagerViewLayout.CommandBarHeightV4);
                }

                int bodyY = contentY + cmdOffset;
                int bodyH = Math.Max(0, contentH - cmdOffset);
                FileManagerInspectorMetrics inspector = FileManagerViewLayout.ComputeInspector(
                    gridX, gridW, Width, Height);
                int filesW = inspector.Visible ? inspector.ContentWidth : gridW;

                if (bodyH > 0 && filesW > 0)
                {
                    if (app.ViewMode == FileManagerViewMode.Details)
                    {
                        RenderDetailsViewV4(canvas, gridX, bodyY, filesW, bodyH);
                    }
                    else
                    {
                        UiPainter.RoundedPanel(canvas, gridX, bodyY, filesW, bodyH,
                            UiMetrics.TileRadius, ContentBackground, ChromeBorder);
                        Grid(canvas, gridX, bodyY, filesW, bodyH);
                    }
                }

                if (inspector.Visible && bodyH >= 120)
                {
                    RenderInspectorPaneV4(canvas, inspector.X, bodyY, inspector.Width, bodyH);
                }
            }

            RenderFooter(canvas, footerY);

            if (app.ContextMenuVisible)
                Menu(canvas);
            if (app.IsTransferOverlayVisible)
                RenderTransferOverlayV4(canvas);
            if (app.DialogMode != 0)
                Dialog(canvas);
        }

        private void RenderToolbar(Canvas canvas)
        {
            // A firmware mode can be shorter than the normal 40px toolbar.
            // Never submit a negative rectangle or paint controls outside
            // the actual client. The same height gate applies to hit-testing.
            if (Width <= 8 || Height <= 4)
                return;
            UiPainter.RoundedPanel(canvas, X + 4, Y + 4, Width - 8, Math.Min(40, Height - 4),
                UiMetrics.TileRadius, ChromeRaised, ChromeBorder);
            if (app.ToolbarButtonCountForView > 0)
                ToolbarButton(canvas, IconType.ArrowUp, 8);
            if (app.ToolbarButtonCountForView > 1)
                ToolbarButton(canvas, IconType.Start, 50);
            if (app.ToolbarButtonCountForView > 2)
                ToolbarButton(canvas, IconType.Refresh, 92);
            if (app.ToolbarButtonCountForView > 3)
                ToolbarButton(canvas, IconType.Search, 134);

            // The location bar begins after four 36px buttons. Hide it
            // instead of drawing 120px past the right edge on tiny clients.
            if (Width >= 308 && Height >= 44)
            {
                int pathX = X + 180;
                // Reserve the same 8px right inset as the toolbar background.
                // At 300-307px a forced 120px bar overran the client edge.
                int pathW = Width - 188;
                bool showSearch = Width >= 520;
                int searchW = showSearch ? Math.Min(230, Math.Max(148, pathW / 3)) : 0;
                int crumbBoxW = showSearch ? Math.Max(64, pathW - searchW - 8) : pathW;

                // Interactive V4 Breadcrumb bar
                Color crumbBg = SystemTheme.InputBackground;
                UiPainter.RoundedPanel(canvas, pathX, Y + 8, crumbBoxW, 32,
                    UiMetrics.ButtonRadius, crumbBg, ChromeBorder);
                RenderBreadcrumbsV4(canvas, pathX + 6, Y + 12, Math.Max(20, crumbBoxW - 12), 24, crumbBg);

                if (showSearch)
                {
                    int searchX = pathX + crumbBoxW + 8;
                    string placeholder = "Filter files...";
                    UiComponents.DrawSearchField(canvas, searchX, Y + 8, searchW, 32,
                        app.SearchText, placeholder, !string.IsNullOrEmpty(app.SearchText));
                    if (!string.IsNullOrEmpty(app.SearchText) && searchW >= 110)
                    {
                        int clearX = searchX + searchW - 22;
                        UiPainter.RoundedPanel(canvas, clearX, Y + 14, 16, 20, 4,
                            SystemTheme.ButtonBackground, ChromeBorder);
                        ModernFontAtlas.DrawTextCentered(canvas, "x", clearX, Y + 17, 16,
                            ModernFontSize.Small, SecondaryText, SystemTheme.ButtonBackground);
                    }
                }
                else if (!string.IsNullOrEmpty(app.SearchText) && pathW >= 250)
                {
                    int miniW = Math.Min(150, pathW / 3);
                    int miniX = pathX + pathW - miniW - 6;
                    UiComponents.DrawSearchField(canvas, miniX, Y + 11, miniW, 26,
                        app.SearchText, "Filter", true);
                }
            }
        }

        private void RenderBreadcrumbsV4(Canvas canvas, int x, int y, int width, int height, Color barBg)
        {
            app.EnsureBreadcrumbs(width);
            int count = app.VisibleBreadcrumbCount;
            if (count <= 0)
            {
                ModernFontAtlas.DrawTextClipped(canvas, app.CurrentPath ?? "/", x + 4, y + 4,
                    Math.Max(16, width - 8), ModernFontSize.Small, MainText, barBg);
                return;
            }

            BreadcrumbSegment[] segs = app.VisibleBreadcrumbs;
            int[] xs = app.VisibleBreadcrumbX;
            int[] ws = app.VisibleBreadcrumbW;

            for (int i = 0; i < count; i++)
            {
                bool isLast = i == count - 1;
                int px = x + xs[i];
                int pw = ws[i];
                if (px + pw > x + width)
                    pw = Math.Max(20, x + width - px);

                Color pillBg = isLast
                    ? SystemTheme.SurfaceSelected
                    : (segs[i].IsEllipsis ? SystemTheme.PanelSurface : SystemTheme.ButtonBackground);
                Color pillBorder = isLast ? SystemTheme.AccentBorder : ChromeBorder;
                Color textColor = isLast ? MainText : (segs[i].IsEllipsis ? SecondaryText : SystemTheme.SecondaryText);

                UiPainter.RoundedPanel(canvas, px, y, pw, height, 6, pillBg, pillBorder);
                if (isLast && pw >= 24)
                    canvas.DrawFilledRectangle(Accent, px + 6, y + height - 2, Math.Max(8, pw - 12), 2);

                ModernFontAtlas.DrawTextCentered(canvas, segs[i].Label, px + 4, y + 5,
                    Math.Max(10, pw - 8), ModernFontSize.Small, textColor, pillBg);

                if (i + 1 < count)
                {
                    int sepX = px + pw + 3;
                    if (sepX + 8 <= x + width)
                    {
                        ModernFontAtlas.DrawText(canvas, ">", sepX, y + 5,
                            ModernFontSize.Small, SecondaryText, barBg);
                    }
                }
            }
        }

        private void RenderCommandBarV4(Canvas canvas, int x, int y, int width, int height)
        {
            UiComponents.DrawToolbarStrip(canvas, x, y, width, height);

            int btnY = y + 6;
            int btnH = Math.Max(22, height - 12);
            bool hasSelection = app.SelectedIndex >= 0 && app.SelectedIndex < app.Entries.Count;
            bool hasClipboard = FileClipboard.HasItem;

            // Right-aligned view mode segmented switcher [Grid][List][Details] + Sort button
            int sortW = width >= 620 ? 84 : 68;
            int tabW = width >= 620 ? 58 : 48;
            int rightCursor = x + width - 8;

            int sortX = rightCursor - sortW;
            string sortLabel = width >= 620 ? ("Sort: " + app.SortModeLabel) : app.SortModeLabel;
            UiControls.DrawButton(canvas, sortX, btnY, sortW, btnH, sortLabel, null, UiButtonVariant.Secondary, false);
            rightCursor = sortX - 8;

            int detailsX = rightCursor - tabW;
            int listX = detailsX - tabW - 4;
            int gridX = listX - tabW - 4;

            UiControls.DrawTabPill(canvas, gridX, btnY, tabW, btnH, "Grid",
                app.ViewMode == FileManagerViewMode.Grid, false);
            UiControls.DrawTabPill(canvas, listX, btnY, tabW, btnH, "List",
                app.ViewMode == FileManagerViewMode.List, false);
            UiControls.DrawTabPill(canvas, detailsX, btnY, tabW, btnH, width >= 620 ? "Details" : "Det",
                app.ViewMode == FileManagerViewMode.Details, false);

            int leftLimit = gridX - 8;
            int cx = x + 8;

            // Back / Forward history controls
            if (cx + 28 <= leftLimit)
            {
                DrawCommandChipV4(canvas, cx, btnY, 28, btnH, "<", app.CanGoBack, UiButtonVariant.Secondary);
                cx += 32;
            }
            if (cx + 28 <= leftLimit)
            {
                DrawCommandChipV4(canvas, cx, btnY, 28, btnH, ">", app.CanGoForward, UiButtonVariant.Secondary);
                cx += 34;
                if (cx < leftLimit)
                    canvas.DrawLine(ChromeBorder, cx, btnY + 4, cx, btnY + btnH - 4);
                cx += 4;
            }

            // Primary creation actions
            int newFolderW = width >= 780 ? 80 : 62;
            if (cx + newFolderW <= leftLimit)
            {
                DrawCommandChipV4(canvas, cx, btnY, newFolderW, btnH,
                    width >= 780 ? "+ Folder" : "+ Dir", true, UiButtonVariant.Primary);
                cx += newFolderW + 6;
            }
            int newFileW = width >= 780 ? 64 : 52;
            if (cx + newFileW <= leftLimit)
            {
                DrawCommandChipV4(canvas, cx, btnY, newFileW, btnH,
                    "+ File", true, UiButtonVariant.Secondary);
                cx += newFileW + 6;
                if (cx < leftLimit)
                    canvas.DrawLine(ChromeBorder, cx, btnY + 4, cx, btnY + btnH - 4);
                cx += 4;
            }

            // Clipboard group
            int actW = width >= 820 ? 54 : 44;
            if (cx + actW <= leftLimit)
            {
                DrawCommandChipV4(canvas, cx, btnY, actW, btnH, "Copy", hasSelection, UiButtonVariant.Secondary);
                cx += actW + 4;
            }
            if (cx + actW <= leftLimit)
            {
                DrawCommandChipV4(canvas, cx, btnY, actW, btnH, "Cut", hasSelection, UiButtonVariant.Secondary);
                cx += actW + 4;
            }
            int pasteW = width >= 820 ? 58 : 48;
            if (cx + pasteW <= leftLimit)
            {
                DrawCommandChipV4(canvas, cx, btnY, pasteW, btnH, "Paste", hasClipboard,
                    hasClipboard ? UiButtonVariant.Primary : UiButtonVariant.Secondary);
                cx += pasteW + 6;
                if (cx < leftLimit)
                    canvas.DrawLine(ChromeBorder, cx, btnY + 4, cx, btnY + btnH - 4);
                cx += 4;
            }

            // Selection mutation & metadata group
            int renW = width >= 860 ? 64 : 50;
            if (cx + renW <= leftLimit)
            {
                DrawCommandChipV4(canvas, cx, btnY, renW, btnH, width >= 860 ? "Rename" : "Ren",
                    hasSelection, UiButtonVariant.Secondary);
                cx += renW + 4;
            }
            int propW = width >= 860 ? 56 : 46;
            if (cx + propW <= leftLimit)
            {
                DrawCommandChipV4(canvas, cx, btnY, propW, btnH, width >= 860 ? "Props" : "Info",
                    hasSelection, UiButtonVariant.Secondary);
                cx += propW + 4;
            }
            int delW = width >= 860 ? 60 : 48;
            if (cx + delW <= leftLimit)
            {
                DrawCommandChipV4(canvas, cx, btnY, delW, btnH, width >= 860 ? "Delete" : "Del",
                    hasSelection, hasSelection ? UiButtonVariant.Danger : UiButtonVariant.Secondary);
            }
        }

        private static void DrawCommandChipV4(Canvas canvas, int x, int y, int w, int h,
            string text, bool enabled, UiButtonVariant variant)
        {
            if (enabled)
            {
                UiControls.DrawButton(canvas, x, y, w, h, text, null, variant, false);
                return;
            }

            Color bg = UiPalette.DisabledSurface;
            UiPainter.RoundedPanel(canvas, x, y, w, h, UiMetrics.ButtonRadius, bg, SystemTheme.Border);
            ModernFontAtlas.DrawTextCentered(canvas, text, x + 3, y + Math.Max(2, (h - 14) / 2),
                Math.Max(10, w - 6), ModernFontSize.Small, UiPalette.DisabledText, bg);
        }

        private void RenderSidebar(Canvas canvas, int x, int y, int width, int height)
        {
            int itemY = y + 8;
            List<SidebarEntry> items = app.SidebarEntries;

            for (int i = 0; i < items.Count; i++)
            {
                SidebarEntry entry = items[i];
                int rowHeight = entry.IsSection ? FileManagerApp.SidebarSectionHeight : FileManagerApp.SidebarItemHeight;
                if (itemY + rowHeight > y + height)
                    break;

                if (entry.IsSection)
                {
                    if (width >= 96)
                    {
                        ModernFontAtlas.DrawTextClipped(canvas, entry.Label, x + 12, itemY + 4,
                            Math.Max(20, width - 24), ModernFontSize.Small, Accent, SidebarBackground);
                        canvas.DrawLine(ChromeBorder, x + 10, itemY + rowHeight - 2,
                            x + width - 10, itemY + rowHeight - 2);
                    }
                    itemY += rowHeight;
                    continue;
                }

                bool active = IsEntryActive(entry);
                Color rowBg = active ? SystemTheme.SurfaceSelected : SidebarBackground;
                if (active)
                {
                    UiPainter.RoundedPanel(canvas, x + 6, itemY + 2, width - 12, rowHeight - 4,
                        UiMetrics.ButtonRadius, rowBg, SystemTheme.AccentBorder);
                    UiPainter.RoundedFill(canvas, x + 8, itemY + 8, 3, rowHeight - 16, 1, Accent);
                }

                int iconY = itemY + 6;
                IconManager.DrawBadge(canvas, entry.Icon, x + 14, iconY, 24, 6);

                int actionReserve = entry.IsVolume && entry.PartitionIndex > 0 ? 30 : 0;
                // At 96-139px the icon and volume M/U control remain
                // available; text would overlap the mount control.
                if (width >= 140)
                {
                    int textW = Math.Max(20, width - 52 - actionReserve);
                    ModernFontAtlas.DrawTextClipped(canvas, entry.Label, x + 44, itemY + 4,
                        textW, ModernFontSize.Small, active ? MainText : SystemTheme.SecondaryText, rowBg);
                    SmallTextRenderer.DrawClipped(canvas, entry.Detail, x + 44, itemY + 22,
                        textW, active ? Accent : SecondaryText);
                }

                if (entry.IsVolume && entry.PartitionIndex > 0)
                {
                    int actionX = x + width - 27;
                    Color actionBackground = entry.IsMounted
                        ? (SystemTheme.IsLightTheme ? Color.FromArgb(248, 224, 228) : Color.FromArgb(72, 36, 42))
                        : SystemTheme.AccentSoft;
                    Color actionBorder = entry.IsMounted
                        ? SystemTheme.Error
                        : SystemTheme.AccentBorder;
                    UiPainter.RoundedPanel(canvas, actionX, itemY + 7, 20, 22, 5, actionBackground, actionBorder);
                    ModernFontAtlas.DrawTextCentered(canvas, entry.IsMounted ? "U" : "M",
                        actionX, itemY + 11, 20, ModernFontSize.Small,
                        entry.IsMounted ? SystemTheme.Error : MainText, actionBackground);
                }

                itemY += rowHeight;
            }

            // Responsive bottom summary card in sidebar when vertical space allows
            int remainingH = (y + height) - itemY;
            if (width >= 148 && remainingH >= 88)
            {
                int cardH = Math.Min(92, remainingH - 12);
                int cardY = y + height - cardH - 8;
                app.CountEntryKinds(out int folders, out int files);
                UiComponents.DrawDashboardCard(canvas, x + 8, cardY, width - 16, cardH, "SUMMARY", Accent);
                Color cardBg = SystemTheme.PanelSurface;
                ModernFontAtlas.DrawTextClipped(canvas, folders + " dirs  |  " + files + " files",
                    x + 18, cardY + 34, width - 36, ModernFontSize.Small, MainText, cardBg);
                string clipText = FileClipboard.HasItem
                    ? ((FileClipboard.IsCut ? "Cut: " : "Copy: ") + (FileClipboard.DisplayName ?? ""))
                    : ("View: " + app.ViewModeLabel);
                ModernFontAtlas.DrawTextClipped(canvas, clipText,
                    x + 18, cardY + 56, width - 36, ModernFontSize.Small,
                    FileClipboard.HasItem ? SystemTheme.Success : SecondaryText, cardBg);
            }
        }

        private bool IsEntryActive(SidebarEntry entry)
        {
            return entry != null && FileManagerPathMatcher.IsActive(app.CurrentPath, entry.Path);
        }

        private void RenderFooter(Canvas canvas, int footerY)
        {
            // The footer is optional on tiny firmware framebuffers. Its
            // 24px background must not be drawn with a negative width or
            // above the top of the view.
            if (Width <= 8 || Height < FileManagerApp.FooterHeight + 4)
                return;
            int footerX = X + 4;
            int footerW = Width - 8;
            Color footerBg = SystemTheme.SurfaceElevated;

            UiPainter.RoundedPanel(canvas, footerX, footerY, footerW, FileManagerApp.FooterHeight,
                6, footerBg, ChromeBorder);

            string statusText = app.Status ?? "";
            string hint = Width >= 920
                ? (app.ViewModeLabel + "  |  Sort: " + app.SortModeLabel + "  |  F3 View  F7 New Dir  F2 Rename  F4 Props  Del Delete")
                : (Width >= 620
                    ? (app.ViewModeLabel + "  |  F3 View  F7 Dir  F2 Ren  F4 Props")
                    : "F3 VIEW  F5 REFRESH");

            if (Width >= 460)
            {
                Color dotColor = ResolveStatusDotColor(statusText);
                UiPainter.RoundedFill(canvas, footerX + 10, footerY + 9, 6, 6, 3, dotColor);

                int hintW = ModernFontAtlas.MeasureWidth(hint, ModernFontSize.Small);
                int hintX = Math.Max(X + Width / 2, X + Width - 14 - hintW);
                int hintMaxWidth = Math.Max(0, X + Width - 10 - hintX);
                int statusX = X + 24;
                int statusMaxWidth = Math.Max(0, Math.Min(hintX - statusX - 12,
                    X + Width - 10 - statusX));

                // Optional live clipboard badge on wide status bars
                if (FileClipboard.HasItem && Width >= 820 && statusMaxWidth > 220)
                {
                    string clipBadge = (FileClipboard.IsCut ? "CUT: " : "COPY: ") + (FileClipboard.DisplayName ?? "");
                    int clipW = Math.Min(170, Math.Max(84, ModernFontAtlas.MeasureWidth(clipBadge, ModernFontSize.Small) + 22));
                    int clipX = hintX - clipW - 12;
                    if (clipX > statusX + 120)
                    {
                        UiComponents.DrawStatusBadge(canvas, clipX, footerY + 3, clipW, 18,
                            clipBadge, FileClipboard.IsCut ? SystemTheme.Warning : SystemTheme.Success);
                        statusMaxWidth = Math.Max(0, clipX - statusX - 10);
                    }
                }

                if (statusMaxWidth > 0)
                    ModernFontAtlas.DrawTextClipped(canvas, statusText,
                        statusX, footerY + 5, statusMaxWidth, ModernFontSize.Small, MainText, footerBg);
                if (hintMaxWidth > 0)
                    ModernFontAtlas.DrawTextClipped(canvas, hint,
                        hintX, footerY + 5, hintMaxWidth, ModernFontSize.Small, SecondaryText, footerBg);
                return;
            }

            int smallHintWidth = SmallTextRenderer.Width(hint);
            int smallHintX = Math.Max(X + Width / 2, X + Width - 10 - smallHintWidth);
            int smallHintMaxWidth = Math.Max(0, X + Width - 10 - smallHintX);
            int smallStatusX = X + 10;
            // A forced 18px label overran the right edge on very narrow
            // clients. Never request text beyond the actual footer bounds.
            int smallStatusMaxWidth = Math.Max(0, Math.Min(smallHintX - smallStatusX - 12,
                X + Width - 10 - smallStatusX));
            int textY = footerY + 8;

            if (smallStatusMaxWidth > 0)
                SmallTextRenderer.DrawClipped(canvas, statusText,
                    smallStatusX, textY, smallStatusMaxWidth, FooterText);
            if (smallHintMaxWidth > 0)
                SmallTextRenderer.DrawClipped(canvas, hint,
                    smallHintX, textY, smallHintMaxWidth, SecondaryText);
        }

        private static Color ResolveStatusDotColor(string status)
        {
            if (string.IsNullOrEmpty(status))
                return Accent;
            if (status.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                status.IndexOf("denied", StringComparison.OrdinalIgnoreCase) >= 0 ||
                status.IndexOf("Blocked", StringComparison.OrdinalIgnoreCase) >= 0 ||
                status.IndexOf("unavailable", StringComparison.OrdinalIgnoreCase) >= 0)
                return SystemTheme.Error;
            if (status.IndexOf("Cut:", StringComparison.OrdinalIgnoreCase) >= 0 ||
                status.IndexOf("Confirm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                status.IndexOf("Read-only", StringComparison.OrdinalIgnoreCase) >= 0)
                return SystemTheme.Warning;
            if (status.IndexOf("Created", StringComparison.OrdinalIgnoreCase) >= 0 ||
                status.IndexOf("Renamed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                status.IndexOf("Pasted", StringComparison.OrdinalIgnoreCase) >= 0 ||
                status.IndexOf("Moved", StringComparison.OrdinalIgnoreCase) >= 0 ||
                status.IndexOf("Copied", StringComparison.OrdinalIgnoreCase) >= 0)
                return SystemTheme.Success;
            return Accent;
        }

        private void Grid(Canvas canvas, int x, int y, int width, int height)
        {
            // The remaining strip below the toolbar is too short for even
            // the compact 40px tile; keep it noninteractive and unpainted.
            if (height < FileManagerApp.MinPartialTileHeight)
                return;
            if (app.ViewMode == FileManagerViewMode.Details)
            {
                RenderDetailsViewV4(canvas, x, y, width, height);
                return;
            }
            if (app.IsListViewMode)
            {
                RenderListView(canvas, x, y, width, height);
                return;
            }

            if (app.Entries.Count == 0 && width >= 180 && height >= 110)
            {
                bool filtering = !string.IsNullOrEmpty(app.SearchText);
                UiComponents.DrawEmptyState(canvas, x + 16, y + 16, width - 32, Math.Min(170, height - 32),
                    filtering ? IconType.Search : IconType.Folder,
                    filtering ? "No matching files" : "This folder is empty",
                    filtering ? ("No items match '" + app.SearchText + "' (press ESC to clear)") : "Press F7 to create a folder or F8 to create a file");
                return;
            }

            int iconSize = 42;
            int tileWidth = Math.Min(FileManagerApp.TileWidth, width);
            int cols = Math.Max(1, (width + FileManagerApp.TileGap) /
                (FileManagerApp.TileWidth + FileManagerApp.TileGap));
            int rows = Math.Min(app.GridRowsForView,
                (int)Math.Max(1L, ((long)height + FileManagerApp.TileHeight + FileManagerApp.TileGap - FileManagerApp.MinPartialTileHeight) /
                    (FileManagerApp.TileHeight + FileManagerApp.TileGap)));
            int count = cols * rows;

            for (int i = 0; i < count; i++)
            {
                int index = app.ScrollIndex + i;
                if (index >= app.Entries.Count)
                    break;

                FileEntry entry = app.Entries[index];
                int tileX = x + i % cols * (FileManagerApp.TileWidth + FileManagerApp.TileGap);
                int tileY = y + i / cols * (FileManagerApp.TileHeight + FileManagerApp.TileGap);
                // The minimum 320x220 window leaves only 88px for the 94px
                // tile. Never paint its selection into the footer below.
                int visibleTileHeight = Math.Min(FileManagerApp.TileHeight, y + height - tileY);
                if (visibleTileHeight <= 0)
                    break;

                bool selected = index == app.SelectedIndex;
                Color tileBg = selected ? SystemTheme.SurfaceSelected : SystemTheme.PanelSurface;
                Color tileBorder = selected ? SystemTheme.AccentBorder : ChromeBorder;

                if (visibleTileHeight >= 32 && tileWidth >= 32)
                {
                    UiPainter.RoundedPanel(canvas, tileX, tileY, tileWidth, visibleTileHeight,
                        UiMetrics.TileRadius, tileBg, tileBorder);
                }

                if (selected)
                {
                    canvas.DrawFilledRectangle(Accent, tileX, tileY, Math.Min(3, tileWidth), visibleTileHeight);
                    if (tileWidth >= 32)
                        canvas.DrawFilledRectangle(Accent, tileX + 8, tileY + 1, Math.Max(4, tileWidth - 16), 2);
                }

                if (visibleTileHeight < iconSize + 33 || tileWidth < 88)
                {
                    // A short grid or narrow framebuffer cannot contain the
                    // full icon and label. Clip both to the painted tile.
                    if (visibleTileHeight >= 32 && tileWidth >= 32)
                    {
                        int compactIconSize = Math.Min(24, tileWidth - 8);
                        IconManager.DrawScaled(canvas, ResolveEntryIcon(entry),
                            tileX + 6, tileY + 7, compactIconSize, compactIconSize);
                        if (tileWidth >= 48)
                            SmallTextRenderer.DrawClipped(canvas, entry.Name ?? "",
                                tileX + 36, tileY + 17, tileWidth - 42,
                                selected ? Color.WhiteSmoke : MainText);
                    }
                }
                else
                {
                    int badgeSize = 44;
                    int iconX = tileX + (tileWidth - badgeSize) / 2;
                    IconManager.DrawBadge(canvas, ResolveEntryIcon(entry),
                        iconX, tileY + 8, badgeSize, 11);

                    ModernFontAtlas.DrawTextCentered(canvas, entry.Name ?? "",
                        tileX + 6, tileY + badgeSize + 13,
                        Math.Max(16, tileWidth - 12), ModernFontSize.Small,
                        selected ? MainText : SystemTheme.SecondaryText, tileBg);

                    if (visibleTileHeight >= 88)
                    {
                        string sub = entry.IsDirectory ? "Folder" : entry.GetFormattedSize();
                        SmallTextRenderer.DrawCentered(canvas, sub,
                            tileX + 6, tileY + badgeSize + 31,
                            Math.Max(16, tileWidth - 12), selected ? Accent : SecondaryText);
                    }
                }
            }
        }

        private static IconType ResolveEntryIcon(FileEntry entry)
        {
            if (entry == null)
                return IconType.File;
            return entry.Icon;
        }

        private static Color ResolveTypeAccent(FileEntry entry)
        {
            if (entry == null)
                return SystemTheme.MutedText;
            if (entry.IsDirectory)
                return SystemTheme.Accent;
            switch (entry.Extension)
            {
                case ".txt":
                case ".md":
                case ".log":
                    return SystemTheme.Success;
                case ".png":
                case ".bmp":
                case ".jpg":
                case ".jpeg":
                case ".gif":
                case ".webp":
                    return Color.FromArgb(196, 128, 255);
                case ".sh":
                case ".cs":
                case ".bas":
                case ".elf":
                case ".efi":
                    return SystemTheme.Warning;
                case ".conf":
                case ".cfg":
                case ".ini":
                    return Color.FromArgb(88, 196, 224);
                default:
                    return SystemTheme.SecondaryText;
            }
        }

        private void ToolbarButton(Canvas canvas, IconType type, int offset)
        {
            int buttonX = X + offset;
            Color bg = SystemTheme.ButtonBackground;
            UiPainter.RoundedPanel(canvas, buttonX, Y + 7, 36, 30,
                UiMetrics.ButtonRadius, bg, UiPalette.Border);
            IconManager.DrawTinted(canvas, type, buttonX + 9, Y + 13, 18, 18, MainText, bg);
        }

        private void Menu(Canvas canvas)
        {
            if (!app.CanShowContextMenu)
                return;
            int x = X + app.ContextMenuX;
            int y = Y + app.ContextMenuY;

            int menuWidth = app.ContextMenuWidthForView;
            int menuHeight = app.ContextMenuHeightForView;
            int rowHeight = app.ContextMenuItemHeightForView;

            UiPainter.Shadow(canvas, x, y, menuWidth, menuHeight, UiMetrics.MenuRadius);
            UiPainter.RoundedPanel(canvas, x, y, menuWidth, menuHeight, UiMetrics.MenuRadius,
                UiPalette.SurfaceRaised, UiPalette.Border);

            bool canEdit = app.GridRowsForView > 0;
            bool selected = canEdit && app.SelectedIndex >= 0 && app.SelectedIndex < app.Entries.Count;
            DrawMenuItem(canvas, "Copy", "Ctrl+C", x, y + 0 * rowHeight, selected, 0);
            DrawMenuItem(canvas, "Cut", "Ctrl+X", x, y + 1 * rowHeight, selected, 1);
            DrawMenuItem(canvas, "Paste", "Ctrl+V", x, y + 2 * rowHeight, canEdit && FileClipboard.HasItem, 2);
            canvas.DrawLine(SystemTheme.Border, x + 8, y + 3 * rowHeight,
                x + menuWidth - 8, y + 3 * rowHeight);
            DrawMenuItem(canvas, "New file", "", x, y + 3 * rowHeight, canEdit, 3);
            DrawMenuItem(canvas, "New folder", "", x, y + 4 * rowHeight, canEdit, 4);
            DrawMenuItem(canvas, "Refresh", "F5", x, y + 5 * rowHeight, true, 5);
            DrawMenuItem(canvas, "Go up", "Backspace", x, y + 6 * rowHeight, true, 6);
        }

        private void DrawMenuItem(Canvas canvas, string text, string shortcut, int x, int y, bool enabled, int index)
        {
            bool highlighted = enabled && app.ContextMenuSelection == index;
            Color rowBg = highlighted ? SystemTheme.SurfaceHover : UiPalette.SurfaceRaised;
            if (highlighted)
                UiPainter.RoundedFill(canvas, x + 4, y + 1,
                    Math.Max(1, app.ContextMenuWidthForView - 8),
                    Math.Max(1, app.ContextMenuItemHeightForView - 2),
                    UiMetrics.TileRadius, rowBg);
            Color color = enabled ? MainText : UiPalette.DisabledText;
            int menuWidth = app.ContextMenuWidthForView;
            int textOffset = Math.Max(0, (app.ContextMenuItemHeightForView - 9) / 2);
            // At 24-159px there is no room for shortcut labels. Clip the
            // action name and never draw a shortcut left of the menu.
            bool showShortcut = !string.IsNullOrEmpty(shortcut) && menuWidth >= 160;
            int shortcutWidth = showShortcut ? SmallTextRenderer.Width(shortcut) : 0;
            int labelWidth = Math.Max(0, menuWidth - 20 -
                (showShortcut ? shortcutWidth + 10 : 0));

            if (app.ContextMenuItemHeightForView >= 22 && menuWidth >= 160)
            {
                int modernY = y + Math.Max(2, (app.ContextMenuItemHeightForView - 14) / 2);
                if (labelWidth > 0)
                    ModernFontAtlas.DrawTextClipped(canvas, text, x + 12, modernY, labelWidth,
                        ModernFontSize.Small, color, rowBg);
                if (showShortcut)
                    ModernFontAtlas.DrawTextRight(canvas, shortcut, x + menuWidth - 10, modernY,
                        Math.Max(24, shortcutWidth + 16), ModernFontSize.Small,
                        enabled ? SecondaryText : UiPalette.DisabledText, rowBg);
                return;
            }

            if (labelWidth > 0)
                SmallTextRenderer.DrawClipped(canvas, text,
                    x + 10, y + textOffset, labelWidth, color);

            if (showShortcut)
                SmallTextRenderer.Draw(canvas, shortcut,
                    x + menuWidth - shortcutWidth - 10, y + textOffset,
                    enabled ? SecondaryText : UiPalette.DisabledText);
        }

        private void Dialog(Canvas canvas)
        {
            if (app.DialogMode >= 4)
            {
                RenderExtendedDialog(canvas);
                return;
            }

            if (Width >= 460 && Height >= 260)
            {
                RenderModernInputDialogV4(canvas);
                return;
            }

            // The old 280x126 minimum escaped the client on 240px displays
            // and when an existing window was shrunk after a mode change.
            // Keep even the 4px shadow inside the actual view.
            int width = Math.Min(430, Math.Max(0, Width - 16));
            int height = Math.Min(126, Math.Max(0, Height - 16));
            if (width < 32 || height < 28)
                return;
            int x = X + (Width - width) / 2;
            int y = Y + (Height - height) / 2;

            UiPainter.Shadow(canvas, x, y, width, height, UiMetrics.MenuRadius);
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.MenuRadius,
                SystemTheme.SurfaceElevated, Accent);

            string title = app.DialogMode == 1 ? "New file" : (app.DialogMode == 2 ? "New folder" : "Rename item");
            SmallTextRenderer.DrawClipped(canvas, title, x + 12, y + 12,
                width - 24, MainText);

            // Compact the input field vertically; omit it rather than draw
            // beyond the client when the framebuffer is extremely short.
            int fieldY = y + Math.Min(42, Math.Max(24, height - 40));
            int fieldHeight = Math.Min(30, Math.Max(0, height - (fieldY - y) - 8));
            if (width >= 48 && fieldHeight >= 18)
            {
                UiPainter.Input(canvas, x + 12, fieldY, width - 24, fieldHeight, true);
                string dialogName = app.DialogName ?? string.Empty;
                int textX = x + 18;
                int textY = fieldY + Math.Min(12, fieldHeight - 9);
                int maxTextWidth = width - 36;
                Color textColor = MainText;
                SmallTextRenderer.DrawClipped(canvas, dialogName,
                    textX, textY, maxTextWidth, textColor);
                int caretX = textX + (dialogName.Length > 0 ? SmallTextRenderer.Width(dialogName) + 1 : 0);
                if (caretX + 5 <= textX + maxTextWidth)
                    SmallTextRenderer.Draw(canvas, "_", caretX, textY, textColor);
            }

            if (height >= 108 && width >= 200)
                SmallTextRenderer.DrawClipped(canvas,
                    app.DialogMode == 3 ? "ENTER RENAME   ESC CANCEL" : "ENTER CREATE   ESC CANCEL",
                    x + 12, y + 94, width - 24, SecondaryText);
        }

        private void RenderModernInputDialogV4(Canvas canvas)
        {
            int width = Math.Min(500, Width - 32);
            int height = 216;
            int x = X + (Width - width) / 2;
            int y = Y + (Height - height) / 2;
            Color dlgBg = SystemTheme.SurfaceElevated;

            UiPainter.Shadow(canvas, x, y, width, height, UiMetrics.WindowRadius);
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.WindowRadius, dlgBg, SystemTheme.AccentBorder);
            UiPainter.RoundedTop(canvas, x + 1, y + 1, width - 2, 42, UiMetrics.WindowRadius - 1, SystemTheme.WindowTitlebar);
            canvas.DrawFilledRectangle(Accent, x + 12, y + 1, width - 24, 2);

            bool isRename = app.DialogMode == 3;
            bool isFolder = app.DialogMode == 2;
            IconType icon = isFolder ? IconType.Folder : (isRename && app.ModalTargetEntry != null ? ResolveEntryIcon(app.ModalTargetEntry) : IconType.File);
            string title = isRename ? "Rename Item" : (isFolder ? "Create New Folder" : "Create New File");
            string subtitle = isRename
                ? ("Target: " + (app.ModalTargetEntry?.FullPath ?? app.CurrentPath))
                : ("Location: " + (app.CurrentPath ?? "/"));

            IconManager.DrawBadge(canvas, icon, x + 14, y + 9, 26, 6);
            ModernFontAtlas.DrawTextClipped(canvas, title, x + 48, y + 13, width - 64,
                ModernFontSize.Body, MainText, SystemTheme.WindowTitlebar);

            ModernFontAtlas.DrawTextClipped(canvas, subtitle, x + 18, y + 54, width - 36,
                ModernFontSize.Small, SecondaryText, dlgBg);
            ModernFontAtlas.DrawTextClipped(canvas, isRename ? "New name:" : "Enter name:", x + 18, y + 76, width - 36,
                ModernFontSize.Small, MainText, dlgBg);

            int fieldX = x + 18;
            int fieldY = y + 98;
            int fieldW = width - 36;
            int fieldH = 38;
            Color inputBg = SystemTheme.InputBackground;
            UiPainter.RoundedPanel(canvas, fieldX, fieldY, fieldW, fieldH, UiMetrics.ButtonRadius, inputBg, SystemTheme.AccentBorder);

            string value = app.DialogName ?? string.Empty;
            ModernFontAtlas.DrawTextClipped(canvas, value, fieldX + 12, fieldY + 10, fieldW - 28,
                ModernFontSize.Body, MainText, inputBg);
            int caretOffset = value.Length > 0 ? ModernFontAtlas.MeasureWidth(value, ModernFontSize.Body) + 2 : 0;
            int caretX = fieldX + 12 + Math.Min(caretOffset, fieldW - 26);
            canvas.DrawFilledRectangle(Accent, caretX, fieldY + 8, 2, fieldH - 16);

            // Footer action buttons
            canvas.DrawLine(ChromeBorder, x + 16, y + height - 56, x + width - 16, y + height - 56);
            UiControls.DrawButton(canvas, x + width - 148, y + height - 44, 130, 32,
                isRename ? "Rename [Enter]" : "Create [Enter]", null, UiButtonVariant.Primary, false);
            UiControls.DrawButton(canvas, x + width - 268, y + height - 44, 110, 32,
                "Cancel [Esc]", null, UiButtonVariant.Secondary, false);
        }

        private void RenderListView(Canvas canvas, int x, int y, int width, int height)
        {
            if (app.Entries.Count == 0 && width >= 180 && height >= 110)
            {
                bool filtering = !string.IsNullOrEmpty(app.SearchText);
                UiComponents.DrawEmptyState(canvas, x + 16, y + 16, width - 32, Math.Min(170, height - 32),
                    filtering ? IconType.Search : IconType.Folder,
                    filtering ? "No matching files" : "This folder is empty",
                    filtering ? ("No items match '" + app.SearchText + "'") : "Press F7 to create a folder");
                return;
            }

            if (height >= 140)
            {
                int padTop = 6;
                int rowH = FileManagerApp.ListRowHeightV4;
                int maxRows = Math.Max(1, (height - padTop - 4) / rowH);

                for (int r = 0; r < maxRows; r++)
                {
                    int index = app.ScrollIndex + r;
                    if (index >= app.Entries.Count)
                        break;

                    FileEntry entry = app.Entries[index];
                    int ry = y + padTop + r * rowH;
                    if (ry + rowH > y + height - 2)
                        break;

                    bool selected = index == app.SelectedIndex;
                    Color rowBg = selected
                        ? SystemTheme.SurfaceSelected
                        : ((r & 1) != 0 ? SystemTheme.PanelSurface : ContentBackground);
                    Color rowBorder = selected ? SystemTheme.AccentBorder : ((r & 1) != 0 ? ChromeBorder : ContentBackground);

                    UiPainter.RoundedPanel(canvas, x + 8, ry + 2, Math.Max(20, width - 16), rowH - 4,
                        UiMetrics.ButtonRadius, rowBg, rowBorder);
                    if (selected)
                        UiPainter.RoundedFill(canvas, x + 10, ry + 8, 3, rowH - 16, 1, Accent);

                    IconManager.DrawBadge(canvas, ResolveEntryIcon(entry), x + 18, ry + 7, 24, 6);

                    int sizeW = 84;
                    int badgeW = width >= 380 ? 114 : 0;
                    int nameX = x + 52;
                    int nameW = Math.Max(40, width - 66 - sizeW - (badgeW > 0 ? badgeW + 10 : 0));

                    ModernFontAtlas.DrawTextClipped(canvas, entry.Name ?? "", nameX, ry + 10,
                        nameW, ModernFontSize.Body, selected ? MainText : SystemTheme.SecondaryText, rowBg);

                    if (badgeW > 0)
                    {
                        UiComponents.DrawStatusBadge(canvas, x + width - sizeW - badgeW - 18, ry + 9,
                            badgeW, 20, entry.FileTypeLabel ?? "File", ResolveTypeAccent(entry));
                    }

                    ModernFontAtlas.DrawTextRight(canvas, entry.GetFormattedSize(), x + width - 18, ry + 11,
                        sizeW, ModernFontSize.Small, selected ? MainText : SecondaryText, rowBg);
                }
                return;
            }

            // Compact fallback for tiny heights
            int hdrH = FileManagerApp.ListHeaderHeight;
            int compactRowH = FileManagerApp.ListRowHeight;
            UiComponents.DrawTableFrame(canvas, x, y, width, height, hdrH);

            int sizeColW = 76;
            int typeColW = Math.Min(120, Math.Max(0, width - 210));
            int nameColW = Math.Max(40, width - sizeColW - typeColW - 36);

            ModernFontAtlas.DrawTextClipped(canvas, "NAME", x + 30, y + 6, nameColW, ModernFontSize.Small, SecondaryText, SystemTheme.WindowTitlebar);
            if (typeColW >= 56)
                ModernFontAtlas.DrawTextClipped(canvas, "TYPE", x + 30 + nameColW + 6, y + 6, typeColW - 6, ModernFontSize.Small, SecondaryText, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawTextClipped(canvas, "SIZE", x + width - sizeColW, y + 6, sizeColW - 6, ModernFontSize.Small, SecondaryText, SystemTheme.WindowTitlebar);

            int compactMaxRows = Math.Max(1, (height - hdrH) / compactRowH);
            for (int r = 0; r < compactMaxRows; r++)
            {
                int index = app.ScrollIndex + r;
                if (index >= app.Entries.Count)
                    break;

                FileEntry entry = app.Entries[index];
                int ry = y + hdrH + r * compactRowH;
                if (ry + compactRowH > y + height)
                    break;

                bool selected = index == app.SelectedIndex;
                Color rowBg = UiComponents.DrawTableRowSurface(canvas, x, ry, width, compactRowH, r, selected, false);

                IconManager.DrawScaled(canvas, ResolveEntryIcon(entry), x + 8, ry + 5, 16, 16);
                ModernFontAtlas.DrawTextClipped(canvas, entry.Name ?? "", x + 30, ry + 6, nameColW, ModernFontSize.Small, MainText, rowBg);
                if (typeColW >= 56)
                    ModernFontAtlas.DrawTextClipped(canvas, entry.FileTypeLabel ?? "", x + 30 + nameColW + 6, ry + 6, typeColW - 6, ModernFontSize.Small, SecondaryText, rowBg);
                ModernFontAtlas.DrawTextClipped(canvas, entry.GetFormattedSize(), x + width - sizeColW, ry + 6, sizeColW - 6, ModernFontSize.Small, SecondaryText, rowBg);
            }
        }

        private void RenderDetailsViewV4(Canvas canvas, int x, int y, int width, int height)
        {
            int hdrH = FileManagerApp.DetailsHeaderHeightV4;
            int rowH = FileManagerApp.DetailsRowHeightV4;
            UiComponents.DrawTableFrame(canvas, x, y, width, height, hdrH);

            int accessColW = width >= 540 ? 116 : 0;
            int sizeColW = 86;
            int typeColW = Math.Min(138, Math.Max(0, width - accessColW - sizeColW - 190));
            int nameColW = Math.Max(60, width - accessColW - sizeColW - typeColW - 38);

            Color hdrBg = SystemTheme.WindowTitlebar;
            string nameHdr = app.SortMode == 0 ? "NAME ^" : "NAME";
            string typeHdr = app.SortMode == 2 ? "TYPE ^" : "TYPE";
            string sizeHdr = app.SortMode == 1 ? "SIZE ^" : "SIZE";

            int colNameX = x + 36;
            int colTypeX = colNameX + nameColW + 6;
            int colSizeX = colTypeX + (typeColW >= 56 ? typeColW : 0);
            int colAccessX = colSizeX + sizeColW;

            ModernFontAtlas.DrawTextClipped(canvas, nameHdr, colNameX, y + 8, nameColW,
                ModernFontSize.Small, app.SortMode == 0 ? Accent : SecondaryText, hdrBg);
            if (typeColW >= 56)
                ModernFontAtlas.DrawTextClipped(canvas, typeHdr, colTypeX, y + 8, typeColW - 6,
                    ModernFontSize.Small, app.SortMode == 2 ? Accent : SecondaryText, hdrBg);
            ModernFontAtlas.DrawTextClipped(canvas, sizeHdr, colSizeX, y + 8, sizeColW - 6,
                ModernFontSize.Small, app.SortMode == 1 ? Accent : SecondaryText, hdrBg);
            if (accessColW > 0)
                ModernFontAtlas.DrawTextClipped(canvas, "STORAGE", colAccessX, y + 8, accessColW - 8,
                    ModernFontSize.Small, SecondaryText, hdrBg);

            if (app.Entries.Count == 0 && width >= 180 && height >= 120)
            {
                bool filtering = !string.IsNullOrEmpty(app.SearchText);
                UiComponents.DrawEmptyState(canvas, x + 16, y + hdrH + 14, width - 32, Math.Min(156, height - hdrH - 28),
                    filtering ? IconType.Search : IconType.Folder,
                    filtering ? "No matching entries" : "Folder is empty",
                    filtering ? ("Filter: '" + app.SearchText + "'") : "Use + Folder (F7) or + File (F8) to add items");
                return;
            }

            int maxRows = Math.Max(1, (height - hdrH - 4) / rowH);
            for (int r = 0; r < maxRows; r++)
            {
                int index = app.ScrollIndex + r;
                if (index >= app.Entries.Count)
                    break;

                FileEntry entry = app.Entries[index];
                int ry = y + hdrH + 2 + r * rowH;
                if (ry + rowH > y + height - 2)
                    break;

                bool selected = index == app.SelectedIndex;
                Color rowBg = UiComponents.DrawTableRowSurface(canvas, x, ry, width, rowH, r, selected, false);

                IconManager.DrawBadge(canvas, ResolveEntryIcon(entry), x + 10, ry + 5, 20, 5);
                ModernFontAtlas.DrawTextClipped(canvas, entry.Name ?? "", colNameX, ry + 8,
                    nameColW, ModernFontSize.Small, selected ? MainText : SystemTheme.SecondaryText, rowBg);

                if (typeColW >= 56)
                {
                    if (typeColW >= 98)
                    {
                        UiComponents.DrawStatusBadge(canvas, colTypeX, ry + 5, Math.Min(typeColW - 8, 122), 20,
                            entry.FileTypeLabel ?? "File", ResolveTypeAccent(entry));
                    }
                    else
                    {
                        ModernFontAtlas.DrawTextClipped(canvas, entry.FileTypeLabel ?? "", colTypeX, ry + 8,
                            typeColW - 6, ModernFontSize.Small, SecondaryText, rowBg);
                    }
                }

                ModernFontAtlas.DrawTextClipped(canvas, entry.GetFormattedSize(), colSizeX, ry + 8,
                    sizeColW - 6, ModernFontSize.Small, selected ? MainText : SecondaryText, rowBg);

                if (accessColW > 0)
                {
                    bool isVirt = VirtualFs.IsVirtualPath(entry.FullPath);
                    bool isRo = ZonderqOS.Storage.FileStoragePolicy.IsReadOnlyMountPath(entry.FullPath);
                    string tag = (isVirt ? "VFS" : "FAT32") + (isRo ? " | RO" : " | RW");
                    ModernFontAtlas.DrawTextClipped(canvas, tag, colAccessX, ry + 8,
                        accessColW - 10, ModernFontSize.Small, isRo ? SystemTheme.Warning : SecondaryText, rowBg);
                }
            }
        }

        private void RenderInspectorPaneV4(Canvas canvas, int x, int y, int width, int height)
        {
            bool hasSelection = app.SelectedIndex >= 0 && app.SelectedIndex < app.Entries.Count;
            FileEntry entry = hasSelection ? app.Entries[app.SelectedIndex] : null;
            Color cardBg = SystemTheme.PanelSurface;

            UiComponents.DrawDashboardCard(canvas, x, y, width, height,
                hasSelection ? "INSPECTOR" : "FOLDER OVERVIEW",
                hasSelection ? ResolveTypeAccent(entry) : Accent);

            if (entry != null)
            {
                int badgeSize = 54;
                IconManager.DrawBadge(canvas, ResolveEntryIcon(entry),
                    x + (width - badgeSize) / 2, y + 38, badgeSize, 13);

                ModernFontAtlas.DrawTextCentered(canvas, entry.Name ?? "",
                    x + 12, y + 102, width - 24, ModernFontSize.Body, MainText, cardBg);

                int pillW = Math.Min(width - 36, 136);
                UiComponents.DrawStatusBadge(canvas, x + (width - pillW) / 2, y + 126, pillW, 22,
                    entry.FileTypeLabel ?? "File", ResolveTypeAccent(entry));

                int metaY = y + 160;
                canvas.DrawLine(ChromeBorder, x + 12, metaY, x + width - 12, metaY);
                metaY += 10;

                bool isVirt = VirtualFs.IsVirtualPath(entry.FullPath);
                bool isRo = ZonderqOS.Storage.FileStoragePolicy.IsReadOnlyMountPath(entry.FullPath);
                bool isProt = ZonderqOS.Storage.FileStoragePolicy.IsProtectedSystemPath(entry.FullPath, out _);

                DrawInspectorRow(canvas, x + 14, metaY, width - 28, "Size",
                    entry.IsDirectory ? "Directory" : entry.GetFormattedSize(), cardBg);
                metaY += 24;
                DrawInspectorRow(canvas, x + 14, metaY, width - 28, "FS",
                    isVirt ? "VirtualFS" : "FAT32", cardBg);
                metaY += 24;
                DrawInspectorRow(canvas, x + 14, metaY, width - 28, "Access",
                    isProt ? "Protected" : (isRo ? "Read-Only" : "Read / Write"), cardBg);
                metaY += 24;

                if (metaY + 34 < y + height - 86)
                {
                    ModernFontAtlas.DrawTextClipped(canvas, "Path", x + 14, metaY, width - 28,
                        ModernFontSize.Small, SecondaryText, cardBg);
                    ModernFontAtlas.DrawTextClipped(canvas, entry.FullPath ?? "", x + 14, metaY + 16, width - 28,
                        ModernFontSize.Small, MainText, cardBg);
                }

                // Quick action buttons at bottom of inspector
                if (height >= 280)
                {
                    int btnW = (width - 30) / 2;
                    int btnY1 = y + height - 72;
                    int btnY2 = y + height - 36;
                    canvas.DrawLine(ChromeBorder, x + 12, btnY1 - 10, x + width - 12, btnY1 - 10);
                    UiControls.DrawButton(canvas, x + 12, btnY1, btnW, 28, "Open", null, UiButtonVariant.Primary, false);
                    UiControls.DrawButton(canvas, x + 18 + btnW, btnY1, btnW, 28, "Rename", null, UiButtonVariant.Secondary, false);
                    UiControls.DrawButton(canvas, x + 12, btnY2, btnW, 28, "Props", null, UiButtonVariant.Secondary, false);
                    UiControls.DrawButton(canvas, x + 18 + btnW, btnY2, btnW, 28, "Delete", null, UiButtonVariant.Danger, false);
                }
            }
            else
            {
                app.CountEntryKinds(out int folders, out int files);
                IconManager.DrawBadge(canvas, IconType.Folder, x + (width - 52) / 2, y + 40, 52, 12);
                ModernFontAtlas.DrawTextCentered(canvas, app.CurrentPath ?? "/",
                    x + 12, y + 102, width - 24, ModernFontSize.Body, MainText, cardBg);

                int metaY = y + 136;
                canvas.DrawLine(ChromeBorder, x + 12, metaY, x + width - 12, metaY);
                metaY += 12;
                DrawInspectorRow(canvas, x + 14, metaY, width - 28, "Items", app.Entries.Count.ToString(), cardBg);
                metaY += 24;
                DrawInspectorRow(canvas, x + 14, metaY, width - 28, "Folders", folders.ToString(), cardBg);
                metaY += 24;
                DrawInspectorRow(canvas, x + 14, metaY, width - 28, "Files", files.ToString(), cardBg);
                metaY += 24;
                DrawInspectorRow(canvas, x + 14, metaY, width - 28, "View", app.ViewModeLabel, cardBg);

                if (FileClipboard.HasItem && height >= 280)
                {
                    int clipY = y + height - 76;
                    ModernFontAtlas.DrawTextClipped(canvas,
                        (FileClipboard.IsCut ? "Ready to move: " : "Ready to copy: ") + (FileClipboard.DisplayName ?? ""),
                        x + 14, clipY, width - 28, ModernFontSize.Small, SystemTheme.Success, cardBg);
                    UiControls.DrawButton(canvas, x + 12, y + height - 36, width - 24, 28,
                        "Paste Here [Ctrl+V]", null, UiButtonVariant.Primary, false);
                }
            }
        }

        private static void DrawInspectorRow(Canvas canvas, int x, int y, int width, string label, string value, Color bg)
        {
            ModernFontAtlas.DrawTextClipped(canvas, label, x, y, Math.Max(40, width / 2 - 4),
                ModernFontSize.Small, SystemTheme.MutedText, bg);
            ModernFontAtlas.DrawTextRight(canvas, value, x + width, y, Math.Max(48, width / 2 + 12),
                ModernFontSize.Small, SystemTheme.PrimaryText, bg);
        }

        private void RenderTransferOverlayV4(Canvas canvas)
        {
            int width = Math.Min(460, Math.Max(0, Width - 24));
            int height = 148;
            if (width < 180 || Height < height + 16)
                return;
            int x = X + (Width - width) / 2;
            int y = Y + (Height - height) / 2;
            Color dlgBg = SystemTheme.SurfaceElevated;

            UiPainter.Shadow(canvas, x, y, width, height, UiMetrics.WindowRadius);
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.WindowRadius, dlgBg, SystemTheme.AccentBorder);
            UiPainter.RoundedTop(canvas, x + 1, y + 1, width - 2, 36, UiMetrics.WindowRadius - 1, SystemTheme.WindowTitlebar);
            canvas.DrawFilledRectangle(Accent, x + 12, y + 1, width - 24, 2);

            ModernFontAtlas.DrawTextClipped(canvas, app.TransferTitle ?? "File Transfer", x + 16, y + 10,
                width - 32, ModernFontSize.Body, MainText, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawTextClipped(canvas, app.TransferDetail ?? "", x + 16, y + 52,
                width - 32, ModernFontSize.Small, SecondaryText, dlgBg);
            UiComponents.DrawProgressBar(canvas, x + 16, y + 80, width - 32, 16, app.TransferPercent, 100, Accent);
            ModernFontAtlas.DrawTextRight(canvas, app.TransferPercent + "%", x + width - 16, y + 106,
                60, ModernFontSize.Small, MainText, dlgBg);
        }

        private void RenderExtendedDialog(Canvas canvas)
        {
            int width = Math.Min(520, Math.Max(0, Width - 16));
            int height = Math.Min(256, Math.Max(0, Height - 16));
            if (width < 120 || height < 80)
                return;
            int x = X + (Width - width) / 2;
            int y = Y + (Height - height) / 2;

            bool isDelete = app.DialogMode == 4;
            Color accentColor = isDelete ? SystemTheme.Error : Accent;
            Color dlgBg = SystemTheme.SurfaceElevated;
            UiPainter.Shadow(canvas, x, y, width, height, UiMetrics.WindowRadius);
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.WindowRadius, dlgBg, accentColor);
            UiPainter.RoundedTop(canvas, x + 1, y + 1, width - 2, 42, UiMetrics.WindowRadius - 1,
                isDelete ? accentColor : SystemTheme.WindowTitlebar);
            if (!isDelete)
                canvas.DrawFilledRectangle(accentColor, x + 12, y + 1, width - 24, 2);

            if (isDelete)
            {
                FileEntry t = app.ModalTargetEntry;
                string itemLabel = t != null ? ((t.IsDirectory ? "folder" : "file") + " '" + t.Name + "'") : "item";
                ModernFontAtlas.DrawTextClipped(canvas, "Confirm Permanent Delete", x + 16, y + 12,
                    width - 32, ModernFontSize.Body, Color.White, accentColor);

                if (height >= 180)
                {
                    IconManager.DrawBadge(canvas, t != null ? ResolveEntryIcon(t) : IconType.File,
                        x + 18, y + 56, 40, 9);
                    ModernFontAtlas.DrawTextClipped(canvas, "Delete " + itemLabel + "?",
                        x + 70, y + 58, width - 88, ModernFontSize.Body, MainText, dlgBg);
                    ModernFontAtlas.DrawTextClipped(canvas, "Path: " + (t?.FullPath ?? ""),
                        x + 70, y + 82, width - 88, ModernFontSize.Small, SecondaryText, dlgBg);

                    Color warnBg = SystemTheme.PanelSurface;
                    UiPainter.RoundedPanel(canvas, x + 18, y + 112, width - 36, 44, UiMetrics.ButtonRadius,
                        warnBg, SystemTheme.Warning);
                    ModernFontAtlas.DrawTextClipped(canvas, "Warning: This deletion is permanent on FAT32 storage.",
                        x + 30, y + 126, width - 60, ModernFontSize.Small, SystemTheme.Warning, warnBg);

                    canvas.DrawLine(ChromeBorder, x + 16, y + height - 56, x + width - 16, y + height - 56);
                    UiControls.DrawButton(canvas, x + width - 172, y + height - 44, 154, 32,
                        "Delete [Enter]", null, UiButtonVariant.Danger, false);
                    UiControls.DrawButton(canvas, x + width - 294, y + height - 44, 112, 32,
                        "Cancel [Esc]", null, UiButtonVariant.Secondary, false);
                }
                else
                {
                    ModernFontAtlas.DrawTextClipped(canvas, "Delete " + itemLabel + "?",
                        x + 14, y + 50, width - 28, ModernFontSize.Small, MainText, dlgBg);
                    ModernFontAtlas.DrawTextClipped(canvas, "ENTER CONFIRM   ESC CANCEL",
                        x + 14, y + height - 24, width - 28, ModernFontSize.Small, SecondaryText, dlgBg);
                }
            }
            else
            {
                FileEntry t = app.ModalTargetEntry;
                IconManager.DrawBadge(canvas, t != null ? ResolveEntryIcon(t) : IconType.File,
                    x + 14, y + 9, 26, 6);
                ModernFontAtlas.DrawTextClipped(canvas, "Properties: " + (app.DialogName ?? ""),
                    x + 48, y + 12, width - 64, ModernFontSize.Body, MainText, SystemTheme.WindowTitlebar);

                if (height >= 190)
                {
                    Color cardBg = SystemTheme.PanelSurface;
                    UiPainter.RoundedPanel(canvas, x + 16, y + 54, width - 32, height - 118,
                        UiMetrics.TileRadius, cardBg, ChromeBorder);

                    ModernFontAtlas.DrawTextClipped(canvas, app.PropertiesLine1, x + 28, y + 66,
                        width - 56, ModernFontSize.Body, MainText, cardBg);
                    canvas.DrawLine(ChromeBorder, x + 26, y + 92, x + width - 26, y + 92);
                    ModernFontAtlas.DrawTextClipped(canvas, app.PropertiesLine2, x + 28, y + 100,
                        width - 56, ModernFontSize.Small, SecondaryText, cardBg);
                    ModernFontAtlas.DrawTextClipped(canvas, app.PropertiesLine3, x + 28, y + 124,
                        width - 56, ModernFontSize.Small, SecondaryText, cardBg);
                    ModernFontAtlas.DrawTextClipped(canvas, app.PropertiesLine4, x + 28, y + 148,
                        width - 56, ModernFontSize.Small, SystemTheme.AccentHover, cardBg);

                    UiControls.DrawButton(canvas, x + width - 148, y + height - 46, 132, 32,
                        "Close [Esc]", null, UiButtonVariant.Primary, false);
                }
                else
                {
                    ModernFontAtlas.DrawTextClipped(canvas, app.PropertiesLine1, x + 14, y + 48, width - 28, ModernFontSize.Small, MainText, dlgBg);
                    ModernFontAtlas.DrawTextClipped(canvas, app.PropertiesLine2, x + 14, y + 70, width - 28, ModernFontSize.Small, SecondaryText, dlgBg);
                }
            }
        }
    }
}
