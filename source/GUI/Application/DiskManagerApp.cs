using System;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Storage;
using Cosmos.Kernel.System.FileSystem;
using ZonderqOS.GUI.Icons;
using ZonderqOS.Storage;

namespace ZonderqOS.GUI.Apps
{
    /// <summary>
    /// Native storage manager for ZOnderqOS. Storage/VFS data is snapshotted only on
    /// open, F5 or an explicit action. Rendering uses fixed arrays and cached strings,
    /// so leaving the window open does not continuously allocate managed objects.
    /// </summary>
    public sealed class DiskManagerApp : Application
    {
        private const int MaxDevices = 8;
        private const int MaxPartitions = 24;
        private const int MaxMounts = 24;
        private const int MaxVisibleRows = 6;
        private const int RowHeight = 58;
        private const int RowGap = 7;
        private const int ListTopOffset = 162;
        private const int ActionBottomOffset = 142;

        // Derived from the actual window size, shared by draw and hit-testing.
        private bool ShowDetails => Window.Width >= 920 && Window.Height >= 690;
        private int ListWidth => ShowDetails ? 650 : System.Math.Max(1, Window.Width - 36);
        private int ActionY => Window.Y + Window.Height - ActionBottomOffset;
        private int VisibleRows => System.Math.Max(1, System.Math.Min(MaxVisibleRows,
            (ActionY - (Window.Y + ListTopOffset) - 8 + RowGap) / (RowHeight + RowGap)));

        private static readonly string[] TabLabels = { "DISKS", "PARTITIONS", "MOUNTS" };
        private static Color Surface => SystemTheme.WindowBackground;
        private static Color Header => SystemTheme.SurfaceElevated;
        private static Color Panel => SystemTheme.Surface;
        private static Color PanelHover => SystemTheme.SurfaceHover;
        private static Color PanelSelected => SystemTheme.SurfaceSelected;
        private static Color Border => SystemTheme.Border;
        private static Color Text => SystemTheme.PrimaryText;
        private static Color Muted => SystemTheme.SecondaryText;
        private static Color Good => SystemTheme.Success;
        private static Color Warning => SystemTheme.Warning;
        private static Color Danger => SystemTheme.Error;

        private readonly Action closeCallback;

        private readonly int[] deviceSourceIndex = new int[MaxDevices];
        private readonly string[] deviceIndexText = new string[MaxDevices];
        private readonly string[] deviceNames = new string[MaxDevices];
        private readonly string[] deviceModels = new string[MaxDevices];
        private readonly string[] deviceDetails = new string[MaxDevices];
        private readonly string[] deviceSmartText = new string[MaxDevices];
        private readonly string[] deviceSizeText = new string[MaxDevices];
        private readonly ulong[] deviceSizeMb = new ulong[MaxDevices];
        private readonly bool[] deviceProtected = new bool[MaxDevices];
        private readonly DiskIdentityToken[] deviceTokens = new DiskIdentityToken[MaxDevices];

        private readonly int[] partitionSourceIndex = new int[MaxPartitions];
        private readonly string[] partitionIndexText = new string[MaxPartitions];
        private readonly string[] partitionNames = new string[MaxPartitions];
        private readonly string[] partitionDetails = new string[MaxPartitions];
        private readonly string[] partitionFsInfo = new string[MaxPartitions];
        private readonly string[] partitionUuids = new string[MaxPartitions];
        private readonly string[] partitionRoles = new string[MaxPartitions];
        private readonly string[] partitionUsageText = new string[MaxPartitions];
        private readonly string[] partitionMounts = new string[MaxPartitions];
        private readonly string[] partitionSizeText = new string[MaxPartitions];
        private readonly ulong[] partitionSizeMb = new ulong[MaxPartitions];
        private readonly bool[] partitionProtected = new bool[MaxPartitions];
        private readonly DiskIdentityToken[] partitionHostTokens = new DiskIdentityToken[MaxPartitions];
        private readonly ulong[] partitionStartSectors = new ulong[MaxPartitions];

        private readonly string[] mountNames = new string[MaxMounts];
        private readonly string[] mountDetails = new string[MaxMounts];
        private readonly string[] mountSources = new string[MaxMounts];

        private int deviceCount;
        private int partitionCount;
        private int mountCount;
        private int tab;
        private int selection;
        private int offset;
        private int hoveredRow = -1;
        private int hoveredTab = -1;
        private int hoveredAction = -1;
        private string statusMessage = "READY";
        private Color statusColor = Good;

        // Explicit confirmation modal for destructive Disk Manager operations (ETAP 9)
        // modalOperation: 0 = none, 1 = prepare/format disk, 2 = format partition FAT32, 3 = delete partition
        private int modalOperation;
        private string modalTargetCode = string.Empty;
        private string modalPromptText = string.Empty;
        private string modalTitle = string.Empty;
        private string modalDescription = string.Empty;
        private DiskIdentityToken modalDiskToken;
        private ulong modalPartitionStartLba;
        private readonly char[] modalConfirmChars = new char[24];
        private int modalConfirmLen;
        private string modalTypedText = string.Empty;
        private string modalTypedDisplay = "_";

        public DiskManagerApp(int x, int y, Action onClose) : base("Disk Manager")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 1040, 700, "Disk Manager - ZOnderqOS");
            Window.CloseAction = Close;
            RefreshSnapshot();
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

            if (modalOperation != 0)
            {
                HandleModalKeyboard(key);
                return;
            }

            if (key.Key == ConsoleKeyEx.Escape)
            {
                Close();
                return;
            }

            if (key.Key == ConsoleKeyEx.F5)
            {
                RefreshSnapshot();
                SetStatus("STORAGE INFORMATION REFRESHED", Good);
                return;
            }

            if (key.Key == ConsoleKeyEx.LeftArrow)
            {
                ChangeTab(-1);
                return;
            }

            if (key.Key == ConsoleKeyEx.RightArrow)
            {
                ChangeTab(1);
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
                if (tab == 1)
                    ToggleSelectedPartitionMount();
                return;
            }

