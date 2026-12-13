using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using Cosmos.Kernel.Core.Memory;
using Cosmos.Kernel.System.Diagnostics;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Storage;
using ZonderqOS.GUI.Icons;
using ZonderqOS.SystemCore;
using CosmosGc = Cosmos.Kernel.Core.Memory.GarbageCollector.GarbageCollector;
using ZonderqOS.Platform;
using ZonderqOS.Hardware;

namespace ZonderqOS.GUI.Apps
{
    public sealed class TaskManagerModernApp : Application
    {
        internal const int PageProcesses = 0;
        internal const int PagePerformance = 1;
        internal const int PageDetails = 2;
        internal const int PageServices = 3;
        internal const int PageOverview = 4;
        internal const int PageDevices = 5;
        internal const int PageDrivers = 6;
        internal const int PagePowerSensors = 7;
        internal const int PageDiagnostics = 8;

        internal const int PerfCpu = 0;
        internal const int PerfMemory = 1;
        internal const int PerfSystem = 2;
        internal const int PerfStorage = 3;
        internal const int PerfNetwork = 4;
        internal const int PerfGpu = 5;

        internal const int CpuGraphTotal = 0;
        internal const int CpuGraphLogical = 1;

        private const int HistoryLength = 120;
        private const int LogicalPerPage = 16;
        private const int InitialRowPool = 12;
        private const int MaxRecycledRows = 64;

        private sealed class ReusableScratch
        {
            private const int PreallocatedLogicalCpus = 16;
            private const int PreallocatedThreadSlots = 128;

            public readonly int[] CpuHistory = new int[HistoryLength];
            public readonly int[] MemoryHistory = new int[HistoryLength];
            public readonly List<ModernTaskRow> RecycledRows = new List<ModernTaskRow>(InitialRowPool);
            public readonly TaskManagerMemoryCache MemoryCache = new TaskManagerMemoryCache();
            public readonly TaskManagerTelemetrySnapshot Telemetry = new TaskManagerTelemetrySnapshot();
            public int[][] LogicalHistory = CreateLogicalHistory(PreallocatedLogicalCpus);
            public int[] LogicalHistoryCount = new int[PreallocatedLogicalCpus];
            public int[] LogicalHistoryWrite = new int[PreallocatedLogicalCpus];
            public int[] LogicalUsage = new int[PreallocatedLogicalCpus];
            public ulong[] LogicalBusyDelta = new ulong[PreallocatedLogicalCpus];
            public int LogicalCapacity = PreallocatedLogicalCpus;
            public uint[] PreviousThreadIds = new uint[PreallocatedThreadSlots];
            public ulong[] PreviousThreadRuntime = new ulong[PreallocatedThreadSlots];
            public bool[] PreviousThreadValid = new bool[PreallocatedThreadSlots];
            public int ThreadSlotCapacity = PreallocatedThreadSlots;

            private static int[][] CreateLogicalHistory(int count)
            {
                int[][] arrays = new int[count][];
                for (int i = 0; i < count; i++)
                    arrays[i] = new int[HistoryLength];
                return arrays;
            }
        }

        private static ReusableScratch sharedScratch;
        private static bool sharedScratchInUse;
        private static CpuHardwareInfo cachedCpuStringsFor;
        private static string cachedStaticBaseSpeedText;
        private static string cachedStaticMaxSpeedText;
        private static string cachedStaticBaseMaxSpeedText;
        private static string cachedStaticTopologyText;
        private static string cachedStaticCacheText;
        private static string cachedStaticSignatureText;

        private readonly ApplicationManager applicationManager;
        private readonly Action closeCallback;
        private readonly TaskManagerModernView view;
        private readonly CpuHardwareInfo cpuInfo;
        private readonly bool ownsSharedScratch;
        private bool releasedSharedScratch;

        private readonly List<KernelProcess> processSnapshot = new List<KernelProcess>(16);
        private readonly List<ModernTaskRow> rowPool = new List<ModernTaskRow>(InitialRowPool);
        private readonly List<ModernTaskRow> allRows = new List<ModernTaskRow>(InitialRowPool);
        private readonly List<ModernTaskRow> visibleRows = new List<ModernTaskRow>(InitialRowPool);

        private readonly int[] cpuHistory;
        private readonly int[] memoryHistory;
        private int cpuHistoryCount;
        private int cpuHistoryWrite;
        private int memoryHistoryCount;
        private int memoryHistoryWrite;

        private int[][] logicalHistory = new int[0][];
        private int[] logicalHistoryCount = new int[0];
        private int[] logicalHistoryWrite = new int[0];
        private int[] logicalUsage = new int[0];
        private ulong[] logicalBusyDelta = new ulong[0];
        private int logicalCapacity;

        private uint[] previousThreadIds = new uint[0];
        private ulong[] previousThreadRuntime = new ulong[0];
        private bool[] previousThreadValid = new bool[0];
        private int threadSlotCapacity;
        private bool hadThreadSlotScan;

        private int activePage = PageProcesses;
        private int performanceResource = PerfCpu;
        private int cpuGraphMode = CpuGraphTotal;
        private int logicalPage;
        private int selectedIndex = -1;
        private int scrollIndex;
        private int previousVisibleRows = -1;
        private long lastRefreshTicks = -1;
        private bool samplingPaused;
        private string status = "Ready";

        private int guiAppCount;
        private int kernelProcessCount;
        private int cpuUsagePercent;
        private ulong totalPages;
        private ulong freePages;
        private ulong usedMemoryPercent;
        private ulong gcHeapBytes;
        private ulong gcCommittedBytes;
        private ulong physicalInstalledBytes;
        private ulong physicalUsableBytes;
        private ulong previousUsedPagesSnapshot;
        private bool hasPreviousMemorySnapshot;
        private string cachedMemoryDetailText = "0.00 MB (0.00%)";
        private string cachedGcCommittedText = "N/A";
        private string cachedUsableRamText = "0 B";
        // Render labels rebuilt only when the underlying telemetry text changes,
        // never during RenderMemory().
        private string labelPressureSource;
        private string labelFreeSource;
        private string labelDetailSource;
        private string memoryPressureBadgeText = "PRESSURE: LOW";
        private string heapPoolUsedLabelText = "Heap Pool Used: 0.00 MB (0.00%)";
        private string freeMemoryLabelText = "Free: 0.00 MB";
        private string labelSchedulerSource;
        private int labelSchedulerThreads = -1;
        private string schedulerSuffixText = "N/A sched";
        private string schedulerBadgeText = "SCHED: Stride";
        private string schedulerDiagText = "Stride  |  Threads: 0";
        private string pressureSuffixText = "LOW pressure";
        private uint labelOnlineCpu = uint.MaxValue;
        private int labelLogicalTotal = -1;
        private string logicalHeaderText = "Logical Processors";
        private int labelDiskCount = -1;
        private string disksBadgeText = "DISKS: 0";
        private string labelNetKindSource;
        private string labelNetStateSource;
        private string networkSubtitleText = "N/A  |  OFFLINE";
        private static readonly string[] PercentLabels = BuildPercentLabels();

        private static string[] BuildPercentLabels()
        {
            string[] labels = new string[101];
            for (int i = 0; i <= 100; i++)
                labels[i] = i.ToString() + "%";
            return labels;
        }
        private int lastLayoutW = -1;
        private int lastLayoutH = -1;
        private int lastLayoutX = int.MinValue;
        private int lastLayoutY = int.MinValue;
        private int lastLayoutTab = -1;
        private int storageDeviceCount;
        private int storagePartitionCount;
        private bool networkReady;

        private uint onlineCpuCount;
        private int schedulerThreadCount;
        private int runningThreadCount;
        private int readyThreadCount;
        private int blockedThreadCount;
        private int sleepingThreadCount;
        private string schedulerName = "N/A";
        private ulong schedulerTickNs;

        private long lastCpuTimestamp;
        private ulong lastBusyCpuNs;
        private long[] prevTickBusy = new long[256];
        private long[] prevTickIdle = new long[256];
        private readonly long managerOpenedAt;

        private long clockSecond = -1;
        private long lastFormattedClockSecond = -1;
        private int lastClockDay = -1;
        private int clockHour;
        private int clockMinute;
        private int clockSecondInt;
        private string clockText = "--:--:--";
        private string dateText = "--.--.----";

        private ulong rawGcHeapPages;
        private ulong rawRatHeapPages;
        private ulong rawSysPages;
        private ulong rawGfxBufferBytes;
        private long rawDeltaPages;
        private ulong rawGcFragmentedBytes;
        private int rawGcCollectionIndex;
        private int rawGcObjectsFreed;
        private bool rawGcEnabled;

        private readonly TaskManagerMemoryCache memoryCache;
        private readonly TaskManagerTelemetrySnapshot telemetry;
        private string searchQuery = string.Empty;
        private MemoryOptimizerSnapshot optimizerSnapshot;
        private readonly string baseMaxSpeedText;

        private readonly string baseSpeedText;
        private readonly string maxSpeedText;
        private readonly string topologyText;
        private readonly string cacheText;
        private readonly string signatureText;

        public TaskManagerModernApp(int x, int y, ApplicationManager manager, Action onClose)
            : base("Task Manager")
        {
            applicationManager = manager;
            closeCallback = onClose;
            cpuInfo = CpuHardwareInfo.Detect();
            managerOpenedAt = Stopwatch.GetTimestamp();

            if (!sharedScratchInUse)
            {
                if (sharedScratch == null)
                    sharedScratch = new ReusableScratch();
                sharedScratchInUse = true;
                ownsSharedScratch = true;
                cpuHistory = sharedScratch.CpuHistory;
                memoryHistory = sharedScratch.MemoryHistory;
                Array.Clear(cpuHistory, 0, cpuHistory.Length);
                Array.Clear(memoryHistory, 0, memoryHistory.Length);
                logicalHistory = sharedScratch.LogicalHistory;
                logicalHistoryCount = sharedScratch.LogicalHistoryCount;
                logicalHistoryWrite = sharedScratch.LogicalHistoryWrite;
                logicalUsage = sharedScratch.LogicalUsage;
                logicalBusyDelta = sharedScratch.LogicalBusyDelta;
                logicalCapacity = sharedScratch.LogicalCapacity;
                Array.Clear(logicalHistoryCount, 0, logicalHistoryCount.Length);
                Array.Clear(logicalHistoryWrite, 0, logicalHistoryWrite.Length);
                Array.Clear(logicalUsage, 0, logicalUsage.Length);
                previousThreadIds = sharedScratch.PreviousThreadIds;
                previousThreadRuntime = sharedScratch.PreviousThreadRuntime;
                previousThreadValid = sharedScratch.PreviousThreadValid;
                threadSlotCapacity = sharedScratch.ThreadSlotCapacity;
                Array.Clear(previousThreadValid, 0, previousThreadValid.Length);
                memoryCache = sharedScratch.MemoryCache;
                telemetry = sharedScratch.Telemetry;
            }
            else
            {
                cpuHistory = new int[HistoryLength];
                memoryHistory = new int[HistoryLength];
                memoryCache = new TaskManagerMemoryCache();
                telemetry = new TaskManagerTelemetrySnapshot();
            }

            if (object.ReferenceEquals(cpuInfo, cachedCpuStringsFor))
            {
                baseSpeedText = cachedStaticBaseSpeedText;
                maxSpeedText = cachedStaticMaxSpeedText;
                baseMaxSpeedText = cachedStaticBaseMaxSpeedText;
                topologyText = cachedStaticTopologyText;
                cacheText = cachedStaticCacheText;
                signatureText = cachedStaticSignatureText;
            }
            else
            {
                baseSpeedText = FormatSpeed(cpuInfo.BaseMHz);
                maxSpeedText = FormatSpeed(cpuInfo.MaxMHz);
                baseMaxSpeedText = baseSpeedText + " / " + maxSpeedText;
                topologyText = Math.Max(1, cpuInfo.PhysicalCores) + " / " +
                               Math.Max(1, cpuInfo.LogicalProcessors) + " / " +
                               Math.Max(1, cpuInfo.ThreadsPerCore);
                cacheText = FormatBytes(cpuInfo.L1Bytes) + " / " + FormatBytes(cpuInfo.L2Bytes) + " / " + FormatBytes(cpuInfo.L3Bytes);
                signatureText = cpuInfo.Family + " / " + cpuInfo.Model + " / " + cpuInfo.Stepping;

                cachedCpuStringsFor = cpuInfo;
                cachedStaticBaseSpeedText = baseSpeedText;
                cachedStaticMaxSpeedText = maxSpeedText;
                cachedStaticBaseMaxSpeedText = baseMaxSpeedText;
                cachedStaticTopologyText = topologyText;
                cachedStaticCacheText = cacheText;
                cachedStaticSignatureText = signatureText;
            }

            if (ownsSharedScratch && sharedScratch.RecycledRows.Count > 0)
            {
                while (sharedScratch.RecycledRows.Count > 0)
                {
                    int last = sharedScratch.RecycledRows.Count - 1;
                    rowPool.Add(sharedScratch.RecycledRows[last]);
                    sharedScratch.RecycledRows.RemoveAt(last);
                }
            }
            while (rowPool.Count < InitialRowPool)
                rowPool.Add(new ModernTaskRow());

            EnsureLogicalCapacity(Math.Max(1, cpuInfo.LogicalProcessors));
            UpdateClock();

            Window = new Window(x, y, 1040, 690, "Task Manager");
            Window.CloseAction = Close;
            view = new TaskManagerModernView(10, 40, 1020, 635, this);
            Window.AddChild(view);

            UpdateLayout();
            RefreshSnapshot(forceFullMemory: true);
        }

        public override void Update()
        {
            // ApplicationManager updates minimized apps too. Never poll hidden
            // telemetry. On the first hidden update invalidate the CPU delta
            // baseline so a long pause cannot dilute the next utilization sample.
            if (!Window.Visible || Window.IsMinimized)
            {
                if (!samplingPaused)
                {
                    lastCpuTimestamp = 0;
                    Array.Clear(previousThreadValid, 0, previousThreadValid.Length);
                    samplingPaused = true;
                }
                lastRefreshTicks = -1;
                return;
            }

            samplingPaused = false;
            UpdateLayout();
            UpdateClock();
            // The old 30-frame interval varied from 0.3s to 15s depending
            // on GUI FPS. Snapshot cadence now uses monotonic elapsed time.
            if (TaskManagerRefreshGate.ShouldRefresh(
                Stopwatch.GetTimestamp(), lastRefreshTicks, Stopwatch.Frequency))
                RefreshSnapshot();
        }

        private void UpdateLayout()
        {
            if (Window.X == lastLayoutX && Window.Y == lastLayoutY &&
                Window.Width == lastLayoutW && Window.Height == lastLayoutH &&
                activePage == lastLayoutTab)
                return;

            lastLayoutX = Window.X;
            lastLayoutY = Window.Y;
            lastLayoutW = Window.Width;
            lastLayoutH = Window.Height;
            lastLayoutTab = activePage;

            view.X = Window.X + 10;
            view.Y = Window.Y + 40;
            view.Width = Math.Max(1, Window.Width - 20);
            view.Height = Math.Max(1, Window.Height - 50);
            int rows = view.VisibleRows;
            // Preserve a selected row that was actually on screen before
            // shrinking the window. Do not snap back to selections that the
            // user intentionally scrolled away from.
            bool selectionWasVisible = TaskManagerSelectionPolicy.IsVisible(
                selectedIndex, scrollIndex, previousVisibleRows, visibleRows.Count);
            if (rows > 0 && view.HasPaintedProcessRows &&
                rows != previousVisibleRows && selectionWasVisible)
                EnsureSelectionVisible();
            else
                ClampScroll();
            previousVisibleRows = rows;
            ClampLogicalPage();
        }

        private static readonly string[] Digits2 = PrecomputeDigits2();
        private static string[] PrecomputeDigits2()
        {
            var arr = new string[100];
            for (int i = 0; i < 100; i++)
                arr[i] = i < 10 ? "0" + i : i.ToString();
            return arr;
        }

        private static string D2(int value)
        {
            if ((uint)value < 100)
                return Digits2[value];
            return value.ToString();
        }

        private static string D4(int value)
        {
            value = Math.Max(0, value);
            if (value >= 2000 && value < 2100)
                return "20" + D2(value - 2000);
            if (value < 10) return "000" + D2(value);
            if (value < 100) return "00" + D2(value);
            if (value < 1000) return "0" + value;
            return value.ToString();
        }

        private void UpdateClock()
        {
            try
            {
                DateTime now = DateTime.Now;
                long key = now.Ticks / TimeSpan.TicksPerSecond;
                if (key == clockSecond)
                    return;
                clockSecond = key;
                clockHour = now.Hour;
                clockMinute = now.Minute;
                clockSecondInt = now.Second;
                if (now.Day != lastClockDay)
                {
                    lastClockDay = now.Day;
                    dateText = D2(now.Day) + "." + D2(now.Month) + "." + D4(now.Year);
                }
            }
            catch
            {
                clockHour = 0;
                clockMinute = 0;
                clockSecondInt = 0;
                dateText = "--.--.----";
            }
        }

        public override void HandleMouse(int mouseX, int mouseY, bool left, bool oldLeft)
        {
            Window.HandleMouse(mouseX, mouseY, left, oldLeft);
            if (!Window.Visible || Window.IsMinimized || !IsRunning)
                return;
            // A move, resize or display-mode change may occur in the same
            // input frame, before Update(). Hit-test against the new client
            // coordinates rather than the previous frame's row positions.
            if (view.X != Window.X + 10 || view.Y != Window.Y + 40 ||
                view.Width != Math.Max(1, Window.Width - 20) ||
                view.Height != Math.Max(1, Window.Height - 50))
                UpdateLayout();
            if (view.HandleScrollMouse(mouseX, mouseY, left, oldLeft))
                return;
            if (!left || oldLeft)
                return;

            int x = mouseX - view.X;
            int y = mouseY - view.Y;
            if (x < 0 || y < 0 || x >= view.Width || y >= view.Height)
                return;

            int page = view.NavAt(x, y);
            if (page >= 0)
            {
                SetPage(page);
                return;
            }

            int toolbar = view.ToolbarActionAt(x, y);
            if (toolbar == 1)
            {
                RefreshSnapshot();
                status = "Refreshed";
                return;
            }
            if (toolbar == 2)
            {
                EndSelectedTask();
                return;
            }
            if (toolbar == 3)
            {
                ExportDiagnosticReport();
                return;
            }
            if (toolbar == 4)
            {
                RunLiveDiagnostics();
                return;
            }

            if (activePage == PagePerformance)
            {
                int resource = view.PerformanceResourceAt(x, y);
                if (resource >= 0)
                {
                    if (performanceResource != resource)
                    {
                        performanceResource = resource;
                        OnTelemetrySelectionChanged();
                    }
                    return;
                }

                if (performanceResource == PerfCpu)
                {
                    int graph = view.CpuGraphModeAt(x, y);
                    if (graph >= 0)
                    {
                        if (cpuGraphMode != graph)
                        {
                            cpuGraphMode = graph;
                            OnTelemetrySelectionChanged();
                        }
                        status = graph == CpuGraphTotal ? "CPU: total" : "CPU: logical processors";
                        return;
                    }

                    int delta = view.CpuLogicalPageActionAt(x, y);
                    if (delta != 0)
                    {
                        logicalPage += delta;
                        ClampLogicalPage();
                        return;
                    }
                }
                return;
            }

            int row = view.RowAt(x, y);
            if (row >= 0 && row < visibleRows.Count)
            {
                selectedIndex = row;
                EnsureSelectionVisible();
                status = visibleRows[row].Name;
            }
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            // Keyboard can arrive before Update after a resolution switch.
            // Refresh the window and visible-row geometry before PageUp/Down,
            // selection and the potentially destructive Delete action.
            Window.EnsureDesktopBounds();
            UpdateLayout();
            // A modified key belongs to the desktop/global shortcut layer.
            // In particular Ctrl+Alt+Delete must never end the selected task.
            if ((key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) != 0)
                return;
            if (key.Key == ConsoleKeyEx.Escape)
            {
                if (!string.IsNullOrEmpty(searchQuery))
                {
                    searchQuery = string.Empty;
                    RebuildVisibleRows(null, -1, false);
                    status = "Search cleared";
                    return;
                }
                Close();
                return;
            }
            if (key.Key == ConsoleKeyEx.F1)
            {
                SetPage(PageOverview);
                return;
            }
            if (key.Key == ConsoleKeyEx.F2)
            {
                SetPage(PagePerformance);
                performanceResource = PerfCpu;
                OnTelemetrySelectionChanged();
                return;
            }
            if (key.Key == ConsoleKeyEx.F3)
            {
                SetPage(PagePerformance);
                performanceResource = PerfGpu;
                OnTelemetrySelectionChanged();
                return;
            }
            if (key.Key == ConsoleKeyEx.F4)
            {
                SetPage(PagePerformance);
                performanceResource = PerfStorage;
                OnTelemetrySelectionChanged();
                return;
            }
            if (key.Key == ConsoleKeyEx.F8)
            {
                SetPage(PagePerformance);
                performanceResource = PerfNetwork;
                OnTelemetrySelectionChanged();
                return;
            }
            if (key.Key == ConsoleKeyEx.F5)
            {
                RefreshSnapshot();
                status = "Refreshed";
                return;
            }
            if (key.Key == ConsoleKeyEx.F6)
            {
                RunLiveDiagnostics();
                return;
            }
            if (key.Key == ConsoleKeyEx.F7)
            {
                ExportDiagnosticReport();
                return;
            }
            if (key.Key == ConsoleKeyEx.F9)
            {
                SetPage(PageDevices);
                return;
            }
            if (key.Key == ConsoleKeyEx.F10)
            {
                SetPage(PageDrivers);
                return;
            }
            if (key.Key == ConsoleKeyEx.F11)
            {
                SetPage(PagePowerSensors);
                return;
            }
            if (key.Key == ConsoleKeyEx.F12)
            {
                SetPage(PageDiagnostics);
                return;
            }
            if (key.Key == ConsoleKeyEx.Tab && key.Modifiers == 0)
            {
                SetPage((activePage + 1) % 9);
                return;
            }
            if (key.Key == ConsoleKeyEx.Backspace && !string.IsNullOrEmpty(searchQuery))
            {
                searchQuery = searchQuery.Substring(0, searchQuery.Length - 1);
                RebuildVisibleRows(null, -1, false);
                status = string.IsNullOrEmpty(searchQuery) ? "Search cleared" : ("Filter: " + searchQuery);
                return;
            }
            if ((activePage == PageProcesses || activePage == PageDetails) &&
                key.Modifiers == 0 && key.KeyChar >= 32 && key.KeyChar <= 126 &&
                searchQuery.Length < 20)
            {
                searchQuery += key.KeyChar;
                RebuildVisibleRows(null, -1, false);
                status = "Filter: " + searchQuery;
                return;
            }
            // The left/right arrows switch Task Manager pages without a mouse.
            // Only plain arrows are accepted; modified keys stay reserved for
            // global desktop shortcuts and never trigger process actions.
            if (key.Modifiers == 0 && key.Key == ConsoleKeyEx.LeftArrow)
            {
                SetPage(activePage == PageProcesses ? PageServices : activePage - 1);
                return;
            }
            if (key.Modifiers == 0 && key.Key == ConsoleKeyEx.RightArrow)
            {
                SetPage(activePage == PageServices ? PageProcesses : activePage + 1);
                return;
            }
            if (activePage == PagePerformance)
            {
                // The performance dashboard used to be mouse-only. Keep
                // global Ctrl/Alt and modified keys out of this navigation.
                if (key.Modifiers != 0)
                    return;

                if (key.Key == ConsoleKeyEx.UpArrow || key.Key == ConsoleKeyEx.DownArrow)
                {
                    int nextResource = TaskManagerPerformanceNavigation.StepResource(
                        performanceResource, key.Key == ConsoleKeyEx.UpArrow ? -1 : 1);
                    if (nextResource != performanceResource)
                    {
                        performanceResource = nextResource;
                        OnTelemetrySelectionChanged();
                    }
                    status = performanceResource == PerfCpu ? "CPU" :
                        performanceResource == PerfMemory ? "Memory" : "System";
                    return;
                }

                if (performanceResource != PerfCpu)
                    return;

                // G switches the total/logical CPU graphs. PageUp/PageDown
                // and Home/End navigate logical CPU pages without a mouse.
                if (key.KeyChar == 'g' || key.KeyChar == 'G')
                {
                    cpuGraphMode = cpuGraphMode == CpuGraphTotal ? CpuGraphLogical : CpuGraphTotal;
                    OnTelemetrySelectionChanged();
                    status = cpuGraphMode == CpuGraphTotal ? "CPU: total" : "CPU: logical processors";
                    return;
                }

                if (cpuGraphMode != CpuGraphLogical)
                    return;
                if (key.Key == ConsoleKeyEx.PageUp)
                    logicalPage = TaskManagerPerformanceNavigation.ClampLogicalPage(
                        logicalPage - 1, LogicalPageCount);
                else if (key.Key == ConsoleKeyEx.PageDown)
                    logicalPage = TaskManagerPerformanceNavigation.ClampLogicalPage(
                        logicalPage + 1, LogicalPageCount);
                else if (key.Key == ConsoleKeyEx.Home)
                    logicalPage = 0;
                else if (key.Key == ConsoleKeyEx.End)
                    logicalPage = TaskManagerPerformanceNavigation.ClampLogicalPage(
                        int.MaxValue, LogicalPageCount);
                return;
            }
            if (key.Key == ConsoleKeyEx.UpArrow) Select(-1);
            else if (key.Key == ConsoleKeyEx.DownArrow) Select(1);
            else if (key.Key == ConsoleKeyEx.PageUp) Select(-view.VisibleRows);
            else if (key.Key == ConsoleKeyEx.PageDown) Select(view.VisibleRows);
            else if (key.Key == ConsoleKeyEx.Home) SelectAbsolute(0);
            else if (key.Key == ConsoleKeyEx.End) SelectAbsolute(visibleRows.Count - 1);
            else if (key.Key == ConsoleKeyEx.Delete && key.Modifiers == 0) EndSelectedTask();
        }

        private void SetPage(int page)
        {
            if (page < PageProcesses || page > PageDiagnostics || page == activePage)
                return;
            activePage = page;
            selectedIndex = -1;
            scrollIndex = 0;
            if (activePage != PagePerformance)
            {
                BuildRows();
            }
            RebuildVisibleRows(null, -1, false);
            OnTelemetrySelectionChanged();
            bool needFullHw = page == PageOverview || page == PageDevices || page == PageDrivers ||
                              page == PagePowerSensors || page == PageDiagnostics || page == PageServices;
            if (needFullHw)
            {
                int fbW = GuiManager.Instance != null && GuiManager.Instance.FramebufferWidth > 0 ? GuiManager.Instance.FramebufferWidth : (Window != null ? Window.Width : 1040);
                int fbH = GuiManager.Instance != null && GuiManager.Instance.FramebufferHeight > 0 ? GuiManager.Instance.FramebufferHeight : (Window != null ? Window.Height : 690);
                telemetry.Refresh(cpuInfo, UsedPages, totalPages, rawGfxBufferBytes,
                    fbW, fbH,
                    refreshDevicesAndStorage: true);
                RefreshRenderLabels();
            }
            status = GetPageTitle(page);
        }

        internal static string GetPageTitle(int page)
        {
            switch (page)
            {
                case PageProcesses: return "Processes";
                case PagePerformance: return "Performance";
                case PageDetails: return "Details";
                case PageServices: return "Services";
                case PageOverview: return "Overview";
                case PageDevices: return "Devices";
                case PageDrivers: return "Drivers";
                case PagePowerSensors: return "Power & Sensors";
                case PageDiagnostics: return "Diagnostics";
                default: return "Processes";
            }
        }

        internal void RunLiveDiagnostics()
        {
            bool ok = telemetry.RunLiveDiagnostics();
            activePage = PageDiagnostics;
            status = ok ? "Diagnostics: ALL OK" : "Diagnostics completed (check warnings)";
        }

        internal void ExportDiagnosticReport()
        {
            if (telemetry.ExportDiagnosticsReport(out string path))
                status = "Exported: " + path;
            else
                status = telemetry.LastExportPath;
        }

        private void OnTelemetrySelectionChanged()
        {
            if (activePage != PagePerformance)
                return;
            UpdateMemorySnapshot(performanceResource == PerfMemory);
            if (performanceResource == PerfMemory)
                optimizerSnapshot = MemoryOptimizer.GetSnapshot();
            if (performanceResource == PerfSystem || (performanceResource == PerfCpu && cpuGraphMode == CpuGraphLogical))
                UpdateCpuSnapshot();
            if (performanceResource == PerfSystem || performanceResource == PerfStorage ||
                performanceResource == PerfNetwork || performanceResource == PerfGpu)
            {
                UpdateSystemSnapshot();
                int fbW = GuiManager.Instance != null && GuiManager.Instance.FramebufferWidth > 0 ? GuiManager.Instance.FramebufferWidth : (Window != null ? Window.Width : 1040);
                int fbH = GuiManager.Instance != null && GuiManager.Instance.FramebufferHeight > 0 ? GuiManager.Instance.FramebufferHeight : (Window != null ? Window.Height : 690);
                telemetry.Refresh(cpuInfo, UsedPages, totalPages, rawGfxBufferBytes,
                    fbW, fbH,
                    refreshDevicesAndStorage: !telemetry.HasHardwareSnapshot,
                    refreshServices: false);
                RefreshRenderLabels();
            }
        }

        private void Select(int delta)
        {
            if (visibleRows.Count == 0)
                return;
            SelectAbsolute(selectedIndex < 0
                ? (delta >= 0 ? 0 : visibleRows.Count - 1)
                : selectedIndex + delta);
        }

        private void SelectAbsolute(int index)
        {
            if (visibleRows.Count == 0 || !view.HasPaintedProcessRows)
                return;
            selectedIndex = Math.Max(0, Math.Min(visibleRows.Count - 1, index));
            EnsureSelectionVisible();
            status = visibleRows[selectedIndex].Name;
        }

        // A selected task may be scrolled out of view. Never terminate an
        // invisible row: the user must see what the Delete/END TASK action targets.
        internal bool CanEndSelectedTask => activePage != PagePerformance &&
            view.HasPaintedProcessRows &&
            TaskManagerSelectionPolicy.IsVisible(selectedIndex, scrollIndex,
                view.VisibleRows, visibleRows.Count) &&
            visibleRows[selectedIndex].CanEnd && visibleRows[selectedIndex].GuiApplication != this;

        private void EndSelectedTask()
        {
            if (activePage == PagePerformance || !view.HasPaintedProcessRows ||
                !TaskManagerSelectionPolicy.IsVisible(selectedIndex, scrollIndex,
                    view.VisibleRows, visibleRows.Count))
            {
                status = "Select a visible task";
                return;
            }

            ModernTaskRow row = visibleRows[selectedIndex];
            if (!row.CanEnd)
            {
                status = "Protected task";
                return;
            }

            if (row.GuiApplication != null)
            {
                if (row.GuiApplication == this)
                {
                    status = "Close Task Manager with X";
                    return;
                }
                if (row.GuiApplication.Window?.CloseAction != null)
                    row.GuiApplication.Window.CloseAction();
                else if (applicationManager != null)
                    applicationManager.Close(row.GuiApplication);
                else
                    row.GuiApplication.Close();
                status = "Completed applications";
                RefreshSnapshot();
                return;
            }

            if (row.KernelPid > 0)
            {
                bool ok = ProcessManager.Kill(row.KernelPid);
                status = ok ? "Stop signal sent" : "Cannot stop";
                RefreshSnapshot();
            }
        }

        private void RefreshSnapshot()
        {
            RefreshSnapshot(false);
        }

        private void RefreshSnapshot(bool forceFullMemory)
        {
            if (activePage != PagePerformance)
            {
                // A user may scroll away from the selected task while the 500ms
                // telemetry timer keeps refreshing. Do not jump back to that old
                // selection on every sample; keep it visible only if it was visible
                // immediately before the refresh.
                bool selectedWasVisible = view.HasPaintedProcessRows &&
                    TaskManagerSelectionPolicy.IsVisible(selectedIndex, scrollIndex,
                        view.VisibleRows, visibleRows.Count);
                Application selectedApp = null;
                int selectedPid = -1;
                if (selectedIndex >= 0 && selectedIndex < visibleRows.Count)
                {
                    selectedApp = visibleRows[selectedIndex].GuiApplication;
                    selectedPid = visibleRows[selectedIndex].KernelPid;
                }

                BuildRows();
                RebuildVisibleRows(selectedApp, selectedPid, selectedWasVisible);
            }

            UpdateMemorySnapshot(forceFullMemory);
            UpdateCpuSnapshot();
            if (activePage == PagePerformance && performanceResource == PerfSystem)
                UpdateSystemSnapshot();
            if (forceFullMemory || (activePage == PagePerformance && performanceResource == PerfMemory))
                optimizerSnapshot = MemoryOptimizer.GetSnapshot();
            bool needStorageOrDev = forceFullMemory || !telemetry.HasHardwareSnapshot;
            bool needServices = forceFullMemory || activePage == PageServices;
            int screenFbW = GuiManager.Instance != null && GuiManager.Instance.FramebufferWidth > 0 ? GuiManager.Instance.FramebufferWidth : (Window != null ? Window.Width : 1040);
            int screenFbH = GuiManager.Instance != null && GuiManager.Instance.FramebufferHeight > 0 ? GuiManager.Instance.FramebufferHeight : (Window != null ? Window.Height : 690);
            telemetry.Refresh(cpuInfo, UsedPages, totalPages, rawGfxBufferBytes,
                screenFbW, screenFbH,
                refreshDevicesAndStorage: needStorageOrDev,
                refreshServices: needServices);
            // Start the interval after expensive sampling completes, including
            // F5 and toolbar refreshes, rather than immediately sampling again.
            RefreshRenderLabels();
            lastRefreshTicks = Stopwatch.GetTimestamp();
        }

        private ModernTaskRow AcquireRow(int index)
        {
            while (index >= rowPool.Count)
            {
                if (ownsSharedScratch && sharedScratch != null && sharedScratch.RecycledRows.Count > 0)
                {
                    int last = sharedScratch.RecycledRows.Count - 1;
                    rowPool.Add(sharedScratch.RecycledRows[last]);
                    sharedScratch.RecycledRows.RemoveAt(last);
                }
                else
                {
                    rowPool.Add(new ModernTaskRow());
                }
            }
            return rowPool[index];
        }

        private void BuildRows()
        {
            allRows.Clear();
            guiAppCount = 0;
            int slot = 0;
            Application active = applicationManager != null ? applicationManager.ActiveApplication : null;

            if (applicationManager != null)
            {
                List<Application> apps = applicationManager.Applications;
                for (int i = 0; i < apps.Count; i++)
                {
                    Application app = apps[i];
                    if (app == null || !app.IsRunning || app.Window == null)
                        continue;
                    ModernTaskRow row = AcquireRow(slot++);
                    string state = app.Window.IsMinimized ? "MINIMIZED" : active == app ? "ACTIVE" : "RUNNING";
                    row.SetApplication(app, state, app != this);
                    allRows.Add(row);
                    guiAppCount++;
                }
            }

            kernelProcessCount = ProcessManager.FillActiveProcesses(processSnapshot);
            for (int i = 0; i < processSnapshot.Count; i++)
            {
                KernelProcess process = processSnapshot[i];
                if (process == null)
                    continue;
                bool protectedProcess = string.Equals(process.Name, "sys_guardian", StringComparison.OrdinalIgnoreCase);
                ModernTaskRow row = AcquireRow(slot++);
                row.SetKernel(process, process.IsRunning ? "RUNNING" : "STOPPED", protectedProcess ? "SYSTEM PROTECTED" : "KERNEL PROCESS", !protectedProcess);
                allRows.Add(row);
            }
        }

        private void RebuildVisibleRows(Application selectedApp, int selectedPid, bool keepSelectedVisible)
        {
            visibleRows.Clear();
            if (activePage != PagePerformance)
            {
                bool hasFilter = !string.IsNullOrEmpty(searchQuery);
                for (int i = 0; i < allRows.Count; i++)
                {
                    ModernTaskRow row = allRows[i];
                    if (activePage == PageServices && !row.IsKernel)
                        continue;
                    if (hasFilter && (row.Name == null || row.Name.IndexOf(searchQuery, StringComparison.OrdinalIgnoreCase) < 0))
                        continue;
                    visibleRows.Add(row);
                }
            }

            selectedIndex = -1;
            for (int i = 0; i < visibleRows.Count; i++)
            {
                ModernTaskRow row = visibleRows[i];
                if ((selectedApp != null && row.GuiApplication == selectedApp) || (selectedPid > 0 && row.KernelPid == selectedPid))
                {
                    selectedIndex = i;
                    break;
                }
            }
            ClampScroll();
            if (keepSelectedVisible)
                EnsureSelectionVisible();
        }

        private void UpdateMemorySnapshot()
        {
            UpdateMemorySnapshot(false);
        }

        private void UpdateMemorySnapshot(bool forceFullMemory)
        {
            bool includeDetail = forceFullMemory || activePage == PagePerformance;
            bool includeFullPoolLabels = forceFullMemory ||
                (activePage == PagePerformance && performanceResource == PerfMemory);
            try
            {
                totalPages = PageAllocator.TotalPageCount;
                freePages = Math.Min(PageAllocator.FreePageCount, totalPages);
                ulong usedPages = totalPages - freePages;
                usedMemoryPercent = totalPages == 0 ? 0 : usedPages * 100UL / totalPages;
                usedMemoryPercent = Math.Min(100UL, usedMemoryPercent);

                long deltaPages = hasPreviousMemorySnapshot ? (long)usedPages - (long)previousUsedPagesSnapshot : 0;
                previousUsedPagesSnapshot = usedPages;
                hasPreviousMemorySnapshot = true;
                rawDeltaPages = deltaPages;

                if (includeFullPoolLabels)
                {
                    gcHeapBytes = 0;
                    gcCommittedBytes = 0;
                    ulong gcFragmentedBytes = 0;
                    int gcCollectionIndex = 0;
                    int gcObjectsFreed = 0;
                    bool gcEnabled = CosmosGc.IsEnabled;
                    if (gcEnabled)
                    {
                        gcHeapBytes = CosmosGc.GetHeapSizeBytes();
                        gcCommittedBytes = CosmosGc.GetTotalCommittedBytes();
                        gcFragmentedBytes = CosmosGc.GetFragmentedBytes();
                        gcCollectionIndex = CosmosGc.GetCollectionIndex();
                        gcObjectsFreed = CosmosGc.GetTotalObjectsFreed();
                    }

                    ulong pEmpty = 0, pGcHeap = 0, pSmall = 0, pMed = 0, pLarge = 0;
                    ulong pUnmanaged = 0, pPageDir = 0, pPageAlloc = 0, pSmt = 0, pExt = 0, pUnknown = 0;
                    try
                    {
                        PageAllocator.GetPageCountsByType(
                            out pEmpty, out pGcHeap, out pSmall, out pMed, out pLarge,
                            out pUnmanaged, out pPageDir, out pPageAlloc, out pSmt, out pExt, out pUnknown);
                    }
                    catch { }
                    rawGcHeapPages = pGcHeap;
                    rawRatHeapPages = pSmall + pMed + pLarge;
                    rawSysPages = pUnmanaged + pPageDir + pPageAlloc + pSmt + pExt + pUnknown;
                    rawGfxBufferBytes = GuiManager.Instance != null ? GuiManager.Instance.EstimatedGraphicsBufferBytes : 0;
                    rawGcFragmentedBytes = gcFragmentedBytes;
                    rawGcCollectionIndex = gcCollectionIndex;
                    rawGcObjectsFreed = gcObjectsFreed;
                    rawGcEnabled = gcEnabled;
                }

                if (physicalInstalledBytes == 0)
                    physicalInstalledBytes = PhysicalMemoryDetector.InstalledBytes;
                if (physicalUsableBytes == 0)
                    physicalUsableBytes = PhysicalMemoryDetector.UsableBytes;

                memoryCache.Update(usedPages, freePages, totalPages,
                                   gcHeapBytes, gcCommittedBytes,
                                   physicalInstalledBytes, physicalUsableBytes,
                                   includeDetail, includeFullPoolLabels);
                cachedMemoryDetailText = memoryCache.MemoryDetailText;
                cachedGcCommittedText = memoryCache.GcCommittedText;
                cachedUsableRamText = memoryCache.UsableRamText;
            }
            catch
            {
                totalPages = 0;
                freePages = 0;
                usedMemoryPercent = 0;
                gcHeapBytes = 0;
                gcCommittedBytes = 0;
                physicalInstalledBytes = 0;
                physicalUsableBytes = 0;
                rawGcHeapPages = 0;
                rawRatHeapPages = 0;
                rawSysPages = 0;
                rawGfxBufferBytes = 0;
                rawDeltaPages = 0;
                rawGcFragmentedBytes = 0;
                rawGcCollectionIndex = 0;
                rawGcObjectsFreed = 0;
                rawGcEnabled = false;
            }
            RecordHistory(memoryHistory, ref memoryHistoryCount, ref memoryHistoryWrite, (int)usedMemoryPercent);
            RefreshRenderLabels();
        }