            char ch = key.KeyChar;
            if (ch == 'r' || ch == 'R')
            {
                if (tab == 0)
                    RescanSelectedDisk();
                else
                {
                    RefreshSnapshot();
                    SetStatus("STORAGE INFORMATION REFRESHED", Good);
                }
            }
            else if ((ch == 'm' || ch == 'M') && tab == 1)
            {
                ToggleSelectedPartitionMount();
            }
            else if (ch == 'f' || ch == 'F')
            {
                if (tab == 0)
                    RequestPrepareSelectedDisk();
                else if (tab == 1)
                    RequestFormatSelectedPartition();
            }
            else if ((ch == 'd' || ch == 'D') && tab == 1)
            {
                RequestDeleteSelectedPartition();
            }
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            Window.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked);

            if (!Window.Visible || Window.IsMinimized)
            {
                hoveredRow = -1;
                hoveredTab = -1;
                hoveredAction = -1;
                return;
            }

            if (modalOperation != 0)
            {
                if (leftClicked && !leftWasClicked)
                    HandleModalMouse(mouseX, mouseY);
                return;
            }

            UpdateHover(mouseX, mouseY);
            if (!leftClicked || leftWasClicked)
                return;

            if (hoveredTab >= 0)
            {
                tab = hoveredTab;
                selection = 0;
                offset = 0;
                SetStatus("VIEW CHANGED", SystemTheme.Accent);
                return;
            }

            if (hoveredRow >= 0)
            {
                int index = offset + hoveredRow;
                if (index < CurrentCount())
                {
                    selection = index;
                    KeepSelectionVisible();
                    SetStatus("ITEM SELECTED", Good);
                }
                return;
            }

            if (hoveredAction == 0)
            {
                RefreshSnapshot();
                SetStatus("STORAGE INFORMATION REFRESHED", Good);
            }
            else if (hoveredAction == 1)
            {
                if (tab == 0)
                    RescanSelectedDisk();
                else if (tab == 1)
                    ToggleSelectedPartitionMount();
            }
            else if (hoveredAction == 2)
            {
                if (tab == 0)
                    RequestPrepareSelectedDisk();
                else if (tab == 1)
                    RequestFormatSelectedPartition();
            }
        }

        public override void Render(Canvas canvas)
        {
            if (!IsRunning || Window == null || !Window.Visible || Window.IsMinimized)
                return;

            Window.Render(canvas);
            int contentX = Window.X + 1;
            int contentY = Window.Y + 39;
            int contentWidth = Window.Width - 2;
            int contentHeight = Window.Height - 40;
            canvas.DrawFilledRectangle(Surface, contentX, contentY, contentWidth, contentHeight);

            RenderHeader(canvas);
            RenderTabs(canvas);
            KeepSelectionVisible();
            RenderList(canvas);
            if (ShowDetails)
                RenderDetails(canvas);
            RenderActions(canvas);
            if (modalOperation != 0)
                RenderConfirmationModal(canvas);
            RenderStatus(canvas);
        }

        private void RenderHeader(Canvas canvas)
        {
            int x = Window.X + 18;
            int y = Window.Y + 49;
            int width = Window.Width - 36;
            UiPainter.RoundedPanel(canvas, x, y, width, 54, UiMetrics.TileRadius, Panel, Border);
            canvas.DrawFilledRectangle(SystemTheme.Accent, x + 12, y + 1, Math.Max(8, width - 24), 2);
            IconManager.DrawBadge(canvas, IconType.DiskManager, x + 14, y + 11, 32, 8);
            UiTypography.Subheading(canvas, "Disk Manager", x + 56, y + 8, 220, Text, Panel);
            ModernFontAtlas.DrawTextClipped(canvas, "F5 Refresh  |  Arrows Select  |  Enter/M Mount",
                x + 56, y + 30, Math.Max(80, width - 340), ModernFontSize.Small, Muted, Panel);

            if (Window.Width >= 960)
            {
                int pillY = y + 13;
                int rightX = x + width - 14;
                UiControls.DrawStatusPill(canvas, rightX - 80, pillY, 80, 28, "VFS " + mountCount, Good);
                UiControls.DrawStatusPill(canvas, rightX - 172, pillY, 84, 28, "PART " + partitionCount, SystemTheme.Accent);
                UiControls.DrawStatusPill(canvas, rightX - 266, pillY, 86, 28, "DISKS " + deviceCount, SystemTheme.Warning);
            }
        }

        private void RenderTabs(Canvas canvas)
        {
            int x = Window.X + 18;
            int y = Window.Y + 111;
            int totalWidth = Window.Width - 36;
            int gap = 8;
            int tabWidth = (totalWidth - gap * 2) / 3;

            for (int i = 0; i < 3; i++)
            {
                int tx = x + i * (tabWidth + gap);
                bool selected = tab == i;
                bool hover = hoveredTab == i;
                UiControls.DrawTabPill(canvas, tx, y, tabWidth, 38, TabLabels[i], selected, hover);
            }
        }

        private void RenderList(Canvas canvas)
        {
            int x = Window.X + 18;
            int y = Window.Y + 162;
            int width = ListWidth;

            for (int row = 0; row < VisibleRows; row++)
            {
                int index = offset + row;
                int ry = y + row * (RowHeight + RowGap);
                bool exists = index < CurrentCount();
                bool selected = exists && index == selection;
                bool hover = exists && row == hoveredRow;
                Color bg = selected ? PanelSelected : hover ? PanelHover : Panel;

                UiPainter.RoundedPanel(canvas, x, ry, width, RowHeight, UiMetrics.TileRadius,
                    bg, selected || hover ? SystemTheme.AccentBorder : Border);
                if (selected)
                    canvas.DrawFilledRectangle(SystemTheme.Accent, x, ry + 5, 3, RowHeight - 10);

                if (!exists)
                {
                    if (row == 0 && CurrentCount() == 0)
                        SmallTextRenderer.Draw(canvas, "NO ITEMS", x + 18, ry + 24, Muted);
                    continue;
                }

                IconType icon = tab == 0 ? IconType.DiskManager : tab == 1 ? IconType.FileManager : IconType.Folder;
                IconManager.DrawBadge(canvas, icon, x + 12, ry + 13, 32, 8);
                RenderListText(canvas, index, x + 52, ry, width - 66, selected, bg);
            }
        }

        private void RenderListText(Canvas canvas, int index, int x, int y, int width, bool selected, Color rowBg)
        {
            if (tab == 0)
            {
                ModernFontAtlas.DrawTextClipped(canvas, deviceModels[index] ?? deviceNames[index] ?? "DISK", x, y + 10, width - 150, ModernFontSize.Body, Text, rowBg);
                ModernFontAtlas.DrawTextClipped(canvas, deviceDetails[index] ?? string.Empty, x, y + 32, width - 150, ModernFontSize.Small, Muted, rowBg);
                DrawSizeChip(canvas, x + width - 135, y + 16, 125, deviceSizeMb[index], selected ? SystemTheme.Accent : Text);
            }
            else if (tab == 1)
            {
                ModernFontAtlas.DrawTextClipped(canvas, partitionNames[index] ?? "PARTITION", x, y + 10, width - 190, ModernFontSize.Body, Text, rowBg);
                ModernFontAtlas.DrawTextClipped(canvas, partitionDetails[index] ?? string.Empty, x, y + 32, width - 190, ModernFontSize.Small, Muted, rowBg);
                string mount = partitionMounts[index];
                if (!string.IsNullOrEmpty(mount))
                    ModernFontAtlas.DrawTextClipped(canvas, mount, x + width - 180, y + 35, 170, ModernFontSize.Small,
                        partitionSourceIndex[index] == 0 ? Warning : Good, rowBg);
                DrawSizeChip(canvas, x + width - 180, y + 8, 170, partitionSizeMb[index], selected ? SystemTheme.Accent : Text);
            }
            else
            {
                ModernFontAtlas.DrawTextClipped(canvas, mountNames[index] ?? "MOUNT", x, y + 10, width - 150, ModernFontSize.Body, Text, rowBg);
                ModernFontAtlas.DrawTextClipped(canvas, mountDetails[index] ?? string.Empty, x, y + 32, width - 150, ModernFontSize.Small, Muted, rowBg);
                ModernFontAtlas.DrawTextClipped(canvas, mountSources[index] ?? string.Empty, x + width - 130, y + 21, 120, ModernFontSize.Small,
                    selected ? SystemTheme.Accent : Good, rowBg);
            }
        }

        private static void DrawSizeChip(Canvas canvas, int x, int y, int width, ulong sizeMb, Color color)
        {
            UiPainter.RoundedPanel(canvas, x, y, width, 24, UiMetrics.TileRadius,
                SystemTheme.ButtonBackground, Border);
            int numberWidth = SmallTextRenderer.WidthUInt(sizeMb);
            int totalWidth = numberWidth + 20;
            int drawX = x + System.Math.Max(6, (width - totalWidth) / 2);
            SmallTextRenderer.DrawUInt(canvas, sizeMb, drawX, y + 10, color);
            SmallTextRenderer.Draw(canvas, "MB", drawX + numberWidth + 5, y + 10, Muted);
        }

        private void RenderDetails(Canvas canvas)
        {
            int x = Window.X + 18 + ListWidth + 14;
            int y = Window.Y + ListTopOffset;
            int width = Window.Width - ListWidth - 50;
            int height = 382;
            UiComponents.DrawDashboardCard(canvas, x, y, width, height, "STORAGE DETAILS", SystemTheme.Accent);

            if (CurrentCount() <= 0 || selection < 0 || selection >= CurrentCount())
            {
                UiComponents.DrawEmptyState(canvas, x + 16, y + 54, width - 32, 130,
                    IconType.DiskManager, "NO ITEM SELECTED", "Select a disk, partition or mount");
                return;
            }

            if (tab == 0)
                RenderDeviceDetails(canvas, x, y, width);
            else if (tab == 1)
                RenderPartitionDetails(canvas, x, y, width);
            else
                RenderMountDetails(canvas, x, y, width);
        }

        private void RenderDeviceDetails(Canvas canvas, int x, int y, int width)
        {
            int index = selection;
            DrawDetailLine(canvas, x, y + 52, width, "MODEL", deviceModels[index] ?? deviceNames[index], Text);
            DrawDetailLine(canvas, x, y + 78, width, "DEVICE", deviceNames[index] + " (#" + deviceIndexText[index] + ")", Text);
            DrawDetailLine(canvas, x, y + 104, width, "CAPACITY", deviceSizeText[index], Text);
            DrawDetailLine(canvas, x, y + 130, width, "BUS/TABLE", deviceDetails[index], Muted);
            DrawDetailLine(canvas, x, y + 156, width, "SMART", deviceSmartText[index] ?? "Unavailable (No ATA/NVMe SMART)", Muted);
            DrawDetailLine(canvas, x, y + 182, width, "STATUS",
                deviceProtected[index] ? "READ-ONLY PROTECTED (SYSTEM/BOOT)" : "READ-ONLY INSPECT (WRITABLE)",
                deviceProtected[index] ? Warning : Good);
            DrawInfoBox(canvas, x + 14, y + 216, width - 28,
                deviceProtected[index]
                    ? "Active system, EFI or boot media is protected from formatting."
                    : "Read-only by default. R rescans. F formats disk (root + confirmation).",
                deviceProtected[index] ? Warning : Good);
        }

        private void RenderPartitionDetails(Canvas canvas, int x, int y, int width)
        {
            int index = selection;
            int source = partitionSourceIndex[index];
            string mount = partitionMounts[index];
            bool prot = partitionProtected[index];
            DrawDetailLine(canvas, x, y + 50, width, "ROLE", partitionRoles[index] ?? "Data Partition", prot ? Warning : Text);
            DrawDetailLine(canvas, x, y + 74, width, "FILESYSTEM", partitionFsInfo[index] ?? "Unknown", Text);
            DrawDetailLine(canvas, x, y + 98, width, "UUID", partitionUuids[index] ?? "--", Muted);
            DrawDetailLine(canvas, x, y + 122, width, "SIZE/SPACE", partitionUsageText[index] ?? partitionSizeText[index], Text);
            DrawDetailLine(canvas, x, y + 146, width, "MOUNT", string.IsNullOrEmpty(mount) ? "NOT MOUNTED" : mount,
                string.IsNullOrEmpty(mount) ? Muted : Good);
            DrawDetailLine(canvas, x, y + 170, width, "RESIZE", "DISABLED (Safe offline shrink unsupported)", Muted);
            DrawDetailLine(canvas, x, y + 194, width, "PROTECTION", prot ? "LOCKED (SYSTEM/EFI/FOREIGN/MOUNTED)" : "AVAILABLE (CONFIRM REQ)",
                prot ? Warning : Good);
            DrawInfoBox(canvas, x + 14, y + 224, width - 28,
                (source == 0 || prot)
                    ? "System, EFI, Kali EXT4 & mounted partitions are protected from edits."
                    : "Enter/M mounts FAT volume. F formats FAT32, D deletes (root + confirm).",
                (source == 0 || prot) ? Warning : Good);
        }

        private void RenderMountDetails(Canvas canvas, int x, int y, int width)
        {
            int index = selection;
            DrawDetailLine(canvas, x, y + 58, width, "MOUNT POINT", mountNames[index], Text);
            DrawDetailLine(canvas, x, y + 88, width, "SYSTEM", mountDetails[index], Text);
            DrawDetailLine(canvas, x, y + 118, width, "SOURCE", mountSources[index], Good);
            DrawInfoBox(canvas, x + 14, y + 185, width - 28,
                "VFS view is read-only. Mount volumes in the PARTITIONS tab.", Muted);
        }

        private static void DrawDetailLine(Canvas canvas, int x, int y, int width, string label, string value, Color valueColor)
        {
            SmallTextRenderer.Draw(canvas, label, x + 16, y, Muted);
            SmallTextRenderer.DrawClipped(canvas, value ?? "-", x + 104, y, System.Math.Max(20, width - 120), valueColor);
        }

        private static void DrawInfoBox(Canvas canvas, int x, int y, int width, string text, Color color)
        {
            UiPainter.RoundedPanel(canvas, x, y, width, 72, UiMetrics.CardRadius,
                SystemTheme.SurfaceElevated, Border);
            canvas.DrawFilledRectangle(color, x, y, 3, 72);
            SmallTextRenderer.DrawClipped(canvas, text, x + 12, y + 19, System.Math.Max(20, width - 24), color);
        }

        private void RenderActions(Canvas canvas)
        {
            int y = ActionY;
            int x = Window.X + 18;
            int width = Window.Width - 36;
            int gap = 10;
            int buttonWidth = (width - gap * 2) / 3;

            DrawAction(canvas, 0, x, y, buttonWidth, "REFRESH", "F5", IconType.Refresh, Good);

            if (tab == 0)
            {
                DrawAction(canvas, 1, x + buttonWidth + gap, y, buttonWidth, "SCAN PARTITIONS", "R", IconType.DiskManager, Warning);
                bool prot = selection >= 0 && selection < deviceCount && deviceProtected[selection];
                DrawAction(canvas, 2, x + (buttonWidth + gap) * 2, y, buttonWidth,
                    prot ? "DISK PROTECTED" : "PREPARE DISK",
                    prot ? "SYSTEM / BOOT" : "F (CONFIRM)",
                    IconType.DiskManager, prot ? Muted : Danger);
            }
            else if (tab == 1)
            {
                int source = SelectedPartitionSource();
                string mount = SelectedPartitionMount();
                bool isRoot = source == 0 || string.Equals(mount, "/", StringComparison.Ordinal);
                bool prot = selection >= 0 && selection < partitionCount && partitionProtected[selection];
                DrawAction(canvas, 1, x + buttonWidth + gap, y, buttonWidth,
                    isRoot ? "SYSTEM VOLUME" : string.IsNullOrEmpty(mount) ? "MOUNT" : "UNMOUNT",
                    isRoot ? "PROTECTED" : "ENTER / M",
                    IconType.Folder, isRoot ? Warning : Good);
                DrawAction(canvas, 2, x + (buttonWidth + gap) * 2, y, buttonWidth,
                    prot ? "PROTECTED" : "FORMAT FAT32",
                    prot ? "LOCKED" : "F / D=DEL",
                    IconType.DiskManager, prot ? Muted : Danger);
            }
            else
            {
                DrawAction(canvas, 1, x + buttonWidth + gap, y, buttonWidth, "VFS VIEW ONLY", "PARTITIONS -> MOUNT", IconType.Folder, Muted);
                DrawAction(canvas, 2, x + (buttonWidth + gap) * 2, y, buttonWidth, "READ ONLY", "ACTIVE MOUNTS", IconType.Folder, Muted);
            }
        }

        private void DrawAction(Canvas canvas, int index, int x, int y, int width, string label, string hint,
            IconType icon, Color color)
        {
            bool hover = hoveredAction == index;
            Color bg = hover ? PanelHover : Panel;
            UiPainter.RoundedPanel(canvas, x, y, width, 48, UiMetrics.ButtonRadius,
                bg, hover ? SystemTheme.AccentBorder : Border);
            if (hover)
                canvas.DrawFilledRectangle(SystemTheme.Accent, x + 8, y + 1, Math.Max(4, width - 16), 2);
            IconManager.DrawBadge(canvas, icon, x + 11, y + 10, 28, 7);
            ModernFontAtlas.DrawTextClipped(canvas, label, x + 46, y + 9, Math.Max(40, width - 54), ModernFontSize.Small, color, bg);
            ModernFontAtlas.DrawTextClipped(canvas, hint, x + 46, y + 26, Math.Max(40, width - 54), ModernFontSize.Small, Muted, bg);
        }

        private void RenderStatus(Canvas canvas)
        {
            int x = Window.X + 18;
            int y = Window.Y + Window.Height - 43;
            int width = Window.Width - 36;
            UiPainter.RoundedPanel(canvas, x, y, width, 26, UiMetrics.ButtonRadius,
                SystemTheme.SurfaceElevated, Border);
            UiPainter.RoundedFill(canvas, x + 9, y + 9, 8, 8, 4, statusColor);
            ModernFontAtlas.DrawTextClipped(canvas, statusMessage, x + 24, y + 6, width - 34,
                ModernFontSize.Small, statusColor, SystemTheme.SurfaceElevated);
        }

        private void UpdateHover(int mouseX, int mouseY)
        {
            hoveredTab = -1;
            hoveredRow = -1;
            hoveredAction = -1;

            int tabsX = Window.X + 18;
            int tabsY = Window.Y + 111;
            int totalWidth = Window.Width - 36;
            int gap = 8;
            int tabWidth = (totalWidth - gap * 2) / 3;
            for (int i = 0; i < 3; i++)
            {
                int x = tabsX + i * (tabWidth + gap);
                if (Hit(mouseX, mouseY, x, tabsY, tabWidth, 38))
                {
                    hoveredTab = i;
                    return;
                }
            }

            int listX = Window.X + 18;
            int listY = Window.Y + 162;
            for (int row = 0; row < VisibleRows; row++)
            {
                int y = listY + row * (RowHeight + RowGap);
                if (Hit(mouseX, mouseY, listX, y, ListWidth, RowHeight))
                {
                    hoveredRow = row;
                    return;
                }
            }

            int actionY = ActionY;
            int actionGap = 10;
            int actionWidth = (Window.Width - 36 - actionGap * 2) / 3;
            if (Hit(mouseX, mouseY, Window.X + 18, actionY, actionWidth, 48))
                hoveredAction = 0;
            else if (Hit(mouseX, mouseY, Window.X + 18 + actionWidth + actionGap, actionY, actionWidth, 48))
                hoveredAction = 1;
            else if (Hit(mouseX, mouseY, Window.X + 18 + (actionWidth + actionGap) * 2, actionY, actionWidth, 48))
                hoveredAction = 2;
        }

        private void RefreshSnapshot()
        {
            VolumeMountEngine.RescanStorageAndPruneDetached(out _, out _, out _);
            ClearSnapshot();
            LoadDevices();
            LoadPartitions();
            LoadMounts();
            ClampSelection();
        }

        private void ClearSnapshot()
        {
            deviceCount = 0;
            partitionCount = 0;
            mountCount = 0;
            for (int i = 0; i < MaxDevices; i++)
            {
                deviceSourceIndex[i] = -1;
                deviceIndexText[i] = null;
                deviceNames[i] = null;
                deviceModels[i] = null;
                deviceDetails[i] = null;
                deviceSmartText[i] = null;
                deviceSizeText[i] = null;
                deviceSizeMb[i] = 0;
                deviceProtected[i] = true;
                deviceTokens[i] = null;
            }
            for (int i = 0; i < MaxPartitions; i++)
            {
                partitionSourceIndex[i] = -1;
                partitionIndexText[i] = null;
                partitionNames[i] = null;
                partitionDetails[i] = null;
                partitionFsInfo[i] = null;
                partitionUuids[i] = null;
                partitionRoles[i] = null;
                partitionUsageText[i] = null;
                partitionMounts[i] = null;
                partitionSizeText[i] = null;
                partitionSizeMb[i] = 0;
                partitionProtected[i] = true;
            }
            for (int i = 0; i < MaxMounts; i++)
            {
                mountNames[i] = null;
                mountDetails[i] = null;
                mountSources[i] = null;
            }
        }

        private void LoadDevices()
        {
            try
            {
                int count = StorageManager.DeviceCount;
                for (int source = 0; source < count && deviceCount < MaxDevices; source++)
                {
                    var device = StorageManager.GetDevice(source);
                    if (device == null)
                        continue;

                    int slot = deviceCount++;
                    ulong sizeMb = ToMegabytes(device.BlockCount, device.BlockSize);
                    DiskCatalogEntry inspected = DiskCatalog.InspectDevice(device, source, slot);
                    deviceSourceIndex[slot] = source;
                    deviceIndexText[slot] = source.ToString();
                    deviceNames[slot] = string.IsNullOrEmpty(device.Name) ? "DISK " + source : device.Name;
                    deviceModels[slot] = string.IsNullOrEmpty(inspected.Model) ? deviceNames[slot] : inspected.Model;
                    deviceDetails[slot] = inspected.InterfaceType + "  |  " + inspected.PartitionTableType + "  |  " + inspected.FilesystemsSummary;
                    deviceSmartText[slot] = inspected.SmartStatus;
                    deviceSizeMb[slot] = sizeMb;
                    deviceSizeText[slot] = inspected.FormattedCapacity;
                    deviceProtected[slot] = !inspected.CanInstall || RamRootVolume.IsRamDevice(device);
                    deviceTokens[slot] = inspected.IdentityToken;
                }
            }
            catch
            {
                deviceCount = 0;
            }
        }

        private void LoadPartitions()
        {
            try
            {
                int count = StorageManager.Partitions.Count;
                for (int source = 0; source < count && partitionCount < MaxPartitions; source++)
                {
                    Partition part = StorageManager.Partitions[source];
                    if (part == null)
                        continue;

                    int slot = partitionCount++;
                    ulong sizeMb = ToMegabytes(part.BlockCount, part.BlockSize);
                    partitionSourceIndex[slot] = source;
                    partitionIndexText[slot] = source.ToString();
                    partitionNames[slot] = string.IsNullOrEmpty(part.Name) ? "PARTITION " + source : part.Name;
                    string host = part.Host != null && !string.IsNullOrEmpty(part.Host.Name) ? part.Host.Name : "?";
                    string fs = FilesystemSignatureProbe.ProbePartitionFilesystem(
                        part, out string label, out bool hasFree, out ulong freeMb, out string volUuid);
                    string fsDesc = string.IsNullOrEmpty(label) ? fs : (fs + " (" + label + ")");
                    partitionFsInfo[slot] = fsDesc;

                    string role = "Data Partition";
                    bool isEsp = string.Equals((label ?? string.Empty).Trim(), "ZONDERQEFI", StringComparison.OrdinalIgnoreCase);
                    bool isForeign = (fs ?? string.Empty).StartsWith("EXT", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(fs, "exFAT", StringComparison.OrdinalIgnoreCase);
                    bool isZonderqData = string.Equals((label ?? string.Empty).Trim(), DataVolumePolicy.RequiredLabel, StringComparison.OrdinalIgnoreCase);
                    string resolvedUuid = string.IsNullOrEmpty(volUuid) ? "--" : volUuid;

                    if (part.Host != null)
                    {
                        DiskCatalogEntry hostCatalog = DiskCatalog.InspectDevice(part.Host, -1, 0);
                        if (hostCatalog != null && hostCatalog.Partitions != null)
                        {
                            for (int pi = 0; pi < hostCatalog.Partitions.Length; pi++)
                            {
                                var ps = hostCatalog.Partitions[pi];
                                if (ps != null && ps.StartSector == part.StartSector)
                                {
                                    role = ps.RoleDescription;
                                    isEsp = isEsp || ps.IsEfiPartition;
                                    isForeign = isForeign || ps.IsForeignOsPartition;
                                    if (!string.IsNullOrEmpty(ps.VolumeUuid))
                                        resolvedUuid = ps.VolumeUuid;
                                    break;
                                }
                            }
                        }
                    }

                    partitionRoles[slot] = role;
                    partitionUuids[slot] = resolvedUuid;
                    partitionDetails[slot] = "HOST " + host + "  |  " + fsDesc + "  |  " + role;
                    partitionSizeMb[slot] = sizeMb;
                    partitionSizeText[slot] = sizeMb + " MB";
                    if (hasFree && sizeMb > 0)
                    {
                        ulong clampedFree = freeMb > sizeMb ? sizeMb : freeMb;
                        ulong usedMb = sizeMb - clampedFree;
                        partitionUsageText[slot] = sizeMb + " MB (Used " + usedMb + " / Free " + clampedFree + " MB)";
                    }
                    else
                    {
                        partitionUsageText[slot] = sizeMb + " MB (Free space N/A for " + fs + ")";
                    }

                    string mnt = global::ZonderqOS.GUI.StorageMountManager.GetMountPoint(source);
                    partitionMounts[slot] = mnt;

                    bool hostProtected = part.Host == null ||
                                         RamRootVolume.IsRamPartition(part) ||
                                         DiskCatalog.IsDeviceHostingActiveRoot(part.Host) ||
                                         LimineBootMediaDetector.IsBootOrInstallationMedia(part.Host);
                    partitionProtected[slot] = hostProtected || !string.IsNullOrEmpty(mnt) ||
                                               isEsp || isForeign || isZonderqData;
                    partitionHostTokens[slot] = FindTokenForHostDevice(part.Host);
                    partitionStartSectors[slot] = part.StartSector;
                }
            }
            catch
            {
                partitionCount = 0;
            }
        }

        private DiskIdentityToken FindTokenForHostDevice(Cosmos.Kernel.HAL.Devices.Storage.IBlockDevice host)
        {
            if (host == null)
                return null;

            for (int i = 0; i < deviceCount; i++)
            {
                if (deviceTokens[i] != null && object.ReferenceEquals(deviceTokens[i].DeviceReference, host))
                    return deviceTokens[i];
            }
            return null;
        }

        private void UpdateModalTypedCache()
        {
            modalTypedText = modalConfirmLen > 0 ? new string(modalConfirmChars, 0, modalConfirmLen) : string.Empty;
            modalTypedDisplay = modalTypedText + "_";
        }

        private void LoadMounts()
        {
            try
            {
                foreach (VfsMount mount in VfsManager.Mounts)
                {
                    if (mountCount >= MaxMounts)
                        break;
                    int slot = mountCount++;
                    mountNames[slot] = mount.MountPoint;
                    mountDetails[slot] = "VFS " + mount.Name;
                    mountSources[slot] = "SRC " + mount.Source;
                }
            }
            catch
            {
                mountCount = 0;
            }
        }

        private void RescanSelectedDisk()
        {
            if (tab != 0 || deviceCount <= 0 || selection < 0 || selection >= deviceCount)
            {
                SetStatus("NO DISK SELECTED", Danger);
                return;
            }

            try
            {
                int source = deviceSourceIndex[selection];
                var device = StorageManager.GetDevice(source);
                if (device == null)
                {
                    SetStatus("CANNOT READ DISK", Danger);
                    return;
                }

                StorageManager.RescanPartitions(device);
                RefreshSnapshot();
                SetStatus("PARTITION TABLE RELOADED", Good);
            }
            catch
            {
                SetStatus("DISK RESCAN FAILED", Danger);
            }
        }

        private void ToggleSelectedPartitionMount()
        {
            if (tab != 1 || partitionCount <= 0 || selection < 0 || selection >= partitionCount)
                return;

            int source = partitionSourceIndex[selection];
            string mount = partitionMounts[selection];
            if (source == 0 || string.Equals(mount, "/", StringComparison.Ordinal))
            {
                SetStatus("SYSTEM VOLUME / IS PROTECTED", Warning);
                return;
            }

            string error;
            if (string.IsNullOrEmpty(mount))
            {
                string mountedAt;
                if (global::ZonderqOS.GUI.StorageMountManager.TryMount(source, out mountedAt, out error))
                {
                    RefreshSnapshot();
                    SetStatus("MOUNTED AT " + mountedAt, Good);
                }
                else
                {
                    SetStatus(string.IsNullOrEmpty(error) ? "MOUNT FAILED" : error, Danger);
                }
            }
            else
            {
                if (global::ZonderqOS.GUI.StorageMountManager.TryUnmount(source, out error))
                {
                    RefreshSnapshot();
                    SetStatus("UNMOUNTED (SAFE TO REMOVE)", Good);
                }
                else
                {
                    SetStatus(string.IsNullOrEmpty(error) ? "UNMOUNT FAILED" : error, Danger);
                }
            }
        }

        private void ChangeTab(int delta)
        {
            tab += delta;
            if (tab < 0) tab = 2;
            if (tab > 2) tab = 0;
            selection = 0;
            offset = 0;
            ClampSelection();
            SetStatus("VIEW CHANGED", SystemTheme.Accent);
        }

        private void MoveSelection(int delta)
        {
            int count = CurrentCount();
            if (count <= 0)
                return;
            selection += delta;
            if (selection < 0) selection = 0;
            if (selection >= count) selection = count - 1;
            KeepSelectionVisible();
        }

        private int scrollRemainder;

        public override void HandleScroll(int mouseX, int mouseY, int delta)
        {
            int steps = ZonderqOS.GUI.ScrollInput.ToSteps(delta, 1, ref scrollRemainder);
            if (steps == 0)
                return;
            int maxOffset = System.Math.Max(0, CurrentCount() - VisibleRows);
            offset = System.Math.Max(0, System.Math.Min(maxOffset, offset + steps));
        }

        private void KeepSelectionVisible()
        {
            if (selection < offset)
                offset = selection;
            if (selection >= offset + VisibleRows)
                offset = selection - VisibleRows + 1;
            int maxOffset = System.Math.Max(0, CurrentCount() - VisibleRows);
            if (offset > maxOffset) offset = maxOffset;
            if (offset < 0) offset = 0;
        }

        private void ClampSelection()
        {
            int count = CurrentCount();
            if (count <= 0)
            {
                selection = 0;
                offset = 0;
                return;
            }
            if (selection >= count) selection = count - 1;
            if (selection < 0) selection = 0;
            KeepSelectionVisible();
        }

        private int CurrentCount()
        {
            return tab == 0 ? deviceCount : tab == 1 ? partitionCount : mountCount;
        }

        private int SelectedPartitionSource()
        {
            if (tab != 1 || partitionCount <= 0 || selection < 0 || selection >= partitionCount)
                return -1;
            return partitionSourceIndex[selection];
        }

        private string SelectedPartitionMount()
        {
            if (tab != 1 || partitionCount <= 0 || selection < 0 || selection >= partitionCount)
                return null;
            return partitionMounts[selection];
        }

        private void SetStatus(string message, Color color)
        {
            statusMessage = string.IsNullOrEmpty(message) ? "READY" : message;
            statusColor = color;
        }

        private static ulong ToMegabytes(ulong blocks, ulong blockSize)
        {
            if (blocks == 0 || blockSize == 0)
                return 0;
            return (blocks * blockSize) / 1024UL / 1024UL;
        }

        private static bool Hit(int px, int py, int x, int y, int width, int height)
        {
            return px >= x && px < x + width && py >= y && py < y + height;
        }

        private void RequestPrepareSelectedDisk()
        {
            if (!SecurityContext.IsAuthenticated || SecurityContext.CurrentUid != 0)
            {
                SetStatus("BLOCKED: ROOT PRIVILEGES REQUIRED FOR DISK OPERATIONS", Danger);
                return;
            }

            if (tab != 0 || deviceCount <= 0 || selection < 0 || selection >= deviceCount)
            {
                SetStatus("NO DISK SELECTED", Danger);
                return;
            }

            if (deviceProtected[selection] || deviceTokens[selection] == null)
            {
                SetStatus("BLOCKED: ACTIVE SYSTEM OR INSTALLATION DISK IS PROTECTED", Danger);
                return;
            }

            Array.Clear(modalConfirmChars, 0, modalConfirmChars.Length);
            modalConfirmLen = 0;
            UpdateModalTypedCache();
            modalOperation = 1;
            modalDiskToken = deviceTokens[selection];
            modalPartitionStartLba = 0UL;
            modalTargetCode = modalDiskToken.DiskId;
            modalPromptText = "Type '" + modalTargetCode + "' below to confirm:";
            modalTitle = "WARNING: PREPARE & FORMAT DISK (" + modalTargetCode + ")";
            modalDescription = "All existing partitions and data on " + deviceNames[selection] +
                               " (" + deviceSizeText[selection] + ") will be permanently deleted.";
            SetStatus("TYPE " + modalTargetCode + " TO CONFIRM PREPARING DISK", Warning);
        }

        private void RequestFormatSelectedPartition()
        {
            if (!SecurityContext.IsAuthenticated || SecurityContext.CurrentUid != 0)
            {
                SetStatus("BLOCKED: ROOT PRIVILEGES REQUIRED FOR DISK OPERATIONS", Danger);
                return;
            }

            if (tab != 1 || partitionCount <= 0 || selection < 0 || selection >= partitionCount)
            {
                SetStatus("NO PARTITION SELECTED", Danger);
                return;
            }

            if (partitionProtected[selection] || partitionSourceIndex[selection] == 0 || partitionHostTokens[selection] == null)
            {
                SetStatus("BLOCKED: SYSTEM, BOOTGUARD OR MOUNTED PARTITION IS PROTECTED", Danger);
                return;
            }

            Array.Clear(modalConfirmChars, 0, modalConfirmChars.Length);
            modalConfirmLen = 0;
            UpdateModalTypedCache();
            modalOperation = 2;
            modalDiskToken = partitionHostTokens[selection];
            modalPartitionStartLba = partitionStartSectors[selection];
            modalTargetCode = "PART-" + partitionSourceIndex[selection];
            modalPromptText = "Type '" + modalTargetCode + "' below to confirm:";
            modalTitle = "WARNING: FORMAT PARTITION TO FAT32 (" + modalTargetCode + ")";
            modalDescription = "All files on partition " + partitionNames[selection] +
                               " (" + partitionSizeText[selection] + ") will be permanently erased.";
            SetStatus("TYPE " + modalTargetCode + " TO CONFIRM FAT32 FORMAT", Warning);
        }

        private void RequestDeleteSelectedPartition()
        {
            if (!SecurityContext.IsAuthenticated || SecurityContext.CurrentUid != 0)
            {
                SetStatus("BLOCKED: ROOT PRIVILEGES REQUIRED FOR DISK OPERATIONS", Danger);
                return;
            }

            if (tab != 1 || partitionCount <= 0 || selection < 0 || selection >= partitionCount)
            {
                SetStatus("NO PARTITION SELECTED", Danger);
                return;
            }

            if (partitionProtected[selection] || partitionSourceIndex[selection] == 0 || partitionHostTokens[selection] == null)
            {
                SetStatus("BLOCKED: SYSTEM, BOOTGUARD OR MOUNTED PARTITION CANNOT BE DELETED", Danger);
                return;
            }

            Array.Clear(modalConfirmChars, 0, modalConfirmChars.Length);
            modalConfirmLen = 0;
            UpdateModalTypedCache();
            modalOperation = 3;
            modalDiskToken = partitionHostTokens[selection];
            modalPartitionStartLba = partitionStartSectors[selection];
            modalTargetCode = "DEL-" + partitionSourceIndex[selection];
            modalPromptText = "Type '" + modalTargetCode + "' below to confirm:";
            modalTitle = "WARNING: DELETE PARTITION (" + partitionNames[selection] + ")";
            modalDescription = "Partition " + partitionNames[selection] +
                               " (" + partitionSizeText[selection] + ") will be removed from the partition table.";
            SetStatus("TYPE " + modalTargetCode + " TO CONFIRM PARTITION DELETION", Warning);
        }

        private void HandleModalKeyboard(KeyEvent key)
        {
            if (key.Key == ConsoleKeyEx.Escape)
            {
                modalOperation = 0;
                modalDiskToken = null;
                modalConfirmLen = 0;
                UpdateModalTypedCache();
                SetStatus("OPERATION CANCELLED", Warning);
                return;
            }

            if (key.Key == ConsoleKeyEx.Backspace)
            {
                if (modalConfirmLen > 0)
                {
                    modalConfirmChars[--modalConfirmLen] = '\0';
                    UpdateModalTypedCache();
                }
                return;
            }

            if (key.Key == ConsoleKeyEx.Enter)
            {
                ExecuteConfirmedModalOperation();
                return;
            }

            char ch = key.KeyChar;
            if (ch >= 32 && ch <= 126 && modalConfirmLen < modalConfirmChars.Length)
            {
                modalConfirmChars[modalConfirmLen++] = char.ToUpperInvariant(ch);
                UpdateModalTypedCache();
            }
        }

        private void HandleModalMouse(int mouseX, int mouseY)
        {
            int mw = 560;
            int mh = 250;
            int mx = Window.X + (Window.Width - mw) / 2;
            int my = Window.Y + (Window.Height - mh) / 2;
            int btnY = my + mh - 52;

            if (Hit(mouseX, mouseY, mx + 24, btnY, 160, 38))
            {
                modalOperation = 0;
                modalDiskToken = null;
                modalConfirmLen = 0;
                UpdateModalTypedCache();
                SetStatus("OPERATION CANCELLED", Warning);
            }
            else if (Hit(mouseX, mouseY, mx + mw - 224, btnY, 200, 38))
            {
                ExecuteConfirmedModalOperation();
            }
        }

        private void ExecuteConfirmedModalOperation()
        {
            if (!SecurityContext.IsAuthenticated || SecurityContext.CurrentUid != 0)
            {
                modalOperation = 0;
                modalDiskToken = null;
                SetStatus("BLOCKED: ROOT PRIVILEGES REQUIRED", Danger);
                return;
            }

            string typed = modalTypedText;
            if (!InstallerInputValidator.ValidateDiskConfirmation(modalTargetCode, typed))
            {
                SetStatus("CONFIRMATION MISMATCH: TYPE " + modalTargetCode + " EXACTLY", Danger);
                return;
            }

            int op = modalOperation;
            DiskIdentityToken targetToken = modalDiskToken;
            ulong targetStartLba = modalPartitionStartLba;
            string expectedCode = modalTargetCode;
            modalOperation = 0;
            modalDiskToken = null;
            modalConfirmLen = 0;
            UpdateModalTypedCache();

            if (targetToken == null)
            {
                SetStatus("TARGET DISK IDENTITY UNAVAILABLE", Danger);
                return;
            }

            if (op == 1)
            {
                if (DiskFormattingEngine.InitializeDiskWithSingleFat32Partition(
                    targetToken, typed, "ZONDERQVOL", out string err))
                {
                    RefreshSnapshot();
                    SetStatus("DISK PREPARED AND FORMATTED AS FAT32 (ZONDERQVOL)", Good);
                }
                else
                {
                    SetStatus(err ?? "DISK PREPARATION FAILED", Danger);
                }
            }
            else if (op == 2)
            {
                if (DiskFormattingEngine.FormatPartitionWithIdentity(
                    targetToken, targetStartLba, expectedCode, typed, "ZONDERQVOL ", out string err))
                {
                    RefreshSnapshot();
                    SetStatus("PARTITION FORMATTED AND VERIFIED AS FAT32", Good);
                }
                else
                {
                    SetStatus(err ?? "PARTITION FORMAT FAILED", Danger);
                }
            }
            else if (op == 3)
            {
                if (!DiskCatalog.VerifyIdentityBeforeWrite(targetToken, out string idErr))
                {
                    SetStatus(idErr ?? "DISK IDENTITY CHANGED - ABORTED", Danger);
                    return;
                }

                int mbrSlot = DiskFormattingEngine.FindRawMbrSlotByStartLba(targetToken.DeviceReference, targetStartLba);
                if (mbrSlot < 0)
                {
                    SetStatus("COULD NOT LOCATE MBR PARTITION SLOT", Danger);
                    return;
                }

                if (DiskFormattingEngine.DeletePartitionFromDisk(
                    targetToken, mbrSlot, expectedCode, typed, out string delErr))
                {
                    RefreshSnapshot();
                    SetStatus("PARTITION DELETED", Good);
                }
                else
                {
                    SetStatus(delErr ?? "DELETE FAILED", Danger);
                }
            }
        }

        private void RenderConfirmationModal(Canvas canvas)
        {
            int mw = 560;
            int mh = 250;
            int mx = Window.X + (Window.Width - mw) / 2;
            int my = Window.Y + (Window.Height - mh) / 2;

            canvas.DrawFilledRectangle(Color.FromArgb(42, 20, 24), mx, my, mw, mh);
            canvas.DrawRectangle(Danger, mx, my, mw, mh);
            canvas.DrawFilledRectangle(Danger, mx, my, mw, 34);
            SmallTextRenderer.DrawClipped(canvas, modalTitle, mx + 16, my + 10, mw - 32, Text);

            SmallTextRenderer.DrawClipped(canvas, modalDescription, mx + 20, my + 52, mw - 40, Text);
            SmallTextRenderer.Draw(canvas, "This operation will destroy data and cannot be undone.", mx + 20, my + 74, Warning);
            SmallTextRenderer.Draw(canvas, modalPromptText, mx + 20, my + 102, Text);

            canvas.DrawFilledRectangle(Surface, mx + 20, my + 124, 280, 34);
            canvas.DrawRectangle(SystemTheme.AccentBorder, mx + 20, my + 124, 280, 34);
            SmallTextRenderer.Draw(canvas, modalTypedDisplay, mx + 30, my + 135, Text);

            int btnY = my + mh - 52;
            canvas.DrawFilledRectangle(Panel, mx + 24, btnY, 160, 38);
            canvas.DrawRectangle(Border, mx + 24, btnY, 160, 38);
            SmallTextRenderer.DrawCentered(canvas, "CANCEL (ESC)", mx + 28, btnY + 12, 152, Text);

            bool match = InstallerInputValidator.ValidateDiskConfirmation(modalTargetCode, modalTypedText);
            canvas.DrawFilledRectangle(match ? Danger : Panel, mx + mw - 224, btnY, 200, 38);
            canvas.DrawRectangle(match ? Danger : Border, mx + mw - 224, btnY, 200, 38);
            SmallTextRenderer.DrawCentered(canvas, "CONFIRM & ERASE", mx + mw - 220, btnY + 12, 192, match ? Text : Muted);
        }
    }
}