        private void UpdateCpuSnapshot()
        {
            uint cpuCount = 0;
            int slots = 0;
            int totalThreads = 0;
            ulong busyTotal = 0;
            try
            {
                cpuCount = SchedulerInfo.CpuCount;
                slots = SchedulerInfo.ThreadSlotCount;
                totalThreads = SchedulerInfo.ThreadCount;
                busyTotal = SchedulerInfo.BusyCpuTimeNs;
                if (schedulerName == null || schedulerName == "N/A")
                {
                    string sName = SchedulerInfo.SchedulerName;
                    schedulerName = string.IsNullOrEmpty(sName) ? "N/A" : sName;
                }
                schedulerTickNs = SchedulerInfo.TickPeriodNs;
            }
            catch
            {
                schedulerName = "N/A";
                schedulerTickNs = 0;
            }

            onlineCpuCount = SmpTelemetry.IsAvailable ? (uint)SmpTelemetry.ActiveCpuCount : cpuCount;
            bool needThreadSlots = activePage == PagePerformance &&
                (performanceResource == PerfSystem ||
                 (performanceResource == PerfCpu && cpuGraphMode == CpuGraphLogical));
            if (needThreadSlots)
                EnsureLogicalCapacity(Math.Max(1, Math.Max(cpuInfo.LogicalProcessors, (int)cpuCount)));

            long now = Stopwatch.GetTimestamp();
            long elapsedTicks = lastCpuTimestamp == 0 ? 0 : now - lastCpuTimestamp;
            ulong elapsedNs = elapsedTicks > 0 && Stopwatch.Frequency > 0
                ? TicksToNanoseconds((ulong)elapsedTicks, (ulong)Stopwatch.Frequency)
                : 0;
            bool validWindow = lastCpuTimestamp != 0 && elapsedNs >= 1_000_000UL;

            if (needThreadSlots)
            {
                EnsureThreadSlotCapacity(Math.Max(0, slots));
                schedulerThreadCount = 0;
                runningThreadCount = 0;
                readyThreadCount = 0;
                blockedThreadCount = 0;
                sleepingThreadCount = 0;
                Array.Clear(logicalBusyDelta, 0, logicalBusyDelta.Length);

                bool threadWindow = validWindow && hadThreadSlotScan;
                for (int slot = 0; slot < slots; slot++)
                {
                    KernelThreadInfo info;
                    bool present;
                    try { present = SchedulerInfo.TryGetThreadInSlot(slot, out info); }
                    catch { info = default; present = false; }

                    if (!present)
                    {
                        if (slot < previousThreadValid.Length) previousThreadValid[slot] = false;
                        continue;
                    }

                    schedulerThreadCount++;
                    if (info.State == KernelThreadState.Running) runningThreadCount++;
                    else if (info.State == KernelThreadState.Ready) readyThreadCount++;
                    else if (info.State == KernelThreadState.Blocked) blockedThreadCount++;
                    else if (info.State == KernelThreadState.Sleeping) sleepingThreadCount++;

                    ulong delta = 0;
                    if (threadWindow && previousThreadValid[slot] && previousThreadIds[slot] == info.Id && info.TotalRuntimeNs >= previousThreadRuntime[slot])
                        delta = info.TotalRuntimeNs - previousThreadRuntime[slot];

                    if (!info.IsIdle && info.CpuId < (uint)logicalBusyDelta.Length)
                        logicalBusyDelta[info.CpuId] += delta;

                    previousThreadIds[slot] = info.Id;
                    previousThreadRuntime[slot] = info.TotalRuntimeNs;
                    previousThreadValid[slot] = true;
                }
                hadThreadSlotScan = true;
            }
            else
            {
                schedulerThreadCount = totalThreads;
                if (hadThreadSlotScan)
                {
                    Array.Clear(previousThreadValid, 0, previousThreadValid.Length);
                    hadThreadSlotScan = false;
                }
            }

            if (!validWindow)
            {
                cpuUsagePercent = 0;
                RecordHistory(cpuHistory, ref cpuHistoryCount, ref cpuHistoryWrite, 0);
                if (needThreadSlots)
                {
                    for (int cpu = 0; cpu < logicalCapacity; cpu++)
                    {
                        logicalUsage[cpu] = 0;
                        RecordHistory(logicalHistory[cpu], ref logicalHistoryCount[cpu], ref logicalHistoryWrite[cpu], 0);
                    }
                }
            }
            else
            {
                if (SmpTelemetry.IsAvailable)
                {
                    int activeN = Math.Min(logicalCapacity, Math.Max(1, (int)onlineCpuCount));
                    int sum = 0;
                    for (int cpu = 0; cpu < activeN; cpu++)
                    {
                        long b = SmpTelemetry.GetCpuBusyTicks((uint)cpu);
                        long idl = SmpTelemetry.GetCpuIdleTicks((uint)cpu);
                        long db = b >= prevTickBusy[cpu] ? b - prevTickBusy[cpu] : 0;
                        long di = idl >= prevTickIdle[cpu] ? idl - prevTickIdle[cpu] : 0;
                        prevTickBusy[cpu] = b;
                        prevTickIdle[cpu] = idl;
                        long tot = db + di;
                        int pct = tot > 0 ? (int)Math.Min(100L, (db * 100L) / tot) : 0;
                        sum += pct;
                        if (needThreadSlots)
                        {
                            logicalUsage[cpu] = pct;
                            RecordHistory(logicalHistory[cpu], ref logicalHistoryCount[cpu], ref logicalHistoryWrite[cpu], pct);
                        }
                    }
                    cpuUsagePercent = sum / activeN;
                    RecordHistory(cpuHistory, ref cpuHistoryCount, ref cpuHistoryWrite, cpuUsagePercent);
                }
                else
                {
                    ulong capacity = elapsedNs * Math.Max(1UL, (ulong)cpuCount);
                    ulong busyDelta = busyTotal >= lastBusyCpuNs ? busyTotal - lastBusyCpuNs : 0;
                    cpuUsagePercent = capacity == 0 ? 0 : (int)Math.Min(100UL, busyDelta * 100UL / capacity);
                    RecordHistory(cpuHistory, ref cpuHistoryCount, ref cpuHistoryWrite, cpuUsagePercent);

                    if (needThreadSlots)
                    {
                        for (int cpu = 0; cpu < logicalCapacity; cpu++)
                        {
                            int usage = (uint)cpu < cpuCount && elapsedNs > 0
                                ? (int)Math.Min(100UL, logicalBusyDelta[cpu] * 100UL / elapsedNs)
                                : 0;
                            logicalUsage[cpu] = usage;
                            RecordHistory(logicalHistory[cpu], ref logicalHistoryCount[cpu], ref logicalHistoryWrite[cpu], usage);
                        }
                    }
                }
            }

            lastCpuTimestamp = now;
            lastBusyCpuNs = busyTotal;
            ClampLogicalPage();
            RefreshRenderLabels();
        }

        private void EnsureLogicalCapacity(int required)
        {
            required = Math.Max(1, Math.Min(256, required));
            if (required <= logicalCapacity)
                return;
            int old = logicalCapacity;
            int size = Math.Min(256, Math.Max(required, Math.Max(4, old * 2)));
            int[][] history = new int[size][];
            int[] counts = new int[size];
            int[] writes = new int[size];
            int[] usage = new int[size];
            ulong[] busy = new ulong[size];
            for (int i = 0; i < size; i++)
            {
                history[i] = i < old ? logicalHistory[i] : new int[HistoryLength];
                if (i < old)
                {
                    counts[i] = logicalHistoryCount[i];
                    writes[i] = logicalHistoryWrite[i];
                    usage[i] = logicalUsage[i];
                }
            }
            logicalHistory = history;
            logicalHistoryCount = counts;
            logicalHistoryWrite = writes;
            logicalUsage = usage;
            logicalBusyDelta = busy;
            logicalCapacity = size;
        }

        private void EnsureThreadSlotCapacity(int required)
        {
            if (required <= threadSlotCapacity)
                return;
            int size = Math.Max(required, Math.Max(32, threadSlotCapacity * 2));
            Array.Resize(ref previousThreadIds, size);
            Array.Resize(ref previousThreadRuntime, size);
            Array.Resize(ref previousThreadValid, size);
            threadSlotCapacity = size;
        }

        private void UpdateSystemSnapshot()
        {
            networkReady = global::ZonderqOS.Network.IsReady;
            try
            {
                storageDeviceCount = StorageManager.DeviceCount;
                storagePartitionCount = StorageManager.Partitions.Count;
            }
            catch
            {
                storageDeviceCount = 0;
                storagePartitionCount = 0;
            }
            RefreshRenderLabels();
        }

        private static ulong TicksToNanoseconds(ulong ticks, ulong frequency)
        {
            if (frequency == 0) return 0;
            return ticks / frequency * 1_000_000_000UL + ticks % frequency * 1_000_000_000UL / frequency;
        }

        private static void RecordHistory(int[] history, ref int count, ref int write, int value)
        {
            value = Math.Max(0, Math.Min(100, value));
            history[write] = value;
            write = (write + 1) % history.Length;
            if (count < history.Length) count++;
        }

        private static int ReadHistory(int[] history, int count, int write, int index)
        {
            if (index < 0 || index >= count) return 0;
            int start = count < history.Length ? 0 : write;
            return history[(start + index) % history.Length];
        }

        private void EnsureSelectionVisible()
        {
            if (selectedIndex < 0 || activePage == PagePerformance) return;
            int visible = Math.Max(1, view.VisibleRows);
            if (selectedIndex < scrollIndex) scrollIndex = selectedIndex;
            else if (selectedIndex >= scrollIndex + visible) scrollIndex = selectedIndex - visible + 1;
            ClampScroll();
        }

        private void ClampScroll()
        {
            if (activePage == PagePerformance) { scrollIndex = 0; return; }
            int max = Math.Max(0, visibleRows.Count - Math.Max(1, view.VisibleRows));
            scrollIndex = Math.Max(0, Math.Min(scrollIndex, max));
        }

        private int wheelRemainder;

        public override void HandleScroll(int mouseX, int mouseY, int delta)
        {
            if (activePage == PagePerformance)
                return;
            int rows = ZonderqOS.GUI.ScrollInput.ToSteps(delta, 3, ref wheelRemainder);
            if (rows != 0)
                SetScrollIndex(scrollIndex + rows);
        }

        internal void SetScrollIndex(int value)
        {
            int max = Math.Max(0, visibleRows.Count - Math.Max(1, view.VisibleRows));
            scrollIndex = Math.Max(0, Math.Min(value, max));
        }

        private void ClampLogicalPage()
        {
            logicalPage = Math.Max(0, Math.Min(logicalPage, LogicalPageCount - 1));
        }

        private static string FormatSpeed(int mhz)
        {
            if (mhz <= 0) return "N/A";
            if (mhz >= 1000) return (mhz / 1000) + "." + ((mhz % 1000) / 100) + " GHZ";
            return mhz + " MHZ";
        }

        private static string FormatBytesSmart(ulong bytes)
        {
            if (bytes == 0) return "0 B";
            const ulong KiB = 1024UL;
            const ulong MiB = 1024UL * 1024UL;
            const ulong GiB = 1024UL * 1024UL * 1024UL;

            if (bytes >= GiB)
            {
                ulong whole = bytes / GiB;
                ulong hundredths = (bytes % GiB) * 100UL / GiB;
                return whole + "." + D2((int)hundredths) + " GB";
            }
            if (bytes >= MiB)
            {
                ulong whole = bytes / MiB;
                ulong hundredths = (bytes % MiB) * 100UL / MiB;
                return whole + "." + D2((int)hundredths) + " MB";
            }
            if (bytes >= KiB)
            {
                ulong whole = bytes / KiB;
                ulong tenths = (bytes % KiB) * 10UL / KiB;
                return whole + "." + tenths + " KB";
            }
            return bytes + " B";
        }

        private static string FormatBytes(ulong bytes)
        {
            if (bytes == 0) return "N/A";
            if (bytes >= 1024UL * 1024UL) return (bytes / (1024UL * 1024UL)) + " MB";
            if (bytes >= 1024UL) return (bytes / 1024UL) + " KB";
            return bytes + " B";
        }

        private static string FormatMiBPrecise(ulong bytes)
        {
            const ulong MiB = 1024UL * 1024UL;
            ulong whole = bytes / MiB;
            ulong hundredths = (bytes % MiB) * 100UL / MiB;
            return whole + "." + D2((int)hundredths) + " MB";
        }

        private static string FormatPercentPrecise(ulong used, ulong total)
        {
            if (total == 0) return "0.00%";
            // Floating-point ratio avoids overflowing used * 10000 on large capacities.
            // Saturate first to keep the displayed percentage in [0, 100].
            if (used >= total) return "100.00%";
            // Double rounds adjacent ulong values together near ulong.MaxValue.
            // Keep a strictly partial usage below 100% even after rounding.
            ulong scaled = Math.Min(9999UL, (ulong)((double)used / total * 10000.0));
            return (scaled / 100UL) + "." + D2((int)(scaled % 100UL)) + "%";
        }

        public override void Close()
        {
            base.Close();
            if (ownsSharedScratch && !releasedSharedScratch)
            {
                releasedSharedScratch = true;
                sharedScratch.LogicalHistory = logicalHistory;
                sharedScratch.LogicalHistoryCount = logicalHistoryCount;
                sharedScratch.LogicalHistoryWrite = logicalHistoryWrite;
                sharedScratch.LogicalUsage = logicalUsage;
                sharedScratch.LogicalBusyDelta = logicalBusyDelta;
                sharedScratch.LogicalCapacity = logicalCapacity;
                sharedScratch.PreviousThreadIds = previousThreadIds;
                sharedScratch.PreviousThreadRuntime = previousThreadRuntime;
                sharedScratch.PreviousThreadValid = previousThreadValid;
                sharedScratch.ThreadSlotCapacity = threadSlotCapacity;

                for (int i = 0; i < rowPool.Count; i++)
                {
                    ModernTaskRow row = rowPool[i];
                    if (row == null)
                        continue;
                    row.Reset();
                    if (sharedScratch.RecycledRows.Count < MaxRecycledRows)
                        sharedScratch.RecycledRows.Add(row);
                }

                Array.Clear(cpuHistory, 0, cpuHistory.Length);
                Array.Clear(memoryHistory, 0, memoryHistory.Length);
                Array.Clear(logicalHistoryCount, 0, logicalHistoryCount.Length);
                Array.Clear(logicalHistoryWrite, 0, logicalHistoryWrite.Length);
                Array.Clear(logicalUsage, 0, logicalUsage.Length);
                Array.Clear(previousThreadValid, 0, previousThreadValid.Length);
                sharedScratchInUse = false;
            }
            else
            {
                for (int i = 0; i < rowPool.Count; i++)
                    rowPool[i]?.Reset();
            }
            rowPool.Clear();
            allRows.Clear();
            visibleRows.Clear();
            processSnapshot.Clear();
            closeCallback?.Invoke();
        }

        internal List<ModernTaskRow> Rows => visibleRows;
        internal TaskManagerTelemetrySnapshot Telemetry => telemetry;
        internal string SearchQuery => searchQuery;
        internal int ActivePage => activePage;
        internal int PerformanceResource => performanceResource;
        internal int CpuGraphMode => cpuGraphMode;
        internal int SelectedIndex => selectedIndex;
        internal int ScrollIndex => scrollIndex;
        internal string Status => status;
        internal int ClockHour => clockHour;
        internal int ClockMinute => clockMinute;
        internal int ClockSecondInt => clockSecondInt;
        internal string ClockText
        {
            get
            {
                if (clockText == "--:--:--" || clockSecond != lastFormattedClockSecond)
                {
                    lastFormattedClockSecond = clockSecond;
                    clockText = D2(clockHour) + ":" + D2(clockMinute) + ":" + D2(clockSecondInt);
                }
                return clockText;
            }
        }
        internal string DateText => dateText;
        internal int GuiAppCount => guiAppCount;
        internal int KernelProcessCount => kernelProcessCount;
        internal int CpuUsagePercent => cpuUsagePercent;
        internal ulong UsedMemoryPercent => usedMemoryPercent;
        internal ulong TotalPages => totalPages;
        internal ulong FreePages => freePages;
        internal ulong UsedPages => totalPages - Math.Min(totalPages, freePages);
        internal ulong UsedMemoryMb => UsedPages * PageAllocator.PageSize / (1024UL * 1024UL);
        internal ulong TotalMemoryMb => totalPages * PageAllocator.PageSize / (1024UL * 1024UL);
        internal ulong GcHeapMb => gcHeapBytes / (1024UL * 1024UL);
        internal ulong GcCommittedMb => gcCommittedBytes / (1024UL * 1024UL);
        internal string UsedMemoryText => memoryCache.UsedMemoryText;
        internal string FreeMemoryText => memoryCache.FreeMemoryText;
        internal string MemoryPressureBadgeText => memoryPressureBadgeText;
        internal string HeapPoolUsedLabelText => heapPoolUsedLabelText;
        internal string FreeMemoryLabelText => freeMemoryLabelText;
        internal string SchedulerSuffixText => schedulerSuffixText;
        internal string SchedulerBadgeText => schedulerBadgeText;
        internal string SchedulerDiagText => schedulerDiagText;
        internal string PressureSuffixText => pressureSuffixText;
        internal string LogicalHeaderText => logicalHeaderText;
        internal string DisksBadgeText => disksBadgeText;
        internal string NetworkSubtitleText => networkSubtitleText;
        internal string CpuPercentText => PercentLabels[Math.Max(0, Math.Min(100, cpuUsagePercent))];

        private void RefreshRenderLabels()
        {
            if (telemetry == null || memoryCache == null)
                return;
            string pressure = telemetry.MemoryPressureText;
            if (!ReferenceEquals(pressure, labelPressureSource))
            {
                labelPressureSource = pressure;
                memoryPressureBadgeText = "PRESSURE: " + pressure;
                pressureSuffixText = pressure + " pressure";
            }
            string sched = schedulerName;
            if (!ReferenceEquals(sched, labelSchedulerSource) || schedulerThreadCount != labelSchedulerThreads)
            {
                labelSchedulerSource = sched;
                labelSchedulerThreads = schedulerThreadCount;
                string shown = sched ?? "Stride";
                schedulerSuffixText = sched + " sched";
                schedulerBadgeText = "SCHED: " + shown;
                schedulerDiagText = shown + "  |  Threads: " + schedulerThreadCount;
            }
            int logicalTotal = LogicalDisplayCount;
            if (onlineCpuCount != labelOnlineCpu || logicalTotal != labelLogicalTotal)
            {
                labelOnlineCpu = onlineCpuCount;
                labelLogicalTotal = logicalTotal;
                logicalHeaderText = "Logical Processors (Active Online: " + onlineCpuCount + " / Detected: " + logicalTotal + ")";
            }
            if (storageDeviceCount != labelDiskCount)
            {
                labelDiskCount = storageDeviceCount;
                disksBadgeText = "DISKS: " + storageDeviceCount;
            }
            string netKind = telemetry.NetKindText;
            string netState = telemetry.NetStateText;
            if (!ReferenceEquals(netKind, labelNetKindSource) || !ReferenceEquals(netState, labelNetStateSource))
            {
                labelNetKindSource = netKind;
                labelNetStateSource = netState;
                networkSubtitleText = (netKind ?? "N/A") + "  |  " + (netState ?? "OFFLINE");
            }
            string detail = memoryCache.MemoryDetailText;
            if (!ReferenceEquals(detail, labelDetailSource))
            {
                labelDetailSource = detail;
                heapPoolUsedLabelText = "Heap Pool Used: " + detail;
            }
            string free = memoryCache.FreeMemoryText;
            if (!ReferenceEquals(free, labelFreeSource))
            {
                labelFreeSource = free;
                freeMemoryLabelText = "Free: " + free;
            }
        }
        internal string TotalMemoryText => memoryCache.TotalMemoryText;
        internal string MemoryUsageText => memoryCache.MemoryUsageText;
        internal string GcHeapText => memoryCache.GcHeapText;
        internal string GcCommittedText => memoryCache.GcCommittedText;
        internal string GcFragmentationText => memoryCache.GcFragmentationText;
        internal string GcCollectionsText => memoryCache.GcCollectionsText;
        internal string PageBreakdownText => memoryCache.PageBreakdownText;
        internal string GraphicsBuffersText => memoryCache.GraphicsBuffersText;
        internal ulong OptimizerSamples => (ulong)Math.Max(0L, optimizerSnapshot.Samples);
        internal ulong OptimizerRequests => (ulong)Math.Max(0L, optimizerSnapshot.Requests);
        internal ulong OptimizerSweeps => (ulong)Math.Max(0L, optimizerSnapshot.Sweeps);
        internal ulong OptimizerDetachedBuffers => (ulong)Math.Max(0L, optimizerSnapshot.DetachedBuffers);
        internal ulong OptimizerCandidateKiB => optimizerSnapshot.CandidateBytes / 1024UL;
        internal string MemoryDeltaText => memoryCache.MemoryDeltaText;
        internal string InstalledRamText => memoryCache.InstalledRamText;
        internal string UsableRamText => memoryCache.UsableRamText;
        internal string HeapPoolText => memoryCache.HeapPoolText;
        internal string MemoryDetailText => memoryCache.MemoryDetailText;
        internal string MemoryPagesText => memoryCache.MemoryPagesText;
        internal string HardwareRamText => memoryCache.HardwareRamText;
        internal string BaseMaxSpeedText => baseMaxSpeedText;
        internal int StorageDeviceCount => storageDeviceCount;
        internal int StoragePartitionCount => storagePartitionCount;
        internal bool NetworkReady => networkReady;
        internal uint OnlineCpuCount => onlineCpuCount;
        internal int SchedulerThreadCount => schedulerThreadCount;
        internal int RunningThreadCount => runningThreadCount;
        internal int ReadyThreadCount => readyThreadCount;
        internal int BlockedThreadCount => blockedThreadCount;
        internal int SleepingThreadCount => sleepingThreadCount;
        internal string SchedulerName => schedulerName;
        internal ulong SchedulerTickUs => schedulerTickNs / 1000UL;
        internal CpuHardwareInfo CpuInfo => cpuInfo;
        internal string BaseSpeedText => baseSpeedText;
        internal string MaxSpeedText => maxSpeedText;
        internal string TopologyText => topologyText;
        internal string CacheText => cacheText;
        internal string SignatureText => signatureText;
        internal int CpuHistoryCount => cpuHistoryCount;
        internal int MemoryHistoryCount => memoryHistoryCount;
        internal int HistoryCapacity => HistoryLength;
        internal int GetCpuHistory(int index) => ReadHistory(cpuHistory, cpuHistoryCount, cpuHistoryWrite, index);
        internal int GetMemoryHistory(int index) => ReadHistory(memoryHistory, memoryHistoryCount, memoryHistoryWrite, index);
        internal int GetLogicalHistory(int cpu, int index) => cpu >= 0 && cpu < logicalCapacity ? ReadHistory(logicalHistory[cpu], logicalHistoryCount[cpu], logicalHistoryWrite[cpu], index) : 0;
        internal int GetLogicalHistoryCount(int cpu) => cpu >= 0 && cpu < logicalCapacity ? logicalHistoryCount[cpu] : 0;
        internal int GetLogicalUsage(int cpu) => cpu >= 0 && cpu < logicalCapacity ? logicalUsage[cpu] : 0;
        internal int LogicalDisplayCount => Math.Min(logicalCapacity, Math.Max(Math.Max(1, cpuInfo.LogicalProcessors), Math.Max(1, (int)onlineCpuCount)));
        internal int LogicalPageCount => Math.Max(1, (LogicalDisplayCount + LogicalPerPage - 1) / LogicalPerPage);
        internal int LogicalPageStart => logicalPage * LogicalPerPage;
        internal int LogicalPageIndex => logicalPage;
        internal int LogicalPerPageCount => LogicalPerPage;
        internal ulong RawGcHeapPages => rawGcHeapPages;
        internal ulong RawRatHeapPages => rawRatHeapPages;
        internal ulong RawSysPages => rawSysPages;
        internal ulong RawGfxBufferBytes => rawGfxBufferBytes;
        internal long RawDeltaPages => rawDeltaPages;
        internal ulong RawGcFragmentedBytes => rawGcFragmentedBytes;
        internal int RawGcCollectionIndex => rawGcCollectionIndex;
        internal int RawGcObjectsFreed => rawGcObjectsFreed;
        internal bool RawGcEnabled => rawGcEnabled;
        internal ulong UptimeSeconds => Stopwatch.Frequency > 0 && Stopwatch.GetTimestamp() > 0 ? (ulong)Stopwatch.GetTimestamp() / (ulong)Stopwatch.Frequency : 0;
        internal ulong ManagerOpenSeconds => Stopwatch.Frequency > 0 ? (ulong)Math.Max(0L, Stopwatch.GetTimestamp() - managerOpenedAt) / (ulong)Stopwatch.Frequency : 0;
    }

    internal sealed class ModernTaskRow
    {
        public string Name = "";
        public string State = "";
        public string Detail = "";
        public Application GuiApplication;
        public int KernelPid;
        public bool CanEnd;
        public bool IsKernel;
        public int WindowWidth;
        public int WindowHeight;

        public void Reset()
        {
            GuiApplication = null;
            KernelPid = -1;
            IsKernel = false;
            CanEnd = false;
            Name = "";
            State = "";
            Detail = "";
            WindowWidth = 0;
            WindowHeight = 0;
        }

        public void SetApplication(Application app, string state, bool canEnd)
        {
            GuiApplication = app;
            KernelPid = -1;
            IsKernel = false;
            CanEnd = canEnd;
            Name = app == null || string.IsNullOrEmpty(app.Name) ? "Application" : app.Name;
            State = state;
            Detail = "GUI WINDOW";
            WindowWidth = app != null && app.Window != null ? app.Window.Width : 0;
            WindowHeight = app != null && app.Window != null ? app.Window.Height : 0;
        }

        public void SetKernel(KernelProcess process, string state, string detail, bool canEnd)
        {
            GuiApplication = null;
            KernelPid = process == null ? -1 : process.PID;
            IsKernel = true;
            CanEnd = canEnd;
            Name = process == null || string.IsNullOrEmpty(process.Name) ? "kernel" : process.Name;
            State = state;
            Detail = detail;
            WindowWidth = 0;
            WindowHeight = 0;
        }
    }

    internal sealed class TaskManagerModernView : Widget
    {
        private const int SidebarWidth = 170;
        private const int HeaderHeight = 54;
        private const int SummaryTop = 60;
        private const int SummaryHeight = 48;
        private const int TableHeaderTop = 116;
        private const int TableHeaderHeight = 30;
        private const int ListTop = 146;
        private const int FooterHeight = 28;
        private const int RowHeight = 36;
        private const int ScrollReserve = 16;
        private const int NavTop = 60;
        private const int NavHeight = 42;
        private const int PerfCardHeight = 72;
        private const int PerfCardGap = 10;

        private static Color Chrome => SystemTheme.WindowBackground;
        private static Color Sidebar => SystemTheme.SidebarSurface;
        private static Color PanelBg => SystemTheme.SurfaceElevated;
        private static Color PanelAlt => SystemTheme.WindowTitlebar;
        private static Color SelectedBg => SystemTheme.SurfaceSelected;
        private static Color Border => SystemTheme.Border;
        private static Color Accent => SystemTheme.Accent;
        private static Color Text => SystemTheme.PrimaryText;
        private static Color Muted => SystemTheme.MutedText;
        private static Color Good => SystemTheme.Success;

        private readonly TaskManagerModernApp app;
        private readonly ScrollBar scrollBar;

        public TaskManagerModernView(int x, int y, int width, int height, TaskManagerModernApp owner) : base(x, y, width, height)
        {
            app = owner;
            scrollBar = new ScrollBar(0, 0, 10, 100);
            scrollBar.ValueChanged = value => app.SetScrollIndex(value);
        }

        // A wide but short window needs the same compact layout as a narrow one.
        // Otherwise the 146px table origin can overlap the footer or leave the client.
        private bool CompactProcessLayout => Width < 550 ||
            Height < ListTop + FooterHeight + RowHeight + 6;
        // The 16-logical-CPU grid needs four 72px rows and three 8px gaps.
        // Its top is 144px from the client origin; keep an 18px gap above
        // the 28px footer (144 + 4 * 72 + 3 * 8 + 18 + 28 = 502).
        // A full layout at 460-501px otherwise draws CPU cards over the footer.
        private bool CompactPerformanceLayout => Width < 900 || Height < 502;
        private int ListTopForView => CompactProcessLayout ? 64 : ListTop;
        // No synthetic row may overlap the footer on a short firmware mode.
        // A zero-row view is intentionally noninteractive, including Delete.
        private int ListHeightForView => Math.Max(0, Height - ListTopForView - FooterHeight - 6);
        private int TableRowWidthForView => Width - SidebarWidth - 12 - ScrollReserve;
        public int VisibleRows => ListHeightForView / RowHeight;
        // A complete row needs enough width for the Details page's
        // 52px PID/name offset plus at least one clipped name glyph.
        // Below 60px the old renderer painted outside the row while its
        // invisible selection remained actionable by Delete.
        internal bool HasPaintedProcessRows => VisibleRows > 0 &&
            TableRowWidthForView >= 60;

        public int NavAt(int x, int y)
        {
            if (Width < SidebarWidth || x < 0 || x >= Width || y < 0 || y >= Height ||
                x < 6 || x >= SidebarWidth - 6 || y < NavTop) return -1;
            if (Height < 300)
            {
                // Same 2x2 navigation layout as DrawNav on short screens.
                int relativeX = x - 6;
                int relativeY = y - NavTop;
                int column = relativeX / 80;
                int row = relativeY / 36;
                if (column > 1 || row > 1 || relativeX % 80 >= 76 ||
                    relativeY % 36 >= 32 || NavTop + row * 36 + 32 > Height)
                    return -1;
                return row * 2 + column;
            }
            int relative = y - NavTop;
            int page = relative / NavHeight;
            return page >= 0 && page <= 8 && relative < NavHeight * 9 ? page : -1;
        }

        public int ToolbarActionAt(int x, int y)
        {
            // Match the painted 30px header buttons exactly (Y+10..Y+39).
            // The old 8..41 hitbox could end a task on invisible pixels;
            // a short client must not accept clicks when RenderHeader skips.
            if (Width < SidebarWidth + 64 || Height < HeaderHeight + 2 ||
                x < SidebarWidth || x >= Width || y < 10 || y >= 40) return 0;
            if (Width < 550)
                return x >= Width - 42 && x < Width - 10 ? 1 : 0;
            int refresh = Width - 210;
            int end = Width - 114;
            if (x >= refresh && x < refresh + 88) return 1;
            if (app.CanEndSelectedTask &&
                x >= end && x < end + 100) return 2;
            if (Width >= 820)
            {
                int exportBtn = refresh - 246;
                int diagBtn = refresh - 154;
                if (x >= exportBtn && x < exportBtn + 86) return 3;
                if (x >= diagBtn && x < diagBtn + 76) return 4;
            }
            return 0;
        }

        public int PerformanceResourceAt(int x, int y)
        {
            if (app.ActivePage != TaskManagerModernApp.PagePerformance ||
                Width < SidebarWidth + 96 || Height < 134) return -1;
            if (CompactPerformanceLayout)
            {
                // Compact mode renders three horizontal resource buttons.
                // Use exactly the same positions for mouse hit-testing.
                int left = SidebarWidth + 8;
                int available = Math.Max(1, Width - SidebarWidth - 16);
                int buttonWidth = Math.Max(1, (available - 8) / 3);
                if (y < 64 || y >= 106 || x < left) return -1;
                int relative = x - left;
                int index = relative / (buttonWidth + 4);
                return index >= 0 && index < 3 &&
                    relative % (buttonWidth + 4) < buttonWidth ? index : -1;
            }

            int cardLeft = SidebarWidth + 10;
            int top = 64;
            int relativeY = y - top;
            int stride = PerfCardHeight + PerfCardGap;
            if (x < cardLeft || x >= cardLeft + 154 || relativeY < 0) return -1;
            int card = relativeY / stride;
            return card >= 0 && card <= 5 && relativeY % stride < PerfCardHeight ? card : -1;
        }

        public int CpuGraphModeAt(int x, int y)
        {
            if (CompactPerformanceLayout || app.ActivePage != TaskManagerModernApp.PagePerformance || app.PerformanceResource != TaskManagerModernApp.PerfCpu) return -1;
            int panelX = SidebarWidth + 180;
            int top = 86;
            if (y < top || y >= top + 26) return -1;
            if (x >= panelX && x < panelX + 92) return TaskManagerModernApp.CpuGraphTotal;
            if (x >= panelX + 98 && x < panelX + 212) return TaskManagerModernApp.CpuGraphLogical;
            return -1;
        }

        public int CpuLogicalPageActionAt(int x, int y)
        {
            if (app.ActivePage != TaskManagerModernApp.PagePerformance ||
                app.PerformanceResource != TaskManagerModernApp.PerfCpu ||
                CompactPerformanceLayout || app.CpuGraphMode != TaskManagerModernApp.CpuGraphLogical ||
                app.LogicalPageCount <= 1) return 0;
            // RenderCpu starts at y=64; RenderLogicalCpu at +58 and DrawArrow at -8.
            // The arrow's actual top is 114, not the graph heading's 122.
            int top = 114;
            // RenderPerformance uses a 10px right inset for the graph panel.
            int right = Width - 10;
            if (y < top || y >= top + 26) return 0;
            if (x >= right - 60 && x < right - 34) return -1;
            if (x >= right - 28 && x < right - 2) return 1;
            return 0;
        }

        public int RowAt(int x, int y)
        {
            if (app.ActivePage == TaskManagerModernApp.PagePerformance || !HasPaintedProcessRows) return -1;
            int contentX = SidebarWidth + 8;
            int listTop = ListTopForView;
            int listH = ListHeightForView;
            // Do not select a process in the 4px gap between painted rows and the scrollbar.
            if (x < contentX || x >= contentX + TableRowWidthForView ||
                y < listTop || y >= listTop + listH) return -1;
            int rowOffset = (y - listTop) / RowHeight;
            // RenderTable paints only VisibleRows complete rows. A click in
            // the unused bottom strip must not select an invisible process.
            if (rowOffset >= VisibleRows)
                return -1;
            int index = app.ScrollIndex + rowOffset;
            return index >= 0 && index < app.Rows.Count ? index : -1;
        }

        public bool HandleScrollMouse(int mouseX, int mouseY, bool left, bool oldLeft)
        {
            if (app.ActivePage == TaskManagerModernApp.PagePerformance || !HasPaintedProcessRows) return false;
            UpdateScrollBar();
            return scrollBar.HandleMouse(mouseX, mouseY, left, oldLeft);
        }

        private void UpdateScrollBar()
        {
            int listH = ListHeightForView;
            scrollBar.X = X + Width - 15;
            scrollBar.Y = Y + ListTopForView + 2;
            scrollBar.Width = 10;
            scrollBar.Height = Math.Max(24, listH - 4);
            scrollBar.SetRange(app.Rows.Count, VisibleRows);
            scrollBar.Value = app.ScrollIndex;
        }

        public override void Render(Canvas canvas)
        {
            if (!Visible) return;
            app.Telemetry.RecordRenderedFrame();
            canvas.DrawFilledRectangle(Chrome, X, Y, Width, Height);
            canvas.DrawRectangle(Border, X, Y, Width, Height);
            RenderSidebar(canvas);
            RenderHeader(canvas);
            if (app.ActivePage == TaskManagerModernApp.PagePerformance) RenderPerformance(canvas);
            else if (app.ActivePage == TaskManagerModernApp.PageOverview) RenderOverviewPage(canvas);
            else if (app.ActivePage == TaskManagerModernApp.PageDevices) RenderDevicesPage(canvas);
            else if (app.ActivePage == TaskManagerModernApp.PageDrivers) RenderDriversPage(canvas);
            else if (app.ActivePage == TaskManagerModernApp.PagePowerSensors) RenderPowerSensorsPage(canvas);
            else if (app.ActivePage == TaskManagerModernApp.PageDiagnostics) RenderDiagnosticsPage(canvas);
            else RenderProcessPage(canvas);
            RenderFooter(canvas);
        }

        private void RenderSidebar(Canvas canvas)
        {
            if (Width < 2 || Height < 3)
                return;
            int paintedWidth = Math.Min(SidebarWidth, Width - 1);
            canvas.DrawFilledRectangle(Sidebar, X + 1, Y + 1, paintedWidth - 1, Height - 2);
            canvas.DrawLine(Border, X + paintedWidth, Y + 1, X + paintedWidth, Y + Height - 2);
            if (Width < SidebarWidth || Height < 36)
                return;
            UiControls.DrawZonderqEmblem(canvas, X + 14, Y + 13, 28, true);
            ModernFontAtlas.DrawTextClipped(canvas, "Task Manager", X + 48, Y + 12, SidebarWidth - 54,
                ModernFontSize.Body, Text, Sidebar);
            ModernFontAtlas.DrawTextClipped(canvas, "System Monitor V4", X + 48, Y + 29, SidebarWidth - 54,
                ModernFontSize.Small, Muted, Sidebar);
            canvas.DrawLine(Border, X + 12, Y + 50, X + SidebarWidth - 12, Y + 50);

            DrawNav(canvas, 0, "Processes", IconType.AppCenter);
            DrawNav(canvas, 1, "Performance", IconType.Terminal);
            DrawNav(canvas, 2, "Details", IconType.List);
            DrawNav(canvas, 3, "Services", IconType.Settings);
            if (Height < 300)
                return;
            DrawNav(canvas, 4, "Overview", IconType.Start);
            DrawNav(canvas, 5, "Devices", IconType.HardDisk);
            DrawNav(canvas, 6, "Drivers", IconType.Install);
            DrawNav(canvas, 7, "Power & Sensors", IconType.Shutdown);
            DrawNav(canvas, 8, "Diagnostics", IconType.About);
            int bottom = Y + Height - 68;
            if (bottom > Y + NavTop + 9 * NavHeight + 10)
            {
                UiPainter.RoundedPanel(canvas, X + 10, bottom - 4, SidebarWidth - 20, 56,
                    UiMetrics.TileRadius, PanelBg, Border);
                ModernFontAtlas.DrawTextClipped(canvas, "SYSTEM CLOCK", X + 18, bottom + 3, SidebarWidth - 36, ModernFontSize.Small, Muted, PanelBg);
                ModernFontAtlas.DrawTimeCentered(canvas, app.ClockHour, app.ClockMinute, app.ClockSecondInt, true,
                    X + 14, bottom + 21, 70, ModernFontSize.Small, Accent, PanelBg);
                ModernFontAtlas.DrawTextClipped(canvas, app.DateText, X + 84, bottom + 21, 72, ModernFontSize.Small, Muted, PanelBg);
            }
        }

        private void DrawNav(Canvas canvas, int page, string label, IconType icon)
        {
            if (Height < 300)
            {
                if (NavTop + (page / 2) * 36 + 32 > Height)
                    return;
                int compactX = X + 6 + (page % 2) * 80;
                int compactY = Y + NavTop + (page / 2) * 36;
                bool compactActive = app.ActivePage == page;
                Color cBg = compactActive ? SelectedBg : Sidebar;
                UiPainter.RoundedPanel(canvas, compactX, compactY, 76, 32, UiMetrics.TileRadius, cBg, compactActive ? SystemTheme.AccentBorder : Sidebar);
                if (compactActive)
                    canvas.DrawFilledRectangle(Accent, compactX, compactY + 5, 3, 22);
                IconManager.DrawBadge(canvas, icon, compactX + 5, compactY + 5, 22, 5);
                string compactLabel = page == 0 ? "Proc" : page == 1 ? "Perf" :
                    page == 2 ? "Det" : "Svc";
                ModernFontAtlas.DrawTextClipped(canvas, compactLabel,
                    compactX + 30, compactY + 9, 42, ModernFontSize.Small,
                    compactActive ? Text : Muted, cBg);
                return;
            }
            int y = Y + NavTop + page * NavHeight;
            bool active = app.ActivePage == page;
            UiComponents.DrawSidebarItem(canvas, X + 8, y + 2, SidebarWidth - 16, NavHeight - 4,
                icon, label, active, false);
        }

        private void RenderHeader(Canvas canvas)
        {
            if (Width < SidebarWidth + 64 || Height < HeaderHeight + 2)
                return;
            int contentX = X + SidebarWidth + 8;
            string title = TaskManagerModernApp.GetPageTitle(app.ActivePage);
            if (Width < 550)
            {
                UiTypography.Subheading(canvas, title, contentX + 4, Y + 14,
                    Math.Max(1, Width - SidebarWidth - 64), Text, Chrome);
                DrawButton(canvas, X + Width - 42, Y + 10, 32, "", IconType.Refresh, false, true);
                canvas.DrawLine(Border, contentX, Y + HeaderHeight, X + Width - 4, Y + HeaderHeight);
                return;
            }
            UiTypography.DisplayHeading(canvas, title, contentX + 4, Y + 9, 210, Text, Chrome);
            int refresh = X + Width - 210;
            int end = X + Width - 114;
            int clock = Math.Max(contentX + 120, refresh - 154);
            if (Width >= 820)
            {
                bool isSearchPage = app.ActivePage == TaskManagerModernApp.PageProcesses || app.ActivePage == TaskManagerModernApp.PageDetails;
                int searchX = isSearchPage ? contentX + 158 : contentX + 216;
                int searchW = Math.Max(0, Math.Min(164, refresh - 256 - searchX));
                if (searchW >= 84 && isSearchPage)
                {
                    UiComponents.DrawSearchField(canvas, searchX, Y + 11, searchW, 28,
                        app.SearchQuery, "Filter tasks...", !string.IsNullOrEmpty(app.SearchQuery));
                }
                else if (searchW >= 104)
                {
                    UiComponents.DrawStatusBadge(canvas, searchX, Y + 13, Math.Min(126, searchW), 24, "LIVE TELEMETRY", Good);
                }
                DrawButton(canvas, refresh - 246, Y + 10, 86, "Export", IconType.File, false, true);
                DrawButton(canvas, refresh - 154, Y + 10, 76, "Diag", IconType.About, false, true);
            }
            if (refresh - clock >= 72 && Width < 820)
            {
                ModernFontAtlas.DrawTimeCentered(canvas, app.ClockHour, app.ClockMinute, app.ClockSecondInt, true,
                    clock, Y + 10, 72, ModernFontSize.Small, Text, Chrome);
                ModernFontAtlas.DrawTextClipped(canvas, app.DateText, clock + 4, Y + 26, 72, ModernFontSize.Small, Muted, Chrome);
            }
            DrawButton(canvas, refresh, Y + 10, 88, "Refresh", IconType.Refresh, false, true);
            DrawButton(canvas, end, Y + 10, 100, "End Task", IconType.Close, true, app.CanEndSelectedTask);
            canvas.DrawLine(Border, contentX, Y + HeaderHeight, X + Width - 4, Y + HeaderHeight);
        }

        private void DrawButton(Canvas canvas, int x, int y, int width, string label, IconType icon, bool danger, bool enabled)
        {
            Color bg = !enabled ? PanelAlt
                : danger ? (SystemTheme.IsLightTheme ? Color.FromArgb(248, 226, 230) : Color.FromArgb(92, 34, 42))
                : SystemTheme.ButtonBackground;
            Color border = !enabled ? Border : danger ? SystemTheme.Error : Border;
            UiPainter.RoundedPanel(canvas, x, y, width, 30, UiMetrics.ButtonRadius, bg, border);
            Color fg = !enabled ? Muted : danger ? (SystemTheme.IsLightTheme ? SystemTheme.Error : Color.FromArgb(255, 190, 194)) : Text;
            if (width < 40)
            {
                IconManager.DrawTinted(canvas, icon, x + (width - 16) / 2, y + 7, 16, 16, fg, bg);
                return;
            }
            IconManager.DrawTinted(canvas, icon, x + 7, y + 7, 16, 16, fg, bg);
            ModernFontAtlas.DrawTextClipped(canvas, label, x + 28, y + 8, width - 32, ModernFontSize.Small, fg, bg);
        }

        private void RenderProcessPage(Canvas canvas)
        {
            int x = X + SidebarWidth + 8;
            int width = Width - SidebarWidth - 12;
            if (CompactProcessLayout)
            {
                RenderTable(canvas, x, width);
                return;
            }
            int gap = 8;
            int cardW = Math.Max(86, (width - gap * 3) / 4);
            UiComponents.DrawMetricCardNum(canvas, x, Y + SummaryTop, cardW, SummaryHeight,
                "GUI APPS", (ulong)app.GuiAppCount, "", "Active windows", SystemTheme.ChartCpu);
            UiComponents.DrawMetricCardNum(canvas, x + cardW + gap, Y + SummaryTop, cardW, SummaryHeight,
                "THREADS", (ulong)Math.Max(0, app.SchedulerThreadCount), "", app.SchedulerSuffixText, SystemTheme.ChartStorage);
            string smpBadge = app.OnlineCpuCount > 1
                ? (app.CpuInfo.SmtSupported ? "SMP+SMT active" : "SMP active")
                : "Single-core active";
            UiComponents.DrawMetricCardNum(canvas, x + (cardW + gap) * 2, Y + SummaryTop, cardW, SummaryHeight,
                "CPU LOAD", (ulong)app.CpuUsagePercent, "%", smpBadge, SystemTheme.Accent, app.CpuUsagePercent);
            UiComponents.DrawMetricCard(canvas, x + (cardW + gap) * 3, Y + SummaryTop, cardW, SummaryHeight,
                "HEAP MEMORY", app.MemoryUsageText, app.PressureSuffixText, SystemTheme.ChartMemory);
            RenderTable(canvas, x, width);
        }

        private void DrawSummary(Canvas canvas, int x, int width, string title, ulong value, string detail, bool percent, Color stripe)
        {
            int y = Y + SummaryTop;
            UiPainter.RoundedPanel(canvas, x, y, width, SummaryHeight, UiMetrics.TileRadius, PanelBg, Border);
            canvas.DrawFilledRectangle(stripe, x + 6, y + 1, Math.Max(4, width - 12), 2);
            ModernFontAtlas.DrawTextClipped(canvas, title, x + 10, y + 7, width - 20, ModernFontSize.Small, Muted, PanelBg);
            int valW = ModernFontAtlas.DrawUInt(canvas, value, percent ? "%" : "", x + 10, y + 23, ModernFontSize.Body, Text, PanelBg);
            int detailX = x + 16 + valW;
            if (x + width - detailX > 24)
                ModernFontAtlas.DrawTextClipped(canvas, detail, detailX, y + 25, x + width - detailX - 8, ModernFontSize.Small, Muted, PanelBg);
        }

        private void DrawSummaryText(Canvas canvas, int x, int width, string title, string value, string detail, Color stripe)
        {
            int y = Y + SummaryTop;
            UiPainter.RoundedPanel(canvas, x, y, width, SummaryHeight, UiMetrics.TileRadius, PanelBg, Border);
            canvas.DrawFilledRectangle(stripe, x + 6, y + 1, Math.Max(4, width - 12), 2);
            ModernFontAtlas.DrawTextClipped(canvas, title, x + 10, y + 7, width - 20, ModernFontSize.Small, Muted, PanelBg);
            int maxValW = Math.Max(48, Math.Min(92, width / 2));
            ModernFontAtlas.DrawTextClipped(canvas, value, x + 10, y + 23, maxValW, ModernFontSize.Body, Text, PanelBg);
            int detailX = x + 14 + maxValW;
            if (x + width - detailX > 24)
                ModernFontAtlas.DrawTextClipped(canvas, detail, detailX, y + 25, x + width - detailX - 8, ModernFontSize.Small, Muted, PanelBg);
        }

        private void RenderTable(Canvas canvas, int x, int width)
        {
            if (!HasPaintedProcessRows)
                return;
            int headerY = Y + TableHeaderTop;
            if (!CompactProcessLayout)
            {
                UiPainter.RoundedTop(canvas, x, headerY, width, TableHeaderHeight, UiMetrics.TileRadius, PanelAlt);
                canvas.DrawLine(Border, x, headerY + TableHeaderHeight - 1, x + width - 1, headerY + TableHeaderHeight - 1);
            }
            if (CompactProcessLayout)
            {
            }
            else if (width < 520)
            {
                ModernFontAtlas.DrawTextClipped(canvas, app.ActivePage == 2 ? "PID / NAME" : "NAME",
                    x + 12, headerY + 8, width - 24, ModernFontSize.Small, Muted, PanelAlt);
            }
            else
            {
                ModernFontAtlas.DrawTextClipped(canvas, app.ActivePage == 2 ? "PID" : "NAME", x + 12, headerY + 8, 72, ModernFontSize.Small, Muted, PanelAlt);
                ModernFontAtlas.DrawTextClipped(canvas, app.ActivePage == 2 ? "NAME" : "TYPE", x + 90, headerY + 8, 120, ModernFontSize.Small, Muted, PanelAlt);
                ModernFontAtlas.DrawTextClipped(canvas, "STATUS", x + Math.Max(370, width - 240), headerY + 8, 90, ModernFontSize.Small, Muted, PanelAlt);
                ModernFontAtlas.DrawTextClipped(canvas, "DETAIL", x + Math.Max(470, width - 120), headerY + 8, 110, ModernFontSize.Small, Muted, PanelAlt);
            }

            int listY = Y + ListTopForView;
            int listH = ListHeightForView;
            int rowW = TableRowWidthForView;
            canvas.DrawFilledRectangle(Chrome, x, listY, width, listH);
            canvas.DrawRectangle(Border, x, listY, width, listH);

            for (int rowIndex = 0; rowIndex < VisibleRows; rowIndex++)
            {
                int index = app.ScrollIndex + rowIndex;
                if (index >= app.Rows.Count) break;
                ModernTaskRow row = app.Rows[index];
                int y = listY + rowIndex * RowHeight;
                bool selected = index == app.SelectedIndex;
                Color rowBg = selected ? SelectedBg : ((rowIndex & 1) != 0 ? PanelBg : Chrome);
                canvas.DrawFilledRectangle(rowBg, x + 2, y + 1, rowW - 2, RowHeight - 2);
                if (selected)
                    canvas.DrawFilledRectangle(Accent, x + 2, y + 3, 3, RowHeight - 6);
                DrawRow(canvas, row, x, rowW, y, selected, rowBg);
            }

            UpdateScrollBar();
            scrollBar.Render(canvas);
        }

        private void DrawRow(Canvas canvas, ModernTaskRow row, int x, int width, int y, bool selected, Color rowBg)
        {
            if (width < 520)
            {
                int nameOffset;
                if (app.ActivePage == 2)
                {
                    if (row.KernelPid > 0)
                        ModernFontAtlas.DrawUInt(canvas, (ulong)row.KernelPid, "", x + 8, y + 10, ModernFontSize.Small, Muted, rowBg);
                    else
                        ModernFontAtlas.DrawText(canvas, "GUI", x + 8, y + 10, ModernFontSize.Small, Muted, rowBg);
                    nameOffset = 52;
                }
                else
                {
                    IconManager.DrawBadge(canvas, row.IsKernel ? IconType.Settings : IconType.File, x + 6, y + 7, 22, 5);
                    nameOffset = 34;
                }

                int textWidth = Math.Max(1, width - nameOffset - 6);
                ModernFontAtlas.DrawTextClipped(canvas, row.Name, x + nameOffset, y + 4, textWidth, ModernFontSize.Small, Text, rowBg);
                ModernFontAtlas.DrawTextClipped(canvas, row.State, x + nameOffset, y + 19, textWidth, ModernFontSize.Small,
                    row.State == "ACTIVE" ? Good : Muted, rowBg);
                return;
            }

            if (app.ActivePage == 2)
            {
                if (row.KernelPid > 0) ModernFontAtlas.DrawUInt(canvas, (ulong)row.KernelPid, "", x + 12, y + 10, ModernFontSize.Small, Muted, rowBg);
                else ModernFontAtlas.DrawText(canvas, "GUI", x + 12, y + 10, ModernFontSize.Small, Muted, rowBg);
                ModernFontAtlas.DrawTextClipped(canvas, row.Name, x + 90, y + 9, Math.Max(80, width - 380), ModernFontSize.Body, Text, rowBg);
            }
            else
            {
                IconManager.DrawBadge(canvas, row.IsKernel ? IconType.Settings : IconType.File, x + 10, y + 7, 22, 5);
                ModernFontAtlas.DrawTextClipped(canvas, row.Name, x + 40, y + 4, Math.Max(80, width - 410), ModernFontSize.Body, Text, rowBg);
                ModernFontAtlas.DrawTextClipped(canvas, row.IsKernel ? "Kernel" : "Application", x + 40, y + 20, 120, ModernFontSize.Small, Muted, rowBg);
            }
            int statusX = x + Math.Max(370, width - 240);
            int detailX = x + Math.Max(470, width - 120);
            Color stColor = row.State == "ACTIVE" || row.State == "RUNNING" ? Good : Muted;
            UiComponents.DrawStatusBadge(canvas, statusX, y + 7, 92, 22, row.State ?? "IDLE", stColor);
            bool isProtected = row.Detail != null && row.Detail.IndexOf("PROTECTED", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isProtected)
            {
                UiComponents.DrawStatusBadge(canvas, detailX, y + 7, Math.Min(114, Math.Max(68, width - (detailX - x) - 6)), 22,
                    "PROTECTED", SystemTheme.Warning);
            }
            else
            {
                ModernFontAtlas.DrawTextClipped(canvas, row.Detail, detailX, y + 10, Math.Max(30, width - (detailX - x) - 6),
                    ModernFontSize.Small, Muted, rowBg);
            }
        }

        private void RenderPerformance(Canvas canvas)
        {
            // At very short resolutions the selectors would overlap the footer.
            if (Width < SidebarWidth + 96 || Height < 134)
                return;
            if (CompactPerformanceLayout)
            {
                int left = X + SidebarWidth + 8;
                int available = Math.Max(1, Width - SidebarWidth - 16);
                int buttonWidth = Math.Max(1, (available - 8) / 3);
                int top = Y + 64;
                DrawCompactResource(canvas, left, top, buttonWidth, 0, "CPU", (ulong)app.CpuUsagePercent, "%");
                DrawCompactResource(canvas, left + buttonWidth + 4, top, buttonWidth, 1, "MEMORY", app.MemoryUsageText);
                DrawCompactResource(canvas, left + (buttonWidth + 4) * 2, top, buttonWidth, 2, "SYSTEM", (ulong)Math.Max(0, app.SchedulerThreadCount), " thr");

                int bodyY = Y + 116;
                int bodyH = Height - 116 - FooterHeight - 10;
                if (bodyH >= 150)
                {
                    int graphH = Math.Min(130, Math.Max(84, bodyH - 110));
                    if (app.PerformanceResource == 0)
                    {
                        ModernFontAtlas.DrawTextClipped(canvas, app.CpuInfo.Brand, left, bodyY, available, ModernFontSize.Body, Text, Chrome);
                        DrawGraph(canvas, left, bodyY + 20, available, graphH, app.CpuHistoryCount, GraphCpu, SystemTheme.ChartCpu, true);
                        int sy = bodyY + 28 + graphH;
                        DrawKey(canvas, left, sy, available / 2, "CORES / LOGICAL", (ulong)Math.Max(1, app.CpuInfo.LogicalProcessors), null);
                        DrawKey(canvas, left + available / 2, sy, available / 2, "ONLINE CPU", app.OnlineCpuCount, null);
                        DrawKeyText(canvas, left, sy + 20, available / 2, "SCHEDULER", app.SchedulerName);
                        DrawKey(canvas, left + available / 2, sy + 20, available / 2, "THREADS", (ulong)Math.Max(0, app.SchedulerThreadCount), null);
                        DrawKeyText(canvas, left, sy + 40, available, "BASE / MAX", app.BaseMaxSpeedText);
                    }
                    else if (app.PerformanceResource == 1)
                    {
                        ModernFontAtlas.DrawTextClipped(canvas, "Memory - Physical RAM & Cosmos Allocator", left, bodyY, available, ModernFontSize.Body, Text, Chrome);
                        DrawGraph(canvas, left, bodyY + 20, available, graphH, app.MemoryHistoryCount, GraphMemory, SystemTheme.ChartMemory, true);
                        int sy = bodyY + 28 + graphH;
                        DrawKeyText(canvas, left, sy, available, "INSTALLED / USABLE", app.HardwareRamText);
                        DrawKeyText(canvas, left, sy + 20, available, "HEAP USED", app.MemoryDetailText);
                        DrawKeyText(canvas, left, sy + 40, available, "GC HEAP / COMMITTED", app.GcHeapText);
                        DrawKeyText(canvas, left, sy + 60, available, "PRESSURE", app.Telemetry.MemoryPressureText);
                    }
                    else
                    {
                        ModernFontAtlas.DrawTextClipped(canvas, "System, Storage, Network & GPU", left, bodyY, available, ModernFontSize.Body, Text, Chrome);
                        DrawKeyText(canvas, left, bodyY + 24, available, "OS BUILD", KernelBuildInfo.GetBuildBadge());
                        DrawKeyText(canvas, left, bodyY + 46, available, "BOOT SLOT", app.Telemetry.ActiveSlotText);
                        DrawKeyText(canvas, left, bodyY + 68, available, "NETWORK", app.Telemetry.NetOverviewText);
                        DrawKeyText(canvas, left, bodyY + 90, available, "DISPLAY / GPU", app.Telemetry.GpuOverviewText);
                        DrawKey(canvas, left, bodyY + 112, available, "THREADS", (ulong)Math.Max(0, app.SchedulerThreadCount), null);
                    }
                }
                else if (Height >= 180)
                {
                    if (app.PerformanceResource == 0)
                        ModernFontAtlas.DrawUInt(canvas, (ulong)app.CpuUsagePercent, "% CPU", left, Y + 118, ModernFontSize.Body, Text, Chrome);
                    else if (app.PerformanceResource == 1)
                    {
                        ModernFontAtlas.DrawText(canvas, "RAM", left, Y + 118, ModernFontSize.Body, Muted, Chrome);
                        ModernFontAtlas.DrawTextClipped(canvas, app.MemoryUsageText, left + 36, Y + 118, Math.Max(1, available - 36), ModernFontSize.Body, Text, Chrome);
                    }
                    else
                        ModernFontAtlas.DrawUInt(canvas, (ulong)Math.Max(0, app.SchedulerThreadCount), " threads", left, Y + 118, ModernFontSize.Body, Text, Chrome);
                }
                return;
            }

            int resourceX = X + SidebarWidth + 10;
            int resourceY = Y + 64;
            DrawResource(canvas, resourceX, resourceY, 0, "CPU", (ulong)app.CpuUsagePercent, "%");
            DrawResourceText(canvas, resourceX, resourceY + 82, 1, "MEMORY", app.MemoryDetailText);
            DrawResource(canvas, resourceX, resourceY + 164, 2, "SYSTEM", (ulong)Math.Max(0, app.SchedulerThreadCount), " thr");
            if (Height >= 520)
            {
                string shortSlot = app.Telemetry.ActiveSlotText != null && app.Telemetry.ActiveSlotText.IndexOf("Slot B", StringComparison.OrdinalIgnoreCase) >= 0
                    ? "Slot B Active" : "Slot A Active";
                string shortNet = app.NetworkReady ? "Online (IPv4)" : "Offline";
                DrawResourceText(canvas, resourceX, resourceY + 246, 3, "STORAGE", shortSlot);
                DrawResourceText(canvas, resourceX, resourceY + 328, 4, "NETWORK", shortNet);
                DrawResourceText(canvas, resourceX, resourceY + 410, 5, "GPU / DISPLAY", app.Telemetry.GpuResolutionText);
            }

            int x = resourceX + 170;
            int y = resourceY;
            int width = Math.Max(360, Width - (x - X) - 10);
            if (app.PerformanceResource == 0) RenderCpu(canvas, x, y, width);
            else if (app.PerformanceResource == 1) RenderMemory(canvas, x, y, width);
            else if (app.PerformanceResource == 3) RenderStorage(canvas, x, y, width);
            else if (app.PerformanceResource == 4) RenderNetwork(canvas, x, y, width);
            else if (app.PerformanceResource == 5) RenderGpu(canvas, x, y, width);
            else RenderSystem(canvas, x, y, width);
        }

        private void DrawCompactResource(Canvas canvas, int x, int y, int width,
            int resource, string title, string value)
        {
            bool active = app.PerformanceResource == resource;
            Color bg = active ? SelectedBg : PanelBg;
            UiPainter.RoundedPanel(canvas, x, y, width, 44, UiMetrics.TileRadius, bg, active ? SystemTheme.AccentBorder : Border);
            if (active) canvas.DrawFilledRectangle(Accent, x + 6, y + 1, Math.Max(4, width - 12), 2);
            ModernFontAtlas.DrawTextClipped(canvas, title, x + 8, y + 6, Math.Max(1, width - 16), ModernFontSize.Small, active ? Accent : Muted, bg);
            ModernFontAtlas.DrawTextClipped(canvas, value, x + 8, y + 22, Math.Max(1, width - 16), ModernFontSize.Small, Text, bg);
        }

        private void DrawCompactResource(Canvas canvas, int x, int y, int width,
            int resource, string title, ulong value, string suffix)
        {
            bool active = app.PerformanceResource == resource;
            Color bg = active ? SelectedBg : PanelBg;
            UiPainter.RoundedPanel(canvas, x, y, width, 44, UiMetrics.TileRadius, bg, active ? SystemTheme.AccentBorder : Border);
            if (active) canvas.DrawFilledRectangle(Accent, x + 6, y + 1, Math.Max(4, width - 12), 2);
            ModernFontAtlas.DrawTextClipped(canvas, title, x + 8, y + 6, Math.Max(1, width - 16), ModernFontSize.Small, active ? Accent : Muted, bg);
            ModernFontAtlas.DrawUInt(canvas, value, suffix ?? "", x + 8, y + 22, ModernFontSize.Small, Text, bg);
        }

        private Color GetResourceColor(int resource)
        {
            switch (resource)
            {
                case 0: return SystemTheme.ChartCpu;
                case 1: return SystemTheme.ChartMemory;
                case 3: return SystemTheme.ChartStorage;
                case 4: return SystemTheme.ChartNetwork;
                case 5: return SystemTheme.ChartGpu;
                default: return Accent;
            }
        }

        private void DrawResource(Canvas canvas, int x, int y, int resource, string title, ulong value, string suffix)
        {
            bool active = app.PerformanceResource == resource;
            Color resColor = GetResourceColor(resource);
            Color bg = active ? SelectedBg : PanelBg;
            UiPainter.RoundedPanel(canvas, x, y, 154, 72, UiMetrics.TileRadius, bg, active ? resColor : Border);
            UiPainter.RoundedFill(canvas, x + 3, y + 10, 3, 52, 1, active ? resColor : Border);
            ModernFontAtlas.DrawTextClipped(canvas, title, x + 13, y + 8, 86, ModernFontSize.Small, active ? resColor : Muted, bg);
            ModernFontAtlas.DrawUInt(canvas, value, suffix ?? "", x + 13, y + 25, ModernFontSize.Body, Text, bg);
            if (resource == 0)
                DrawGraph(canvas, x + 12, y + 46, 130, 20, app.CpuHistoryCount, GraphCpu, resColor, false);
            else
                UiComponents.DrawProgressBar(canvas, x + 13, y + 54, 128, 6, Math.Min(100, (int)value * 10), 100, resColor);
        }

        private void DrawResourceText(Canvas canvas, int x, int y, int resource, string title, string value)
        {
            bool active = app.PerformanceResource == resource;
            Color resColor = GetResourceColor(resource);
            Color bg = active ? SelectedBg : PanelBg;
            UiPainter.RoundedPanel(canvas, x, y, 154, 72, UiMetrics.TileRadius, bg, active ? resColor : Border);
            UiPainter.RoundedFill(canvas, x + 3, y + 10, 3, 52, 1, active ? resColor : Border);
            ModernFontAtlas.DrawTextClipped(canvas, title, x + 13, y + 8, 128, ModernFontSize.Small, active ? resColor : Muted, bg);
            ModernFontAtlas.DrawTextClipped(canvas, value, x + 13, y + 26, 128, ModernFontSize.Small, Text, bg);
            if (resource == 1)
                DrawGraph(canvas, x + 12, y + 46, 130, 20, app.MemoryHistoryCount, GraphMemory, resColor, false);
            else
            {
                Color dotCol = resource == 4 ? (app.NetworkReady ? Good : Muted) : resColor;
                UiPainter.RoundedFill(canvas, x + 13, y + 52, 6, 6, 3, dotCol);
                ModernFontAtlas.DrawTextClipped(canvas,
                    resource == 3 ? "FAT32 / A-B" : (resource == 4 ? (app.NetworkReady ? "Link Up" : "No Link") : "SW Pipeline"),
                    x + 24, y + 48, 118, ModernFontSize.Small, Muted, bg);
            }
        }

        private void RenderCpu(Canvas canvas, int x, int y, int width)
        {
            UiTypography.Subheading(canvas, "CPU", x, y, 52, Text, Chrome);
            ModernFontAtlas.DrawTextClipped(canvas, app.CpuInfo.Brand, x + 48, y + 3, Math.Max(80, width - 190), ModernFontSize.Body, SystemTheme.SecondaryText, Chrome);
            UiComponents.DrawStatusBadge(canvas, x + width - 134, y, 134, 24, "SMP: OFF (1 CPU)", SystemTheme.ChartCpu);

            DrawMode(canvas, x, y + 26, 102, 0, "Total Usage");
            DrawMode(canvas, x + 108, y + 26, 124, 1, "Logical CPUs");

            if (app.CpuGraphMode == TaskManagerModernApp.CpuGraphLogical)
                RenderLogicalCpu(canvas, x, y + 60, width);
            else
                RenderTotalCpu(canvas, x, y + 60, width);
        }

        private void DrawMode(Canvas canvas, int x, int y, int width, int mode, string text)
        {
            UiControls.DrawTabPill(canvas, x, y, width, 26, text, app.CpuGraphMode == mode, false);
        }

        private const int GraphCpu = -1;
        private const int GraphMemory = -2;

        private void RenderTotalCpu(Canvas canvas, int x, int y, int width)
        {
            int graphH = Math.Max(136, Height - 420);
            DrawGraph(canvas, x, y + 6, width, graphH, app.CpuHistoryCount, GraphCpu, SystemTheme.ChartCpu, true);

            // Utilization hero bar strip below chart
            int heroY = y + graphH + 14;
            UiPainter.RoundedPanel(canvas, x, heroY, width, 46, UiMetrics.TileRadius, PanelBg, Border);
            DrawPercent(canvas, app.CpuUsagePercent, x + 14, heroY + 12);
            int barX = x + 178;
            int barW = Math.Max(60, width - 310);
            if (barW >= 60)
                UiComponents.DrawProgressBar(canvas, barX, heroY + 18, barW, 10, app.CpuUsagePercent, 100, SystemTheme.ChartCpu);
            UiComponents.DrawStatusBadge(canvas, x + width - 118, heroY + 11, 106, 24,
                app.SchedulerName ?? "Stride", Good);

            // Two structured hardware/scheduler dashboard cards
            int cardsY = heroY + 54;
            int cardsH = Math.Max(120, (Y + Height - FooterHeight - 8) - cardsY);
            int gap = 10;
            int cardW = (width - gap) / 2;

            UiComponents.DrawDashboardCard(canvas, x, cardsY, cardW, cardsH, "PROCESSOR TOPOLOGY (DETECTED vs ONLINE)", SystemTheme.ChartCpu);
            DrawKeyInCard(canvas, x + 12, cardsY + 34, cardW - 24, "Detected Cores", (ulong)Math.Max(1, app.CpuInfo.PhysicalCores), " phys");
            DrawKeyInCard(canvas, x + 12, cardsY + 54, cardW - 24, "Logical CPUs", (ulong)Math.Max(1, app.CpuInfo.LogicalProcessors), " log");
            string onlineSuffix = app.OnlineCpuCount > 1
                ? (app.CpuInfo.SmtSupported ? " (SMP+SMT)" : " (SMP)")
                : " (Single-core)";
            DrawKeyInCard(canvas, x + 12, cardsY + 74, cardW - 24, "Active Online", app.OnlineCpuCount, onlineSuffix);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 94, cardW - 24, "Base / Max", app.BaseMaxSpeedText);
            if (cardsH >= 134)
                DrawKeyTextInCard(canvas, x + 12, cardsY + 114, cardW - 24, "Platform", "x86_64 Cosmos Native");

            int rx = x + cardW + gap;
            UiComponents.DrawDashboardCard(canvas, rx, cardsY, cardW, cardsH, "SCHEDULER, CACHE & EXECUTION", Accent);
            DrawKeyInCard(canvas, rx + 12, cardsY + 34, cardW - 24, "Sched Threads", (ulong)Math.Max(0, app.SchedulerThreadCount), null);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 54, cardW - 24, "Vendor", app.CpuInfo.Vendor);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 74, cardW - 24, "Topology C/L/T", app.TopologyText);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 94, cardW - 24, "Cache L1/L2/L3", app.CacheText);
            if (cardsH >= 134)
                DrawKeyTextInCard(canvas, rx + 12, cardsY + 114, cardW - 24, "Environment", app.CpuInfo.HypervisorPresent ? "Virtual (QEMU/VM)" : "Bare-Metal");
        }

        private void RenderLogicalCpu(Canvas canvas, int x, int y, int width)
        {
            int total = app.LogicalDisplayCount;
            int start = app.LogicalPageStart;
            int count = Math.Min(app.LogicalPerPageCount, Math.Max(0, total - start));
            ModernFontAtlas.DrawTextClipped(canvas, app.LogicalHeaderText,
                x, y, Math.Max(120, width - 120), ModernFontSize.Small, Muted, Chrome);
            if (app.LogicalPageCount > 1)
            {
                int right = x + width;
                SmallTextRenderer.DrawUInt(canvas, (ulong)(app.LogicalPageIndex + 1), right - 108, y + 2, Text);
                SmallTextRenderer.Draw(canvas, "/", right - 92, y + 2, Muted);
                SmallTextRenderer.DrawUInt(canvas, (ulong)app.LogicalPageCount, right - 80, y + 2, Muted);
                DrawArrow(canvas, right - 60, y - 8, "<");
                DrawArrow(canvas, right - 28, y - 8, ">");
            }

            int gridY = y + 22;
            int availableH = Math.Max(220, Height - (gridY - Y) - FooterHeight - 18);
            int columns = count <= 4 ? 2 : count <= 9 ? 3 : 4;
            int rows = Math.Max(1, (count + columns - 1) / columns);
            int gap = 8;
            int cellW = Math.Max(110, (width - gap * (columns - 1)) / columns);
            int cellH = Math.Max(72, (availableH - gap * (rows - 1)) / rows);
            for (int i = 0; i < count; i++)
            {
                int cpu = start + i;
                int cx = x + (i % columns) * (cellW + gap);
                int cy = gridY + (i / columns) * (cellH + gap);
                DrawLogicalCard(canvas, cpu, cx, cy, cellW, cellH);
            }
        }

        private void DrawArrow(Canvas canvas, int x, int y, string text)
        {
            Color bg = SystemTheme.ButtonBackground;
            UiPainter.RoundedPanel(canvas, x, y, 26, 26, UiMetrics.TileRadius, bg, Border);
            ModernFontAtlas.DrawTextCentered(canvas, text, x, y + 5, 26, ModernFontSize.Small, Text, bg);
        }

        private void DrawLogicalCard(Canvas canvas, int cpu, int x, int y, int width, int height)
        {
            bool online = (uint)cpu < app.OnlineCpuCount;
            int usage = online ? app.GetLogicalUsage(cpu) : 0;
            Color accentCol = online ? SystemTheme.ChartCpu : Muted;
            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius, PanelBg, online ? SystemTheme.AccentBorder : Border);
            canvas.DrawFilledRectangle(accentCol, x + 8, y + 1, Math.Max(4, width - 16), 2);
            ModernFontAtlas.DrawText(canvas, "CPU", x + 9, y + 8, ModernFontSize.Small, online ? Text : Muted, PanelBg);
            ModernFontAtlas.DrawUInt(canvas, (ulong)cpu, "", x + 36, y + 8, ModernFontSize.Small, online ? Text : Muted, PanelBg);
            if (online)
                ModernFontAtlas.DrawUInt(canvas, (ulong)usage, "%", x + width - 42, y + 8, ModernFontSize.Small, accentCol, PanelBg);
            else
                ModernFontAtlas.DrawText(canvas, "STANDBY", x + width - 64, y + 8, ModernFontSize.Small, Muted, PanelBg);
            DrawGraph(canvas, x + 6, y + 26, width - 12, Math.Max(34, height - 33), app.GetLogicalHistoryCount(cpu), cpu, accentCol, false);
        }

        private void RenderMemory(Canvas canvas, int x, int y, int width)
        {
            UiTypography.Subheading(canvas, "Memory", x, y, 86, Text, Chrome);
            ModernFontAtlas.DrawTextClipped(canvas, "Physical RAM vs Cosmos PageAllocator & OrionGC",
                x + 88, y + 3, Math.Max(80, width - 220), ModernFontSize.Small, Muted, Chrome);
            UiComponents.DrawStatusBadge(canvas, x + width - 122, y, 122, 24,
                app.MemoryPressureBadgeText, Good);

            int graphH = Math.Max(110, Height - 448);
            DrawGraph(canvas, x, y + 30, width, graphH, app.MemoryHistoryCount, GraphMemory, SystemTheme.ChartMemory, true);

            // Visual Heap Usage Bar Card
            int barY = y + 30 + graphH + 10;
            UiPainter.RoundedPanel(canvas, x, barY, width, 40, UiMetrics.TileRadius, PanelBg, Border);
            ModernFontAtlas.DrawTextClipped(canvas, app.HeapPoolUsedLabelText,
                x + 12, barY + 5, width / 2 - 12, ModernFontSize.Small, Text, PanelBg);
            ModernFontAtlas.DrawTextRight(canvas, app.FreeMemoryLabelText,
                x + width - 12, barY + 5, width / 2 - 12, ModernFontSize.Small, Good, PanelBg);
            int usedPct = 0;
            if (app.MemoryHistoryCount > 0)
                usedPct = app.GetMemoryHistory(app.MemoryHistoryCount - 1);
            UiComponents.DrawProgressBar(canvas, x + 12, barY + 24, width - 24, 8, usedPct, 100, SystemTheme.ChartMemory);

            // Two explicitly separated Memory Cards (Physical/PageAllocator vs Managed GC)
            int cardsY = barY + 48;
            int cardsH = Math.Max(140, (Y + Height - FooterHeight - 8) - cardsY);
            int gap = 10;
            int cardW = (width - gap) / 2;

            UiComponents.DrawDashboardCard(canvas, x, cardsY, cardW, cardsH, "PHYSICAL RAM & PAGE ALLOCATOR", SystemTheme.ChartMemory);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 32, cardW - 24, "Installed RAM", app.InstalledRamText);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 51, cardW - 24, "Detected RAM", app.UsableRamText);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 70, cardW - 24, "Heap Pool", app.HeapPoolText);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 89, cardW - 24, "Memory Pages", app.MemoryPagesText);
            int leftValX = DrawKeyLabelInCard(canvas, x + 12, cardsY + 108, cardW - 24, "GC/RAT/SYS");
            SmallTextRenderer.DrawPageBreakdown(canvas, app.RawGcHeapPages, app.RawRatHeapPages, app.RawSysPages, leftValX, cardsY + 111, Text);
            if (cardsH >= 146)
            {
                DrawKeyLabelInCard(canvas, x + 12, cardsY + 127, cardW - 24, "GFX Buffers");
                SmallTextRenderer.DrawByteSizeSmart(canvas, app.RawGfxBufferBytes, leftValX, cardsY + 130, Text);
            }
            if (cardsH >= 165)
            {
                DrawKeyLabelInCard(canvas, x + 12, cardsY + 146, cardW - 24, "Page Delta");
                SmallTextRenderer.DrawMemoryDeltaPages(canvas, app.RawDeltaPages, PageAllocator.PageSize, leftValX, cardsY + 149, Text);
            }

            int rx = x + cardW + gap;
            UiComponents.DrawDashboardCard(canvas, rx, cardsY, cardW, cardsH, "MANAGED HEAP & ORIONGC", Accent);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 32, cardW - 24, "Heap Used", app.MemoryDetailText);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 51, cardW - 24, "GC Heap Size", app.GcHeapText);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 70, cardW - 24, "GC Committed", app.GcCommittedText);
            int rightValX = DrawKeyLabelInCard(canvas, rx + 12, cardsY + 89, cardW - 24, "Fragmentation");
            SmallTextRenderer.DrawMiBOrNa(canvas, app.RawGcFragmentedBytes, app.RawGcEnabled, rightValX, cardsY + 92, Text);
            DrawKeyLabelInCard(canvas, rx + 12, cardsY + 108, cardW - 24, "GC Collects");
            SmallTextRenderer.DrawGcCollections(canvas, app.RawGcCollectionIndex, app.RawGcObjectsFreed, app.RawGcEnabled, rightValX, cardsY + 111, Text);
            // MemoryOptimizer counters. "GC Candidate" is unrooted cache memory,
            // NOT physical RAM already reclaimed by OrionGC.
            if (cardsH >= 146)
                DrawKeyInCard(canvas, rx + 12, cardsY + 127, cardW - 24, "Cache Sweeps", app.OptimizerSweeps, null);
            if (cardsH >= 165)
                DrawKeyInCard(canvas, rx + 12, cardsY + 146, cardW - 24, "GC Candidate KiB", app.OptimizerCandidateKiB, " KiB");
            if (cardsH >= 184)
                DrawKeyInCard(canvas, rx + 12, cardsY + 165, cardW - 24, "MemOpt Samples", app.OptimizerSamples, null);
            if (cardsH >= 203)
                DrawKeyInCard(canvas, rx + 12, cardsY + 184, cardW - 24, "MemOpt Requests", app.OptimizerRequests, null);
            if (cardsH >= 222)
                DrawKeyInCard(canvas, rx + 12, cardsY + 203, cardW - 24, "Detached Buffers", app.OptimizerDetachedBuffers, null);
        }

        private void RenderSystem(Canvas canvas, int x, int y, int width)
        {
            UiTypography.Subheading(canvas, "System & Scheduler", x, y, width - 140, Text, Chrome);
            UiComponents.DrawStatusBadge(canvas, x + width - 128, y, 128, 24,
                app.SchedulerBadgeText, Good);

            int cardY = y + 32;
            int gap = 8;
            int cardW = Math.Max(100, (width - gap * 3) / 4);
            UiComponents.DrawMetricCardNum(canvas, x, cardY, cardW, 68, "DETECTED CORES", (ulong)Math.Max(1, app.CpuInfo.PhysicalCores), "", "Physical CPU", SystemTheme.ChartCpu);
            string onlineSmpLabel = app.OnlineCpuCount > 1
                ? (app.CpuInfo.SmtSupported ? "SMP+SMT active" : "SMP active")
                : "Single-core";
            UiComponents.DrawMetricCardNum(canvas, x + cardW + gap, cardY, cardW, 68, "ONLINE CPU", app.OnlineCpuCount, "", onlineSmpLabel, Accent);
            UiComponents.DrawMetricCardNum(canvas, x + (cardW + gap) * 2, cardY, cardW, 68, "SCHED THREADS", (ulong)Math.Max(0, app.SchedulerThreadCount), "", "Kernel + GUI", SystemTheme.ChartStorage);
            UiComponents.DrawMetricCardNum(canvas, x + (cardW + gap) * 3, cardY, cardW, 68, "TOTAL CPU", (ulong)app.CpuUsagePercent, "%", "Live load", SystemTheme.ChartCpu, app.CpuUsagePercent);

            int panelY = cardY + 78;
            int panelH = Math.Max(150, (Y + Height - FooterHeight - 8) - panelY);
            int halfW = (width - 10) / 2;

            UiComponents.DrawDashboardCard(canvas, x, panelY, halfW, panelH, "KERNEL & RUNTIME", Accent);
            DrawKeyClockInCard(canvas, x + 12, panelY + 34, halfW - 24, "System Clock", app.ClockHour, app.ClockMinute, app.ClockSecondInt);
            DrawKeyTextInCard(canvas, x + 12, panelY + 54, halfW - 24, "Date", app.DateText);
            DrawKeyInCard(canvas, x + 12, panelY + 74, halfW - 24, "Uptime", app.UptimeSeconds, " sec");
            DrawKeyInCard(canvas, x + 12, panelY + 94, halfW - 24, "Sched Tick", app.SchedulerTickUs, " us");
            DrawKeyTextInCard(canvas, x + 12, panelY + 114, halfW - 24, "Hardware RAM", app.HardwareRamText);
            if (panelH >= 156)
                DrawKeyTextInCard(canvas, x + 12, panelY + 134, halfW - 24, "OS Build", KernelBuildInfo.GetBuildBadge());

            int rx = x + halfW + 10;
            UiComponents.DrawDashboardCard(canvas, rx, panelY, halfW, panelH, "THREAD & SUBSYSTEM STATES", Good);
            DrawKeyInCard(canvas, rx + 12, panelY + 34, halfW - 24, "Running", (ulong)Math.Max(0, app.RunningThreadCount), " threads");
            DrawKeyInCard(canvas, rx + 12, panelY + 54, halfW - 24, "Ready", (ulong)Math.Max(0, app.ReadyThreadCount), " threads");
            DrawKeyInCard(canvas, rx + 12, panelY + 74, halfW - 24, "Blocked", (ulong)Math.Max(0, app.BlockedThreadCount), " threads");
            DrawKeyInCard(canvas, rx + 12, panelY + 94, halfW - 24, "Sleeping", (ulong)Math.Max(0, app.SleepingThreadCount), " threads");
            DrawKeyInCard(canvas, rx + 12, panelY + 114, halfW - 24, "GUI / Kernel", (ulong)Math.Max(0, app.GuiAppCount), " GUI");
            if (panelH >= 156)
                DrawKeyTextInCard(canvas, rx + 12, panelY + 134, halfW - 24, "Network", app.NetworkReady ? "Connected (Ready)" : "Offline");
        }

        private void RenderStorage(Canvas canvas, int x, int y, int width)
        {
            UiTypography.Subheading(canvas, "Storage", x, y, 100, Text, Chrome);
            ModernFontAtlas.DrawTextClipped(canvas, "Block Devices, Partitions & A/B Boot Slots", x + 94, y + 3, Math.Max(80, width - 230), ModernFontSize.Small, Muted, Chrome);
            UiComponents.DrawStatusBadge(canvas, x + width - 128, y, 128, 24, app.DisksBadgeText, SystemTheme.ChartStorage);

            int cardsY = y + 32;
            int gap = 8;
            int cardW = (width - gap * 2) / 3;
            UiComponents.DrawMetricCard(canvas, x, cardsY, cardW, 64, "ACTIVE BOOT SLOT", app.Telemetry.ActiveSlotText, "Verified A/B", Good);
            UiComponents.DrawMetricCard(canvas, x + cardW + gap, cardsY, cardW, 64, "BOOTGUARD", app.Telemetry.BootGuardText, app.Telemetry.FallbackSlotText, Accent);
            UiComponents.DrawMetricCard(canvas, x + (cardW + gap) * 2, cardsY, cardW, 64, "I/O COUNTERS", "N/A", "No block HW counter", Muted);

            int tableY = cardsY + 74;
            int tableH = Math.Max(110, (Y + Height - FooterHeight - 8) - tableY);
            UiComponents.DrawTableFrame(canvas, x, tableY, width, tableH, 26);
            ModernFontAtlas.DrawText(canvas, "DISK / PART", x + 10, tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawText(canvas, "CONTROLLER", x + 112, tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawText(canvas, "FILESYSTEM / LABEL", x + 224, tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawText(canvas, "MOUNT", x + Math.Max(350, width - 150), tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawText(canvas, "SIZE", x + Math.Max(420, width - 74), tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);

            int rowY = tableY + 30;
            int maxRows = Math.Min(app.Telemetry.StorageRowCount, Math.Max(1, (tableH - 34) / 26));
            for (int i = 0; i < maxRows; i++)
            {
                TaskManagerStorageRow sr = app.Telemetry.StorageRows[i];
                Color rbg = UiComponents.DrawTableRowSurface(canvas, x, rowY, width, 25, i, false, false);
                ModernFontAtlas.DrawTextClipped(canvas, sr.DiskId, x + 10, rowY + 5, 96, ModernFontSize.Small, Text, rbg);
                ModernFontAtlas.DrawTextClipped(canvas, sr.Controller, x + 112, rowY + 5, 106, ModernFontSize.Small, Muted, rbg);
                ModernFontAtlas.DrawTextClipped(canvas, sr.Filesystem, x + 224, rowY + 5, 126, ModernFontSize.Small, Text, rbg);
                ModernFontAtlas.DrawTextClipped(canvas, sr.MountPoint, x + Math.Max(350, width - 150), rowY + 5, 68, ModernFontSize.Small, Good, rbg);
                ModernFontAtlas.DrawTextClipped(canvas, sr.SizeText, x + Math.Max(420, width - 74), rowY + 5, 68, ModernFontSize.Small, Text, rbg);
                rowY += 26;
            }
        }

        private void RenderNetwork(Canvas canvas, int x, int y, int width)
        {
            UiTypography.Subheading(canvas, "Network", x, y, 100, Text, Chrome);
            ModernFontAtlas.DrawTextClipped(canvas, "Ethernet, USB Tethering & Real Socket Counters", x + 98, y + 3, Math.Max(80, width - 240), ModernFontSize.Small, Muted, Chrome);
            UiComponents.DrawStatusBadge(canvas, x + width - 126, y, 126, 24,
                app.NetworkReady ? "CONNECTED" : "OFFLINE", app.NetworkReady ? Good : SystemTheme.Error);

            // Hero Adapter Card
            int heroY = y + 32;
            UiComponents.DrawAppBanner(canvas, x, heroY, width, 58, IconType.Network,
                app.Telemetry.NetAdapterText ?? "No Active Adapter",
                app.NetworkSubtitleText,
                SystemTheme.ChartNetwork);

            // Two structured IPv4 & Traffic cards
            int cardsY = heroY + 68;
            int cardsH = Math.Max(148, (Y + Height - FooterHeight - 8) - cardsY);
            int gap = 10;
            int cardW = (width - gap) / 2;

            UiComponents.DrawDashboardCard(canvas, x, cardsY, cardW, cardsH, "IPv4 ADDRESSING & ROUTING", SystemTheme.ChartNetwork);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 34, cardW - 24, "IPv4 Address", app.Telemetry.NetIpv4Text);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 56, cardW - 24, "Subnet Mask", app.Telemetry.NetMaskText);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 78, cardW - 24, "Gateway", app.Telemetry.NetGatewayText);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 100, cardW - 24, "DNS Server", app.Telemetry.NetDnsText);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 122, cardW - 24, "DHCP Lease", app.Telemetry.NetDhcpText);

            int rx = x + cardW + gap;
            UiComponents.DrawDashboardCard(canvas, rx, cardsY, cardW, cardsH, "TRAFFIC & HARDWARE INTERFACES", Accent);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 34, cardW - 24, "RX / TX", app.Telemetry.NetTrafficText);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 60, cardW - 24, "Wi-Fi", app.Telemetry.NetWifiText);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 86, cardW - 24, "USB Tether", app.Telemetry.NetUsbTetherText);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 112, cardW - 24, "Link State", app.Telemetry.NetStateText);
        }

        private void RenderGpu(Canvas canvas, int x, int y, int width)
        {
            UiTypography.Subheading(canvas, "GPU & Display", x, y, 150, Text, Chrome);
            ModernFontAtlas.DrawTextClipped(canvas, "Framebuffer Pipeline & Display Telemetry", x + 148, y + 3, Math.Max(80, width - 310), ModernFontSize.Small, Muted, Chrome);
            UiComponents.DrawStatusBadge(canvas, x + width - 148, y, 148, 24, "SW RENDERER", SystemTheme.ChartGpu);

            // Hero GPU Pipeline Banner + Honest Hardware Utilization Notice
            int heroY = y + 32;
            UiComponents.DrawAppBanner(canvas, x, heroY, width, 58, IconType.ImageViewer,
                app.Telemetry.GpuControllerText ?? "VGA / GOP Display Controller",
                "GPU Utilization: N/A - Hardware telemetry unavailable",
                SystemTheme.ChartGpu);

            int kpiY = heroY + 66;
            int gap = 8;
            int kpiW = (width - gap * 2) / 3;
            UiComponents.DrawMetricCard(canvas, x, kpiY, kpiW, 62, "RESOLUTION", app.Telemetry.GpuResolutionText, "32-bit Linear GOP", SystemTheme.ChartGpu);
            UiComponents.DrawMetricCardNum(canvas, x + kpiW + gap, kpiY, kpiW, 62, "DESKTOP FPS", (ulong)Math.Max(0, app.Telemetry.GpuFps), " FPS", app.Telemetry.GpuFrameTimeText, Accent);
            UiComponents.DrawMetricCard(canvas, x + (kpiW + gap) * 2, kpiY, kpiW, 62, "GPU UTILIZATION", "N/A", "No HW telemetry", Muted);

            int cardsY = kpiY + 70;
            int cardsH = Math.Max(120, (Y + Height - FooterHeight - 8) - cardsY);
            int halfW = (width - 10) / 2;

            UiComponents.DrawDashboardCard(canvas, x, cardsY, halfW, cardsH, "DISPLAY & FRAMEBUFFER", SystemTheme.ChartGpu);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 34, halfW - 24, "Active Driver", app.Telemetry.GpuDriverText);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 56, halfW - 24, "Pipeline", app.Telemetry.GpuRenderModeText);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 78, halfW - 24, "Framebuffer", app.Telemetry.GpuFramebufferBytesText);
            DrawKeyTextInCard(canvas, x + 12, cardsY + 100, halfW - 24, "Dedicated VRAM", app.Telemetry.GpuVramText);

            int rx = x + halfW + 10;
            UiComponents.DrawDashboardCard(canvas, rx, cardsY, halfW, cardsH, "HARDWARE TELEMETRY STATUS", Accent);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 34, halfW - 24, "GPU Load", "N/A (No HW telemetry)");
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 56, halfW - 24, "3D Engine", app.Telemetry.Gpu3DCapabilityText);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 78, halfW - 24, "Frame Time", app.Telemetry.GpuFrameTimeText);
            DrawKeyTextInCard(canvas, rx + 12, cardsY + 100, halfW - 24, "Damage Mode", "CursorDamageRenderer");
        }

        private void RenderOverviewPage(Canvas canvas)
        {
            int x = X + SidebarWidth + 12;
            int y = Y + 60;
            int width = Math.Max(160, Width - SidebarWidth - 24);
            int gap = 8;
            bool compact = width < 720;

            // Stage 3: Modern 6-Card Overview Dashboard (6-across on HD, 3x2 grid on 800x600)
            int cols = compact ? 3 : 6;
            int cardW = Math.Max(78, (width - gap * (cols - 1)) / cols);
            int cardH = compact ? 52 : 60;

            DrawOverviewCardNum(canvas, x, y, cardW, cardH, "CPU", (ulong)app.CpuUsagePercent, "%", app.SchedulerName, SystemTheme.ChartCpu);
            DrawOverviewCardText(canvas, x + (cardW + gap), y, cardW, cardH, "RAM", app.MemoryUsageText, app.Telemetry.MemoryPressureText, SystemTheme.ChartMemory);
            DrawOverviewCardNum(canvas, x + (cardW + gap) * 2, y, cardW, cardH, "STORAGE", (ulong)Math.Max(0, app.StorageDeviceCount), " disks", app.Telemetry.ActiveSlotText, SystemTheme.ChartStorage);

            int row2Y = compact ? y + cardH + gap : y;
            int row2X = compact ? x : x + (cardW + gap) * 3;
            DrawOverviewCardText(canvas, row2X, row2Y, cardW, cardH, "NETWORK", app.NetworkReady ? "Online" : "Offline", app.Telemetry.NetIpv4Text, SystemTheme.ChartNetwork);
            DrawOverviewCardNum(canvas, row2X + (cardW + gap), row2Y, cardW, cardH, "GPU (SW)", (ulong)Math.Max(0, app.Telemetry.GpuFps), " FPS", app.Telemetry.GpuResolutionText, SystemTheme.ChartGpu);
            DrawOverviewCardText(canvas, row2X + (cardW + gap) * 2, row2Y, cardW, cardH, "HEALTH", app.Telemetry.BootGuardText, app.Telemetry.LastDiagnosticsSummary, SystemTheme.Success);

            int graphY = (compact ? row2Y + cardH : y + cardH) + 12;
            int graphW = Math.Max(120, (width - 12) / 2);
            int availH = (Y + Height - FooterHeight - 8) - graphY;
            int graphH = Math.Max(76, Math.Min(142, availH - 126));

            ModernFontAtlas.DrawTextClipped(canvas, "CPU Usage History (60s)", x, graphY, graphW, ModernFontSize.Small, Muted, Chrome);
            DrawGraph(canvas, x, graphY + 16, graphW, graphH, app.CpuHistoryCount, GraphCpu, SystemTheme.ChartCpu, true);
            ModernFontAtlas.DrawTextClipped(canvas, "Allocator Memory History (60s)", x + graphW + 12, graphY, graphW, ModernFontSize.Small, Muted, Chrome);
            DrawGraph(canvas, x + graphW + 12, graphY + 16, graphW, graphH, app.MemoryHistoryCount, GraphMemory, SystemTheme.ChartMemory, true);

            int bottomY = graphY + 16 + graphH + 12;
            int bottomH = (Y + Height - FooterHeight - 8) - bottomY;
            if (bottomH < 56)
                return;

            int leftW = compact ? width : (width - 12) / 2;
            if (!compact)
            {
                // Left panel: Top Processes (strictly real processes from app.Rows)
                UiComponents.DrawDashboardCard(canvas, x, bottomY, leftW, bottomH, "TOP ACTIVE PROCESSES", Accent);
                int maxTop = Math.Min(app.Rows.Count, Math.Max(1, (bottomH - 34) / 22));
                for (int i = 0; i < maxTop; i++)
                {
                    ModernTaskRow r = app.Rows[i];
                    int ry = bottomY + 32 + i * 22;
                    IconManager.DrawBadge(canvas, r.IsKernel ? IconType.Settings : IconType.AppCenter, x + 10, ry, 18, 4);
                    ModernFontAtlas.DrawTextClipped(canvas, r.Name, x + 34, ry + 2, Math.Max(60, leftW - 140), ModernFontSize.Small, Text, PanelBg);
                    UiComponents.DrawStatusBadge(canvas, x + leftW - 96, ry, 86, 18, r.State ?? "IDLE",
                        r.State == "ACTIVE" || r.State == "RUNNING" ? Good : Muted);
                }

                // Right panel: Hardware & System Info
                int rx = x + leftW + 12;
                int rightW = width - leftW - 12;
                UiComponents.DrawDashboardCard(canvas, rx, bottomY, rightW, bottomH, "SYSTEM & HARDWARE SUMMARY", SystemTheme.ChartCpu);
                DrawKeyTextInPanel(canvas, rx + 12, bottomY + 32, rightW - 24, "OS", KernelBuildInfo.GetBuildBadge(), PanelBg);
                DrawKeyTextInPanel(canvas, rx + 12, bottomY + 51, rightW - 24, "CPU", app.CpuInfo.Brand, PanelBg);
                DrawKeyTextInPanel(canvas, rx + 12, bottomY + 70, rightW - 24, "RAM", app.HardwareRamText, PanelBg);
                if (bottomH >= 106)
                    DrawKeyTextInPanel(canvas, rx + 12, bottomY + 89, rightW - 24, "NET", app.Telemetry.NetAdapterText, PanelBg);
            }
            else
            {
                UiPainter.RoundedPanel(canvas, x, bottomY, width, bottomH, UiMetrics.TileRadius, PanelBg, Border);
                DrawKeyTextInPanel(canvas, x + 10, bottomY + 8, width - 20, "OS", KernelBuildInfo.GetBuildBadge(), PanelBg);
                DrawKeyTextInPanel(canvas, x + 10, bottomY + 26, width - 20, "CPU", app.CpuInfo.Brand, PanelBg);
                if (bottomH >= 64)
                    DrawKeyTextInPanel(canvas, x + 10, bottomY + 44, width - 20, "RAM", app.HardwareRamText, PanelBg);
            }
        }

        private void DrawOverviewCardNum(Canvas canvas, int x, int y, int w, int h, string label, ulong val, string suffix, string sub, Color stripe)
        {
            UiPainter.RoundedPanel(canvas, x, y, w, h, UiMetrics.TileRadius, PanelBg, Border);
            canvas.DrawFilledRectangle(stripe, x + 6, y + 1, Math.Max(4, w - 12), 2);
            ModernFontAtlas.DrawTextClipped(canvas, label, x + 8, y + 6, w - 16, ModernFontSize.Small, Muted, PanelBg);
            ModernFontAtlas.DrawUInt(canvas, val, suffix, x + 8, y + 21, ModernFontSize.Body, Text, PanelBg);
            if (h >= 56)
                ModernFontAtlas.DrawTextClipped(canvas, sub, x + 8, y + 40, w - 16, ModernFontSize.Small, Muted, PanelBg);
        }

        private void DrawOverviewCardText(Canvas canvas, int x, int y, int w, int h, string label, string val, string sub, Color stripe)
        {
            UiPainter.RoundedPanel(canvas, x, y, w, h, UiMetrics.TileRadius, PanelBg, Border);
            canvas.DrawFilledRectangle(stripe, x + 6, y + 1, Math.Max(4, w - 12), 2);
            ModernFontAtlas.DrawTextClipped(canvas, label, x + 8, y + 6, w - 16, ModernFontSize.Small, Muted, PanelBg);
            ModernFontAtlas.DrawTextClipped(canvas, val, x + 8, y + 21, w - 16, ModernFontSize.Body, Text, PanelBg);
            if (h >= 56)
                ModernFontAtlas.DrawTextClipped(canvas, sub, x + 8, y + 40, w - 16, ModernFontSize.Small, Muted, PanelBg);
        }

        private void DrawKeyTextInPanel(Canvas canvas, int x, int y, int w, string key, string value, Color bg)
        {
            ModernFontAtlas.DrawTextClipped(canvas, key, x, y, 48, ModernFontSize.Small, Muted, bg);
            ModernFontAtlas.DrawTextClipped(canvas, value, x + 52, y, Math.Max(20, w - 52), ModernFontSize.Small, Text, bg);
        }

        private void RenderDevicesPage(Canvas canvas)
        {
            int x = X + SidebarWidth + 12;
            int y = Y + 60;
            int width = Math.Max(160, Width - SidebarWidth - 24);
            int boundCount = 0;
            for (int i = 0; i < app.Telemetry.DeviceCount; i++)
                if (app.Telemetry.Devices[i].Status != null && app.Telemetry.Devices[i].Status.IndexOf("BOUND", StringComparison.Ordinal) >= 0)
                    boundCount++;

            int gap = 8;
            int kpiW = (width - gap * 2) / 3;
            UiComponents.DrawMetricCardNum(canvas, x, y, kpiW, 56, "DETECTED DEVICES", (ulong)app.Telemetry.DeviceCount, "", "PCI / USB / Bus", Accent);
            UiComponents.DrawMetricCardNum(canvas, x + kpiW + gap, y, kpiW, 56, "DRIVERS BOUND", (ulong)boundCount, "", "Active hardware", Good);
            UiComponents.DrawMetricCard(canvas, x + (kpiW + gap) * 2, y, kpiW, 56, "BUS SCAN", "ACPI / PCI", "F5 to rescan", SystemTheme.ChartStorage);

            int tableY = y + 64;
            int tableH = Math.Max(100, (Y + Height - FooterHeight - 8) - tableY);
            UiComponents.DrawTableFrame(canvas, x, tableY, width, tableH, 26);
            ModernFontAtlas.DrawText(canvas, "CLASS", x + 10, tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawText(canvas, "DEVICE NAME", x + 98, tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawText(canvas, "VID:DID", x + Math.Max(310, width - 350), tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawText(canvas, "DRIVER", x + Math.Max(395, width - 260), tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawText(canvas, "STATUS", x + Math.Max(520, width - 135), tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);

            int rowY = tableY + 30;
            int maxRows = Math.Min(app.Telemetry.DeviceCount, Math.Max(1, (tableH - 34) / 26));
            for (int i = 0; i < maxRows; i++)
            {
                TaskManagerDeviceRow d = app.Telemetry.Devices[i];
                Color rbg = UiComponents.DrawTableRowSurface(canvas, x, rowY, width, 25, i, false, false);
                bool bound = d.Status != null && d.Status.IndexOf("BOUND", StringComparison.Ordinal) >= 0;
                ModernFontAtlas.DrawTextClipped(canvas, d.Category, x + 10, rowY + 5, 82, ModernFontSize.Small, Accent, rbg);
                ModernFontAtlas.DrawTextClipped(canvas, d.Name, x + 98, rowY + 5, Math.Max(80, width - 460), ModernFontSize.Small, Text, rbg);
                ModernFontAtlas.DrawTextClipped(canvas, d.VendorDeviceId, x + Math.Max(310, width - 350), rowY + 5, 80, ModernFontSize.Small, Muted, rbg);
                ModernFontAtlas.DrawTextClipped(canvas, d.DriverName, x + Math.Max(395, width - 260), rowY + 5, 118, ModernFontSize.Small, Text, rbg);
                UiComponents.DrawStatusBadge(canvas, x + Math.Max(520, width - 135), rowY + 3, 124, 19,
                    d.Status ?? "DETECTED", bound ? Good : Muted);
                rowY += 26;
            }
        }

        private void RenderDriversPage(Canvas canvas)
        {
            int x = X + SidebarWidth + 12;
            int y = Y + 60;
            int width = Math.Max(160, Width - SidebarWidth - 24);
            int runningCount = 0;
            for (int i = 0; i < app.Telemetry.DriverCount; i++)
                if (app.Telemetry.Drivers[i].State != null && app.Telemetry.Drivers[i].State.IndexOf("RUNNING", StringComparison.Ordinal) >= 0)
                    runningCount++;

            int gap = 8;
            int kpiW = (width - gap * 2) / 3;
            UiComponents.DrawMetricCardNum(canvas, x, y, kpiW, 56, "LOADED DRIVERS", (ulong)app.Telemetry.DriverCount, "", "Cosmos DriverKit", Accent);
            UiComponents.DrawMetricCardNum(canvas, x + kpiW + gap, y, kpiW, 56, "RUNNING", (ulong)runningCount, "", "Active kernel drivers", Good);
            UiComponents.DrawMetricCard(canvas, x + (kpiW + gap) * 2, y, kpiW, 56, "KERNEL SDK", ZonderqOS.SystemCore.KernelBuildInfo.CosmosSdkVersion, SmpTelemetry.IsAvailable ? "Cosmos Gen3 SMP" : "Stock Cosmos Gen3", SystemTheme.ChartMemory);

            int tableY = y + 64;
            int tableH = Math.Max(100, (Y + Height - FooterHeight - 8) - tableY);
            UiComponents.DrawTableFrame(canvas, x, tableY, width, tableH, 26);
            ModernFontAtlas.DrawText(canvas, "DRIVER", x + 10, tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawText(canvas, "SUBSYSTEM", x + 178, tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawText(canvas, "STATE", x + 282, tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);
            ModernFontAtlas.DrawText(canvas, "CAPABILITIES", x + 422, tableY + 6, ModernFontSize.Small, Muted, SystemTheme.WindowTitlebar);

            int rowY = tableY + 30;
            int maxRows = Math.Min(app.Telemetry.DriverCount, Math.Max(1, (tableH - 34) / 28));
            for (int i = 0; i < maxRows; i++)
            {
                TaskManagerDriverRow dr = app.Telemetry.Drivers[i];
                Color rbg = UiComponents.DrawTableRowSurface(canvas, x, rowY, width, 27, i, false, false);
                bool running = dr.State != null && dr.State.IndexOf("RUNNING", StringComparison.Ordinal) >= 0;
                ModernFontAtlas.DrawTextClipped(canvas, dr.Name, x + 10, rowY + 6, 162, ModernFontSize.Small, Text, rbg);
                ModernFontAtlas.DrawTextClipped(canvas, dr.Subsystem, x + 178, rowY + 6, 98, ModernFontSize.Small, Accent, rbg);
                UiComponents.DrawStatusBadge(canvas, x + 282, rowY + 4, 128, 20, dr.State ?? "IDLE", running ? Good : Muted);
                ModernFontAtlas.DrawTextClipped(canvas, dr.Capabilities, x + 422, rowY + 6, Math.Max(60, width - 432), ModernFontSize.Small, Muted, rbg);
                rowY += 28;
            }
        }

        private void RenderPowerSensorsPage(Canvas canvas)
        {
            int x = X + SidebarWidth + 12;
            int y = Y + 60;
            int width = Math.Max(160, Width - SidebarWidth - 24);

            UiComponents.DrawAppBanner(canvas, x, y, width, 56, IconType.Shutdown,
                "Power & Hardware Sensors",
                "Hardware-backed telemetry only (no simulated temperature, fan, or battery percentages)",
                SystemTheme.Warning);

            int gridY = y + 66;
            int gap = 10;
            int cardW = (width - gap) / 2;
            int cardH = Math.Min(138, Math.Max(104, ((Y + Height - FooterHeight - 10) - gridY - gap) / 2));

            // Card 1: Power & AC Source
            UiComponents.DrawDashboardCard(canvas, x, gridY, cardW, cardH, "POWER & AC SOURCE", SystemTheme.Warning);
            UiComponents.DrawStatusBadge(canvas, x + 12, gridY + 34, 124, 22, "ACPI HAL ACTIVE", Good);
            ModernFontAtlas.DrawTextClipped(canvas, app.Telemetry.PowerSourceText, x + 12, gridY + 64, cardW - 24, ModernFontSize.Small, Text, PanelBg);
            ModernFontAtlas.DrawTextClipped(canvas, "ACPI Reboot / Shutdown HAL ready", x + 12, gridY + 86, cardW - 24, ModernFontSize.Small, Muted, PanelBg);

            // Card 2: Battery Telemetry
            int rx = x + cardW + gap;
            UiComponents.DrawDashboardCard(canvas, rx, gridY, cardW, cardH, "BATTERY TELEMETRY", SystemTheme.ChartStorage);
            UiComponents.DrawStatusBadge(canvas, rx + 12, gridY + 34, 118, 22, "NO SMBUS READ", Muted);
            ModernFontAtlas.DrawTextClipped(canvas, app.Telemetry.BatteryLevelText, rx + 12, gridY + 64, cardW - 24, ModernFontSize.Small, Text, PanelBg);
            ModernFontAtlas.DrawTextClipped(canvas, "No fake charge percentage reported", rx + 12, gridY + 86, cardW - 24, ModernFontSize.Small, Muted, PanelBg);

            // Card 3: Thermal & Fan Sensors
            int row2Y = gridY + cardH + gap;
            UiComponents.DrawDashboardCard(canvas, x, row2Y, cardW, cardH, "THERMAL & COOLING SENSORS", SystemTheme.Error);
            DrawKeyTextInCard(canvas, x + 12, row2Y + 36, cardW - 24, "CPU Temp", app.Telemetry.CpuTempText);
            DrawKeyTextInCard(canvas, x + 12, row2Y + 64, cardW - 24, "Cooling Fan", app.Telemetry.FanSpeedText);

            // Card 4: Active Power Profile
            UiComponents.DrawDashboardCard(canvas, rx, row2Y, cardW, cardH, "ACTIVE GUI POWER PROFILE", Accent);
            UiComponents.DrawStatusBadge(canvas, rx + 12, row2Y + 36, 140, 24, app.Telemetry.PowerProfileText ?? "BALANCED", Accent);
            ModernFontAtlas.DrawTextClipped(canvas, "Controls desktop idle heartbeat & telemetry cadence.", rx + 12, row2Y + 70, cardW - 24, ModernFontSize.Small, Muted, PanelBg);
        }

        private void RenderDiagnosticsPage(Canvas canvas)
        {
            int x = X + SidebarWidth + 12;
            int y = Y + 60;
            int width = Math.Max(160, Width - SidebarWidth - 24);

            UiComponents.DrawAppBanner(canvas, x, y, width, 56, IconType.About,
                "System Doctor & Diagnostic Export",
                "Press F6 (or Diag) to run live checks; press F7 (or Export) to save /var/log/sysreport.txt",
                Good);

            int kpiY = y + 66;
            int gap = 8;
            int kpiW = (width - gap * 2) / 3;
            UiComponents.DrawMetricCard(canvas, x, kpiY, kpiW, 64, "BOOT SLOT HEALTH", app.Telemetry.ActiveSlotText, app.Telemetry.BootGuardText, Good);
            UiComponents.DrawMetricCard(canvas, x + kpiW + gap, kpiY, kpiW, 64, "MEMORY PRESSURE", app.Telemetry.MemoryPressureText, app.MemoryUsageText, SystemTheme.ChartMemory);
            UiComponents.DrawMetricCard(canvas, x + (kpiW + gap) * 2, kpiY, kpiW, 64, "NETWORK STACK", app.NetworkReady ? "CONNECTED" : "OFFLINE", app.Telemetry.NetIpv4Text, SystemTheme.ChartNetwork);

            int cardY = kpiY + 74;
            int cardH = Math.Max(120, (Y + Height - FooterHeight - 10) - cardY);
            UiComponents.DrawDashboardCard(canvas, x, cardY, width, cardH, "DIAGNOSTICS SUMMARY & REPORT STATUS", Accent);
            DrawKeyTextInCard(canvas, x + 14, cardY + 38, width - 28, "Doctor Status", app.Telemetry.LastDiagnosticsSummary);
            DrawKeyTextInCard(canvas, x + 14, cardY + 64, width - 28, "Last Export", app.Telemetry.LastExportPath);
            DrawKeyTextInCard(canvas, x + 14, cardY + 90, width - 28, "Scheduler", app.SchedulerDiagText);
            if (cardH >= 140)
            {
                UiComponents.DrawStatusBadge(canvas, x + 14, cardY + 116, 178, 24, "F6 RUN SYSTEM DOCTOR", Good);
                UiComponents.DrawStatusBadge(canvas, x + 202, cardY + 116, 178, 24, "F7 EXPORT SYSREPORT", Accent);
            }
        }

        private void DrawSystemCard(Canvas canvas, int x, int y, int width, string title, ulong value, string detail)
        {
            UiComponents.DrawMetricCardNum(canvas, x, y, width, 68, title, value, "", detail, Accent);
        }

        private int DrawKeyLabelInCard(Canvas canvas, int x, int y, int width, string key)
        {
            int keyW = Math.Min(126, Math.Max(78, width * 42 / 100));
            ModernFontAtlas.DrawTextClipped(canvas, key, x, y, keyW - 6, ModernFontSize.Small, Muted, PanelBg);
            return x + keyW;
        }

        private void DrawKeyInCard(Canvas canvas, int x, int y, int width, string key, ulong value, string suffix)
        {
            int valX = DrawKeyLabelInCard(canvas, x, y, width, key);
            ModernFontAtlas.DrawUInt(canvas, value, suffix ?? "", valX, y, ModernFontSize.Small, Text, PanelBg);
        }

        private void DrawKeyTextInCard(Canvas canvas, int x, int y, int width, string key, string value)
        {
            int valX = DrawKeyLabelInCard(canvas, x, y, width, key);
            ModernFontAtlas.DrawTextClipped(canvas, value ?? "N/A", valX, y, Math.Max(20, x + width - valX), ModernFontSize.Small, Text, PanelBg);
        }

        private void DrawKeyClockInCard(Canvas canvas, int x, int y, int width, string key, int hour, int min, int sec)
        {
            int valX = DrawKeyLabelInCard(canvas, x, y, width, key);
            ModernFontAtlas.DrawTimeCentered(canvas, hour, min, sec, true, valX - 4, y, 76, ModernFontSize.Small, Text, PanelBg);
        }

        private void DrawGraph(Canvas canvas, int x, int y, int width, int height, int count, int graphKind, Color line, bool labels)
        {
            string liveBadge = null;
            if (labels)
            {
                if (graphKind == GraphCpu)
                    liveBadge = app.CpuPercentText;
                else if (graphKind == GraphMemory)
                    liveBadge = app.MemoryUsageText;
            }
            UiComponents.DrawChartGrid(canvas, x, y, width, height, line, labels, "100%", "50%", "0%", liveBadge);

            Color chartBg = SystemTheme.ChartBackground;
            Color fillShade = Color.FromArgb(
                ModernFontAtlas.BlendColorChannel(chartBg.R, line.R, 58),
                ModernFontAtlas.BlendColorChannel(chartBg.G, line.G, 58),
                ModernFontAtlas.BlendColorChannel(chartBg.B, line.B, 58));

            if (count > 1)
            {
                int denom = Math.Max(1, app.HistoryCapacity - 1);
                int offset = app.HistoryCapacity - count;
                int previousX = x + 2 + offset * (width - 4) / denom;
                int previousValue = graphKind == GraphCpu ? app.GetCpuHistory(0) :
                                    graphKind == GraphMemory ? app.GetMemoryHistory(0) :
                                    graphKind >= 0 ? app.GetLogicalHistory(graphKind, 0) : 0;
                int previousY = UiChartMath.ComputePlotY(y + 2, Math.Max(4, height - 4), previousValue, 100);
                for (int i = 1; i < count; i++)
                {
                    int value = graphKind == GraphCpu ? app.GetCpuHistory(i) :
                                graphKind == GraphMemory ? app.GetMemoryHistory(i) :
                                graphKind >= 0 ? app.GetLogicalHistory(graphKind, i) : 0;
                    int px = x + 2 + (offset + i) * (width - 4) / denom;
                    int py = UiChartMath.ComputePlotY(y + 2, Math.Max(4, height - 4), value, 100);

                    int barW = Math.Max(1, px - previousX);
                    int fillTop = Math.Min(previousY, py) + 2;
                    int fillH = (y + height - 2) - fillTop;
                    if (fillH > 0)
                        canvas.DrawFilledRectangle(fillShade, previousX, fillTop, barW, fillH);

                    canvas.DrawLine(line, previousX, previousY, px, py);
                    if (previousY + 1 < y + height - 2 && py + 1 < y + height - 2)
                        canvas.DrawLine(line, previousX, previousY + 1, px, py + 1);
                    previousX = px;
                    previousY = py;
                }
                if (labels && previousX >= x + 3 && previousX <= x + width - 5)
                    UiPainter.RoundedFill(canvas, previousX - 2, previousY - 2, 5, 5, 2, line);
            }
        }

        private void DrawPercent(Canvas canvas, int value, int x, int y)
        {
            ulong bounded = (ulong)Math.Max(0, Math.Min(100, value));
            int w = ModernFontAtlas.DrawUInt(canvas, bounded, "%", x, y - 3, ModernFontSize.Heading, Text, PanelBg);
            ModernFontAtlas.DrawText(canvas, "Utilization", x + w + 8, y + 5, ModernFontSize.Small, Muted, PanelBg);
        }

        private int DrawKeyLabel(Canvas canvas, int x, int y, int width, string key)
        {
            int keyW = Math.Min(146, Math.Max(84, width / 2));
            ModernFontAtlas.DrawTextClipped(canvas, key, x, y, keyW - 6, ModernFontSize.Small, Muted, Chrome);
            return x + keyW;
        }

        private void DrawKey(Canvas canvas, int x, int y, int width, string key, ulong value, string suffix)
        {
            int valueX = DrawKeyLabel(canvas, x, y, width, key);
            ModernFontAtlas.DrawUInt(canvas, value, suffix ?? "", valueX, y, ModernFontSize.Small, Text, Chrome);
        }

        private void DrawKeyText(Canvas canvas, int x, int y, int width, string key, string value)
        {
            int valueX = DrawKeyLabel(canvas, x, y, width, key);
            ModernFontAtlas.DrawTextClipped(canvas, value, valueX, y, Math.Max(20, x + width - valueX), ModernFontSize.Small, Text, Chrome);
        }

        private void DrawKeyClock(Canvas canvas, int x, int y, int width, string key, int hour, int min, int sec)
        {
            int valueX = DrawKeyLabel(canvas, x, y, width, key);
            ModernFontAtlas.DrawTimeCentered(canvas, hour, min, sec, true, valueX - 4, y, 76, ModernFontSize.Small, Text, Chrome);
        }

        private void RenderFooter(Canvas canvas)
        {
            int x = X + SidebarWidth + 8;
            int y = Y + Height - FooterHeight;
            int width = Width - SidebarWidth - 12;
            if (width <= 0 || Height < FooterHeight)
                return;
            canvas.DrawFilledRectangle(PanelAlt, x, y, width, FooterHeight - 4);
            canvas.DrawLine(Border, x, y, x + width, y);
            if (width < 520)
            {
                ModernFontAtlas.DrawTextClipped(canvas, app.Status, x + 8, y + 5,
                    Math.Max(1, width - 16), ModernFontSize.Small, Text, PanelAlt);
            }
            else
            {
                ModernFontAtlas.DrawTextClipped(canvas, app.Status, x + 8, y + 5, Math.Max(20, width - 270), ModernFontSize.Small, Text, PanelAlt);
                ModernFontAtlas.DrawText(canvas, "F5 Refresh  |  Del End Task", x + width - 252, y + 5, ModernFontSize.Small, Muted, PanelAlt);
                ModernFontAtlas.DrawTimeCentered(canvas, app.ClockHour, app.ClockMinute, app.ClockSecondInt, true,
                    x + width - 74, y + 5, 68, ModernFontSize.Small, Text, PanelAlt);
            }
        }
    }
}
