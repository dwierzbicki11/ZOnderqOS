using System;
using System.Collections.Generic;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Input;
using ZonderqOS.GUI.Icons;
using ZonderqOS.Storage;
using ZonderqOS.SystemCore;

namespace ZonderqOS.GUI.Apps
{
    /// <summary>
    /// Complete 7-screen graphical OS installer for ZonderqOS Gen3.
    /// Uses fixed buffers and cached hardware/storage snapshots so rendering
    /// stays allocation-free in the GUI loop.
    /// </summary>
    public sealed class ZonderqInstallerApp : Application
    {
        public const int ScreenWelcome = 0;
        public const int ScreenRequirements = 1;
        public const int ScreenSelectDisk = 2;
        public const int ScreenInstallType = 3;
        public const int ScreenUserSetup = 4;
        public const int ScreenProgress = 5;
        public const int ScreenComplete = 6;

        private const int MaxVisibleDisks = 4;
        private const int MaxTextFieldChars = 32;
        private const int MaxPasswordChars = PasswordPolicy.MaxLength;
        private const string PasswordMask =
            "********************************************************************************************************************************";

        private static readonly string[] StepLabels =
        {
            "1. WELCOME",
            "2. HARDWARE",
            "3. TARGET DISK",
            "4. PARTITIONS",
            "5. USER ACCOUNT",
            "6. INSTALLING",
            "7. COMPLETE"
        };

        private static Color Surface => SystemTheme.WindowBackground;
        private static Color HeaderBg => SystemTheme.WindowTitlebar;
        private static Color Panel => SystemTheme.Surface;
        private static Color PanelAlt => SystemTheme.SurfaceElevated;
        private static Color PanelHover => SystemTheme.SurfaceHover;
        private static Color PanelSelected => SystemTheme.SurfaceSelected;
        private static Color Border => SystemTheme.Border;
        private static Color Accent => SystemTheme.Accent;
        private static Color TextColor => SystemTheme.PrimaryText;
        private static Color Muted => SystemTheme.MutedText;
        private static Color Good => SystemTheme.Success;
        private static Color Warning => SystemTheme.Warning;
        private static Color Danger => SystemTheme.Error;
        private static Color DangerBg => SystemTheme.IsLightTheme ? Color.FromArgb(252, 232, 234) : Color.FromArgb(46, 22, 26);

        private readonly Action closeCallback;
        private readonly InstallerStepTracker stepTracker = new InstallerStepTracker();

        // Hardware requirements snapshot (Screen 2)
        private string cpuArchText = "Unknown";
        private string cpuBrandText = "Unknown";
        private string ramText = "Unknown";
        private string firmwareModeText = "Unknown";
        private string disksSummaryText = "0 detected";
        private string compatibilityText = "Checking...";
        private bool hardwareCompatible;

        // Discovered physical disks snapshot (Screen 3)
        private DiskCatalogEntry[] disks = Array.Empty<DiskCatalogEntry>();
        private int selectedDiskIndex = -1; // Never auto-select a disk for formatting
        private int diskScrollOffset;

        // Integrated Graphical Partition Manager state (Screen 4)
        private int installModeIndex;
        private InstallationPartitionLayout chosenLayout = InstallationPartitionLayout.DualEfiAndSystem;
        private DualBootDiskInspection currentDualBootInfo;
        private int dualBootCandidateIndex = -1;
        private ulong chosenDualBootPartitionLba;
        private bool zeroFillExtendedHeader;
        private bool allowOverwriteFallbackBootx64; // Default false: never overwrite foreign /EFI/BOOT/BOOTX64.EFI without explicit consent
        private DiskLayoutMap currentLayoutMap;
        private int selectedRegionIndex = -1; // Never auto-select Swap or any foreign partition!
        private int regionScrollOffset;
        private PartitionPlan currentPartitionPlan = new PartitionPlan();
        private PartitionPlanPreview currentPlanPreview;
        private ulong requestedSizeMegabytes;
        private string lastDryRunSummary = string.Empty;
        private bool lastDryRunPassed;
        private bool showEraseWarningModal;
        private readonly char[] confirmDiskIdChars = new char[MaxTextFieldChars];
        private int confirmDiskIdLength;
        private string cachedConfirmDiskIdText = string.Empty;

        // User Setup buffers (Screen 5) — passwords live in fixed char[] and are cleared after install
        private readonly char[] usernameChars = new char[MaxTextFieldChars];
        private int usernameLength;
        private string cachedUsernameText = string.Empty;
        private readonly char[] hostnameChars = new char[MaxTextFieldChars];
        private int hostnameLength;
        private string cachedHostnameText = string.Empty;
        private readonly char[] passwordChars = new char[MaxPasswordChars];
        private int passwordLength;
        private readonly char[] confirmPasswordChars = new char[MaxPasswordChars];
        private int confirmPasswordLength;
        private int activeUserField; // 0=username, 1=hostname, 2=password, 3=confirmPassword

        private int currentScreen = ScreenWelcome;
        private bool installationStarted;
        private string statusMessage = "Welcome to ZonderqOS Setup.";
        private Color statusColor = Accent;
        private string installedDiskSummary = string.Empty;
        private string installedUserSummary = string.Empty;

        public ZonderqInstallerApp(int x, int y, Action onClose)
            : base("ZonderqOS Installer")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 960, 640, "ZonderqOS Installer");
            Window.CloseAction = Close;

            SetDefaultHostname("zonderq-pc");
            RefreshHardwareAndDisks();
        }

        public override void Close()
        {
            ClearSensitiveBuffers();
            base.Close();
            closeCallback?.Invoke();
        }

        private void ClearSensitiveBuffers()
        {
            Array.Clear(passwordChars, 0, passwordChars.Length);
            Array.Clear(confirmPasswordChars, 0, confirmPasswordChars.Length);
            passwordLength = 0;
            confirmPasswordLength = 0;
            Array.Clear(confirmDiskIdChars, 0, confirmDiskIdChars.Length);
            confirmDiskIdLength = 0;
            cachedConfirmDiskIdText = string.Empty;
        }

        private void SetDefaultHostname(string value)
        {
            Array.Clear(hostnameChars, 0, hostnameChars.Length);
            hostnameLength = 0;
            cachedHostnameText = string.Empty;
            if (string.IsNullOrEmpty(value))
                return;

            int len = Math.Min(value.Length, MaxTextFieldChars);
            for (int i = 0; i < len; i++)
                hostnameChars[i] = value[i];
            hostnameLength = len;
            cachedHostnameText = new string(hostnameChars, 0, hostnameLength);
        }

        public void RefreshHardwareAndDisks()
        {
            try
            {
                HardwareSnapshot hw = HardwareSnapshot.Capture();
                cpuArchText = string.IsNullOrWhiteSpace(hw.Architecture) || hw.Architecture == "N/A"
                    ? "x86_64"
                    : hw.Architecture;
                cpuBrandText = string.IsNullOrWhiteSpace(hw.CpuBrand) ? "Unknown" : hw.CpuBrand;

                ulong memBytes = hw.TotalMemoryBytes > 0 ? hw.TotalMemoryBytes : hw.HeapMemoryBytes;
                if (memBytes > 0)
                {
                    ulong memMb = memBytes / (1024UL * 1024UL);
                    ramText = memMb + " MB available (Minimum: 512 MB)";
                }
                else
                {
                    ramText = "Unknown";
                }

                firmwareModeText = LimineBootMediaDetector.FirmwareModeName;

                List<DiskCatalogEntry> list = DiskCatalog.DiscoverPhysicalDisks();
                disks = list.ToArray();

                int eligibleCount = 0;
                for (int i = 0; i < disks.Length; i++)
                {
                    if (disks[i].CanInstall)
                        eligibleCount++;
                }

                disksSummaryText = disks.Length + " physical disk(s) detected, " +
                                   eligibleCount + " available for installation";

                hardwareCompatible = eligibleCount > 0;
                compatibilityText = hardwareCompatible
                    ? "COMPATIBLE - System meets requirements for ZonderqOS Gen3"
                    : "WARNING - Connect an unmounted target disk (>= 68 MB) to install";

                if (selectedDiskIndex >= disks.Length)
                    selectedDiskIndex = -1;
            }
            catch (Exception ex)
            {
                hardwareCompatible = false;
                compatibilityText = "Hardware probe error: " + ex.Message;
            }
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            if (key == null)
                return;

            if (key.Key == ConsoleKeyEx.F5 && currentScreen != ScreenProgress)
            {
                RefreshHardwareAndDisks();
                SetStatus("Hardware and storage list refreshed.", Good);
                return;
            }

            if (showEraseWarningModal)
            {
                HandleEraseModalKeyboard(key);
                return;
            }

            if (key.Key == ConsoleKeyEx.Escape)
            {
                if (currentScreen == ScreenProgress && !stepTracker.HasFailed)
                    return;
                Close();
                return;
            }

            switch (currentScreen)
            {
                case ScreenWelcome:
                    if (key.Key == ConsoleKeyEx.Enter)
                        GoToScreen(ScreenRequirements);
                    break;

                case ScreenRequirements:
                    if (key.Key == ConsoleKeyEx.Enter)
                        GoToScreen(ScreenSelectDisk);
                    else if (key.Key == ConsoleKeyEx.Backspace)
                        GoToScreen(ScreenWelcome);
                    break;

                case ScreenSelectDisk:
                    if (key.Key == ConsoleKeyEx.UpArrow)
                        MoveDiskSelection(-1);
                    else if (key.Key == ConsoleKeyEx.DownArrow)
                        MoveDiskSelection(1);
                    else if (key.Key == ConsoleKeyEx.Enter)
                        TryAdvanceFromSelectDisk();
                    else if (key.Key == ConsoleKeyEx.Backspace)
                        GoToScreen(ScreenRequirements);
                    break;

                case ScreenInstallType:
                    if (key.Key == ConsoleKeyEx.UpArrow)
                        MoveRegionSelection(-1);
                    else if (key.Key == ConsoleKeyEx.DownArrow)
                        MoveRegionSelection(1);
                    else if (key.Key == ConsoleKeyEx.LeftArrow)
                        AdjustRequestedSize(-1024L);
                    else if (key.Key == ConsoleKeyEx.RightArrow)
                        AdjustRequestedSize(1024L);
                    else if (key.Key == ConsoleKeyEx.D)
                        RunPartitionDryRun();
                    else if (key.Key == ConsoleKeyEx.B)
                        ToggleFallbackBootx64Consent();
                    else if (key.Key == ConsoleKeyEx.R)
                        TryShrinkOrResizeSelectedRegion();
                    else if (key.Key == ConsoleKeyEx.Enter)
                        OpenEraseConfirmationModal();
                    else if (key.Key == ConsoleKeyEx.Backspace)
                        GoToScreen(ScreenSelectDisk);
                    break;

                case ScreenUserSetup:
                    HandleUserSetupKeyboard(key);
                    break;

                case ScreenComplete:
                    if (key.Key == ConsoleKeyEx.Enter)
                        SystemPower.Reboot("installer-complete-key");
                    break;
            }
        }

        private void HandleEraseModalKeyboard(KeyEvent key)
        {
            if (key.Key == ConsoleKeyEx.Escape)
            {
                showEraseWarningModal = false;
                Array.Clear(confirmDiskIdChars, 0, confirmDiskIdChars.Length);
                confirmDiskIdLength = 0;
                cachedConfirmDiskIdText = string.Empty;
                SetStatus("Disk erase confirmation cancelled.", Warning);
                return;
            }

            if (key.Key == ConsoleKeyEx.Backspace)
            {
                if (confirmDiskIdLength > 0)
                {
                    confirmDiskIdChars[--confirmDiskIdLength] = '\0';
                    cachedConfirmDiskIdText = confirmDiskIdLength > 0
                        ? new string(confirmDiskIdChars, 0, confirmDiskIdLength)
                        : string.Empty;
                }
                return;
            }

            if (key.Key == ConsoleKeyEx.Enter)
            {
                TryConfirmEraseModal();
                return;
            }

            char ch = key.KeyChar;
            if (ch >= 32 && ch <= 126 && confirmDiskIdLength < MaxTextFieldChars)
            {
                confirmDiskIdChars[confirmDiskIdLength++] = char.ToUpperInvariant(ch);
                cachedConfirmDiskIdText = new string(confirmDiskIdChars, 0, confirmDiskIdLength);
            }
        }

        private void HandleUserSetupKeyboard(KeyEvent key)
        {
            if (key.Key == ConsoleKeyEx.Tab || key.Key == ConsoleKeyEx.DownArrow)
            {
                activeUserField = (activeUserField + 1) % 4;
                return;
            }

            if (key.Key == ConsoleKeyEx.UpArrow)
            {
                activeUserField = (activeUserField + 3) % 4;
                return;
            }

            if (key.Key == ConsoleKeyEx.Backspace)
            {
                switch (activeUserField)
                {
                    case 0:
                        if (usernameLength > 0)
                        {
                            usernameChars[--usernameLength] = '\0';
                            cachedUsernameText = usernameLength > 0 ? new string(usernameChars, 0, usernameLength) : string.Empty;
                        }
                        break;
                    case 1:
                        if (hostnameLength > 0)
                        {
                            hostnameChars[--hostnameLength] = '\0';
                            cachedHostnameText = hostnameLength > 0 ? new string(hostnameChars, 0, hostnameLength) : string.Empty;
                        }
                        break;
                    case 2:
                        if (passwordLength > 0) passwordChars[--passwordLength] = '\0';
                        break;
                    case 3:
                        if (confirmPasswordLength > 0) confirmPasswordChars[--confirmPasswordLength] = '\0';
                        break;
                }
                return;
            }

            if (key.Key == ConsoleKeyEx.Enter)
            {
                if (activeUserField < 3)
                {
                    activeUserField++;
                }
                else
                {
                    TryBeginInstallation();
                }
                return;
            }

            char ch = key.KeyChar;
            if (ch < 32 || ch > 126)
                return;

            switch (activeUserField)
            {
                case 0:
                    if (usernameLength < MaxTextFieldChars)
                    {
                        usernameChars[usernameLength++] = ch;
                        cachedUsernameText = new string(usernameChars, 0, usernameLength);
                    }
                    break;
                case 1:
                    if (hostnameLength < MaxTextFieldChars)
                    {
                        hostnameChars[hostnameLength++] = ch;
                        cachedHostnameText = new string(hostnameChars, 0, hostnameLength);
                    }
                    break;
                case 2:
                    if (passwordLength < MaxPasswordChars)
                        passwordChars[passwordLength++] = ch;
                    break;
                case 3:
                    if (confirmPasswordLength < MaxPasswordChars)
                        confirmPasswordChars[confirmPasswordLength++] = ch;
                    break;
            }
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            Window.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked);
            if (Window == null || !Window.Visible || Window.IsMinimized)
                return;

            if (!leftClicked || leftWasClicked)
                return;

            int cx = Window.X + 16;
            int cy = Window.Y + 46;
            int cw = Window.Width - 32;
            int ch = Window.Height - 62;

            if (showEraseWarningModal)
            {
                HandleEraseModalMouse(mouseX, mouseY, cx, cy, cw, ch);
                return;
            }

            switch (currentScreen)
            {
                case ScreenWelcome:
                    HandleWelcomeMouse(mouseX, mouseY, cx, cy, cw, ch);
                    break;
                case ScreenRequirements:
                    HandleRequirementsMouse(mouseX, mouseY, cx, cy, cw, ch);
                    break;
                case ScreenSelectDisk:
                    HandleSelectDiskMouse(mouseX, mouseY, cx, cy, cw, ch);
                    break;
                case ScreenInstallType:
                    HandleInstallTypeMouse(mouseX, mouseY, cx, cy, cw, ch);
                    break;
                case ScreenUserSetup:
                    HandleUserSetupMouse(mouseX, mouseY, cx, cy, cw, ch);
                    break;
                case ScreenProgress:
                    HandleProgressMouse(mouseX, mouseY, cx, cy, cw, ch);
                    break;
                case ScreenComplete:
                    HandleCompleteMouse(mouseX, mouseY, cx, cy, cw, ch);
                    break;
            }
        }

        private void HandleWelcomeMouse(int mx, int my, int cx, int cy, int cw, int ch)
        {
            int btnY = cy + 360;
            int btnW = 290;
            int btnH = 54;
            int installX = cx + 60;
            int tryX = cx + 380;

            if (Hit(mx, my, installX, btnY, btnW, btnH))
            {
                GoToScreen(ScreenRequirements);
            }
            else if (Hit(mx, my, tryX, btnY, btnW, btnH))
            {
                Close();
            }
        }

        private void HandleRequirementsMouse(int mx, int my, int cx, int cy, int cw, int ch)
        {
            int footerY = cy + ch - 52;
            if (Hit(mx, my, cx + 16, footerY, 130, 38))
            {
                GoToScreen(ScreenWelcome);
            }
            else if (Hit(mx, my, cx + 160, footerY, 170, 38))
            {
                RefreshHardwareAndDisks();
                SetStatus("Hardware requirements re-checked.", Good);
            }
            else if (Hit(mx, my, cx + cw - 176, footerY, 160, 38))
            {
                GoToScreen(ScreenSelectDisk);
            }
        }

        private int wheelRemainder;

        // Wheel scrolls the disk list or the partition table (one row per notch).
        public override void HandleScroll(int mouseX, int mouseY, int delta)
        {
            int steps = ZonderqOS.GUI.ScrollInput.ToSteps(delta, 1, ref wheelRemainder);
            if (steps == 0)
                return;
            if (currentScreen == ScreenSelectDisk && disks != null)
                diskScrollOffset = Math.Max(0, Math.Min(Math.Max(0, disks.Length - MaxVisibleDisks), diskScrollOffset + steps));
            else if (currentScreen == ScreenInstallType && currentLayoutMap != null)
                regionScrollOffset = Math.Max(0, Math.Min(Math.Max(0, currentLayoutMap.Regions.Count - 5), regionScrollOffset + steps));
        }

        private void HandleSelectDiskMouse(int mx, int my, int cx, int cy, int cw, int ch)
        {
            int listX = cx + 16;
            int listY = cy + 104;
            int listW = 540;
            int rowH = 74;
            int rowGap = 8;

            for (int row = 0; row < MaxVisibleDisks; row++)
            {
                int idx = diskScrollOffset + row;
                if (idx >= disks.Length)
                    break;

                int ry = listY + row * (rowH + rowGap);
                if (Hit(mx, my, listX, ry, listW, rowH))
                {
                    selectedDiskIndex = idx;
                    DiskCatalogEntry d = disks[idx];
                    if (d.CanInstall)
                        SetStatus("Selected target disk: " + d.DiskId + " (" + d.Model + ", " + d.FormattedCapacity + ")", Good);
                    else
                        SetStatus(d.BlockReason, Danger);
                    return;
                }
            }

            int footerY = cy + ch - 52;
            if (Hit(mx, my, cx + 16, footerY, 130, 38))
            {
                GoToScreen(ScreenRequirements);
            }
            else if (Hit(mx, my, cx + 160, footerY, 170, 38))
            {
                RefreshHardwareAndDisks();
                SetStatus("Disk list refreshed.", Good);
            }
            else if (Hit(mx, my, cx + cw - 176, footerY, 160, 38))
            {
                TryAdvanceFromSelectDisk();
            }
        }

        private void RefreshDualBootInspectionForSelectedDisk()
        {
            if (selectedDiskIndex >= 0 && selectedDiskIndex < disks.Length)
            {
                currentDualBootInfo = DualBootManager.InspectDiskForDualBoot(disks[selectedDiskIndex]);
                if (currentDualBootInfo.CanAllocateFromFreeSpace)
                {
                    dualBootCandidateIndex = -1;
                    chosenDualBootPartitionLba = 0UL;
                }
                else if (currentDualBootInfo.CandidateTargetPartitions.Count > 0)
                {
                    dualBootCandidateIndex = 0;
                    chosenDualBootPartitionLba = currentDualBootInfo.CandidateTargetPartitions[0].StartLba;
                }
                else
                {
                    dualBootCandidateIndex = -1;
                    chosenDualBootPartitionLba = 0UL;
                }
            }
            else
            {
                currentDualBootInfo = null;
                dualBootCandidateIndex = -1;
                chosenDualBootPartitionLba = 0UL;
            }
        }

        private void ApplyInstallModeSelection()
        {
            if (installModeIndex == 0)
            {
                chosenLayout = InstallationPartitionLayout.DualEfiAndSystem;
                zeroFillExtendedHeader = false;
                SetStatus("Selected: Erase Disk and Install ZonderqOS (Recommended automatic layout).", Good);
            }
            else if (installModeIndex == 1)
            {
                if (chosenLayout == InstallationPartitionLayout.DualBootAlongsideExistingOs)
                    chosenLayout = InstallationPartitionLayout.DualEfiAndSystem;
                SetStatus("Selected: Advanced Installation (Customize partition layout & format options).", Accent);
            }
            else if (installModeIndex == 2)
            {
                chosenLayout = InstallationPartitionLayout.DualBootAlongsideExistingOs;
                zeroFillExtendedHeader = false;
                RefreshDualBootInspectionForSelectedDisk();
                SetStatus("Selected: Dual-Boot Alongside Existing OS (" +
                    (currentDualBootInfo != null ? currentDualBootInfo.DiagnosticNote : "Preserves existing OS partitions") + ")", Good);
            }
        }

        private void RefreshPartitionManagerForSelectedDisk()
        {
            RefreshDualBootInspectionForSelectedDisk();
            selectedRegionIndex = -1;
            regionScrollOffset = 0;
            requestedSizeMegabytes = 0;
            lastDryRunSummary = string.Empty;
            lastDryRunPassed = false;
            currentPartitionPlan = new PartitionPlan { Operation = PartitionOperationKind.None };

            if (selectedDiskIndex >= 0 && selectedDiskIndex < disks.Length)
            {
                currentLayoutMap = PartitionManagerEngine.InspectDiskLayout(disks[selectedDiskIndex]);
                currentPlanPreview = PartitionManagerEngine.BuildPlanPreview(disks[selectedDiskIndex], currentLayoutMap, currentPartitionPlan);
            }
            else
            {
                currentLayoutMap = null;
                currentPlanPreview = null;
            }
        }

        private void MoveRegionSelection(int delta)
        {
            if (currentLayoutMap == null || currentLayoutMap.Regions.Count == 0)
                return;

            int count = currentLayoutMap.Regions.Count;
            if (selectedRegionIndex < 0)
                selectedRegionIndex = 0;
            else
                selectedRegionIndex = Math.Max(0, Math.Min(count - 1, selectedRegionIndex + delta));

            if (selectedRegionIndex < regionScrollOffset)
                regionScrollOffset = selectedRegionIndex;
            if (selectedRegionIndex >= regionScrollOffset + 5)
                regionScrollOffset = selectedRegionIndex - 4;

            OnRegionSelected(selectedRegionIndex);
        }

        private void OnRegionSelected(int index)
        {
            if (currentLayoutMap == null || index < 0 || index >= currentLayoutMap.Regions.Count)
                return;

            selectedRegionIndex = index;
            DiskRegion r = currentLayoutMap.Regions[index];
            requestedSizeMegabytes = r.SizeMegabytes >= PartitionManagerEngine.MinZonderqMegabytes
                ? r.SizeMegabytes
                : PartitionManagerEngine.MinZonderqMegabytes;
            lastDryRunSummary = string.Empty;
            lastDryRunPassed = false;

            if (r.IsUnallocated && r.SizeMegabytes >= PartitionManagerEngine.MinZonderqMegabytes)
            {
                SelectPartitionOperation(PartitionOperationKind.CreateInFreeSpace);
            }
            else if (r.IsEfiSystem)
            {
                currentPartitionPlan = new PartitionPlan { Operation = PartitionOperationKind.None };
                RebuildPlanPreview();
                SetStatus("Protected EFI System Partition (ESP) cannot be deleted or overwritten.", Warning);
            }
            else if (r.IsMounted)
            {
                currentPartitionPlan = new PartitionPlan { Operation = PartitionOperationKind.None };
                RebuildPlanPreview();
                SetStatus("Mounted partition (" + r.MountPoint + ") cannot be modified.", Danger);
            }
            else
            {
                // Never auto-arm destructive formatting on Swap or Foreign OS — wait for user action click!
                currentPartitionPlan = new PartitionPlan { Operation = PartitionOperationKind.None };
                RebuildPlanPreview();
                string freeInfo = r.HasFreeSpaceInfo ? (" (" + PartitionManagerEngine.FormatSize(r.FreeMegabytes) + " free)") : string.Empty;
                SetStatus("Selected Part #" + r.PartitionNumber + ": " + r.PartitionType + " / " + r.Filesystem +
                    ", " + PartitionManagerEngine.FormatSize(r.SizeMegabytes) + freeInfo + ". Choose an action below.", Accent);
            }
        }

        private void SelectPartitionOperation(PartitionOperationKind op)
        {
            if (selectedDiskIndex < 0 || selectedDiskIndex >= disks.Length || currentLayoutMap == null)
                return;

            lastDryRunSummary = string.Empty;
            lastDryRunPassed = false;

            if (op == PartitionOperationKind.EraseWholeDiskAutomatic)
            {
                currentPartitionPlan = new PartitionPlan
                {
                    Operation = PartitionOperationKind.EraseWholeDiskAutomatic,
                    PreserveExistingEfiPartition = false
                };
                RebuildPlanPreview();
                SetStatus("Selected: Erase Disk and Install ZonderqOS (Explicit confirmation required).", Warning);
                return;
            }

            if (selectedRegionIndex < 0 || selectedRegionIndex >= currentLayoutMap.Regions.Count)
            {
                SetStatus("Select a partition or unallocated region first.", Warning);
                return;
            }

            DiskRegion r = currentLayoutMap.Regions[selectedRegionIndex];
            ulong clampedReq = requestedSizeMegabytes;
            if (clampedReq < PartitionManagerEngine.MinZonderqMegabytes)
                clampedReq = PartitionManagerEngine.MinZonderqMegabytes;
            if (clampedReq > r.SizeMegabytes)
                clampedReq = r.SizeMegabytes;
            requestedSizeMegabytes = clampedReq;

            currentPartitionPlan = new PartitionPlan
            {
                Operation = op,
                TargetRegionStartLba = r.StartLba,
                TargetRegionSectorCount = r.SectorCount,
                RequestedSizeMegabytes = clampedReq,
                FormatTargetAsFat32 = true,
                PreserveExistingEfiPartition = true,
                AllowOverwriteFallbackBootx64 = allowOverwriteFallbackBootx64
            };

            RebuildPlanPreview();
            if (currentPlanPreview != null && currentPlanPreview.IsValid)
                SetStatus("Plan updated: " + op + " (" + PartitionManagerEngine.FormatSize(currentPlanPreview.ResolvedSizeMegabytes) + "). Click Dry Run or Continue.", Good);
            else if (currentPlanPreview != null)
                SetStatus(currentPlanPreview.ValidationError, Danger);
        }

        private void TryShrinkOrResizeSelectedRegion()
        {
            if (currentLayoutMap == null || selectedRegionIndex < 0 || selectedRegionIndex >= currentLayoutMap.Regions.Count)
            {
                SetStatus("Select a partition or unallocated space first to check Resize / Shrink.", Warning);
                return;
            }

            DiskRegion r = currentLayoutMap.Regions[selectedRegionIndex];
            ResizeCapabilityResult cap = PartitionManagerEngine.CheckOfflineResizeCapability(r);
            if (!cap.CanResize || cap.IsBlocked)
            {
                SetStatus(cap.Reason, Danger);
                return;
            }

            if (r.IsUnallocated)
                SelectPartitionOperation(PartitionOperationKind.CreateInFreeSpace);
            else
                SelectPartitionOperation(PartitionOperationKind.DeleteAndCreateCustomSize);
            SetStatus(cap.Reason + " Use slider or -1/+1 GiB to choose exact size.", Good);
        }

        private void AdjustRequestedSize(long deltaMegabytes)
        {
            if (currentLayoutMap == null || selectedRegionIndex < 0 || selectedRegionIndex >= currentLayoutMap.Regions.Count)
                return;

            DiskRegion r = currentLayoutMap.Regions[selectedRegionIndex];
            if (r.SizeMegabytes < PartitionManagerEngine.MinZonderqMegabytes)
                return;

            long next = (long)requestedSizeMegabytes + deltaMegabytes;
            if (next < (long)PartitionManagerEngine.MinZonderqMegabytes)
                next = (long)PartitionManagerEngine.MinZonderqMegabytes;
            if (next > (long)r.SizeMegabytes)
                next = (long)r.SizeMegabytes;

            requestedSizeMegabytes = (ulong)next;
            if (currentPartitionPlan != null &&
                (currentPartitionPlan.Operation == PartitionOperationKind.CreateInFreeSpace ||
                 currentPartitionPlan.Operation == PartitionOperationKind.DeleteAndCreateCustomSize))
            {
                currentPartitionPlan.RequestedSizeMegabytes = requestedSizeMegabytes;
                RebuildPlanPreview();
            }
            SetStatus("Target ZonderqOS size: " + PartitionManagerEngine.FormatSize(requestedSizeMegabytes) +
                " of " + PartitionManagerEngine.FormatSize(r.SizeMegabytes), Accent);
        }

        private void ToggleFallbackBootx64Consent()
        {
            allowOverwriteFallbackBootx64 = !allowOverwriteFallbackBootx64;
            if (currentPartitionPlan != null)
                currentPartitionPlan.AllowOverwriteFallbackBootx64 = allowOverwriteFallbackBootx64;
            RebuildPlanPreview();
            SetStatus(allowOverwriteFallbackBootx64
                ? "Fallback /EFI/BOOT/BOOTX64.EFI: CONSENT GRANTED (will back up to BOOTX64_PREV.EFI & replace for NVRAM-less firmware)."
                : "Fallback /EFI/BOOT/BOOTX64.EFI: PRESERVED (existing foreign BOOTX64.EFI will not be overwritten).",
                allowOverwriteFallbackBootx64 ? Warning : Good);
        }

        private void RebuildPlanPreview()
        {
            if (selectedDiskIndex < 0 || selectedDiskIndex >= disks.Length || currentLayoutMap == null)
            {
                currentPlanPreview = null;
                return;
            }
            currentPlanPreview = PartitionManagerEngine.BuildPlanPreview(disks[selectedDiskIndex], currentLayoutMap, currentPartitionPlan);
        }

        private void RunPartitionDryRun()
        {
            if (selectedDiskIndex < 0 || selectedDiskIndex >= disks.Length)
            {
                SetStatus("No target disk selected.", Danger);
                return;
            }

            bool ok = PartitionManagerEngine.DryRunValidate(
                disks[selectedDiskIndex],
                currentPartitionPlan,
                out PartitionPlanPreview dryPreview,
                out string err);
            currentPlanPreview = dryPreview;
            lastDryRunPassed = ok;
            lastDryRunSummary = ok
                ? "DRY RUN PASS (0 bytes written): " + PartitionManagerEngine.FormatSize(dryPreview.ResolvedSizeMegabytes) + " ready."
                : "DRY RUN BLOCKED: " + (err ?? "Invalid partition plan.");
            SetStatus(lastDryRunSummary, ok ? Good : Danger);
        }

        private void HandleInstallTypeMouse(int mx, int my, int cx, int cy, int cw, int ch)
        {
            int px = cx + 16;
            int pw = cw - 32;

            // Partition table rows (5 visible rows starting at cy + 178, rowH = 28)
            int tableY = cy + 178;
            int rowH = 28;
            if (currentLayoutMap != null)
            {
                for (int row = 0; row < 5; row++)
                {
                    int idx = regionScrollOffset + row;
                    if (idx >= currentLayoutMap.Regions.Count)
                        break;
                    if (Hit(mx, my, px, tableY + row * rowH, pw, rowH))
                    {
                        OnRegionSelected(idx);
                        return;
                    }
                }
            }

            // Size slider & buttons row at cy + 332
            int sliderY = cy + 332;
            int trackX = px + 140;
            int trackW = pw - 420;
            if (trackW > 60 && Hit(mx, my, trackX, sliderY, trackW, 26) &&
                currentLayoutMap != null && selectedRegionIndex >= 0 && selectedRegionIndex < currentLayoutMap.Regions.Count)
            {
                DiskRegion r = currentLayoutMap.Regions[selectedRegionIndex];
                if (r.SizeMegabytes >= PartitionManagerEngine.MinZonderqMegabytes)
                {
                    ulong range = r.SizeMegabytes - PartitionManagerEngine.MinZonderqMegabytes;
                    ulong frac = (ulong)Math.Max(0, Math.Min(trackW, mx - trackX));
                    requestedSizeMegabytes = PartitionManagerEngine.MinZonderqMegabytes + (range * frac) / (ulong)trackW;
                    if (currentPartitionPlan != null &&
                        (currentPartitionPlan.Operation == PartitionOperationKind.CreateInFreeSpace ||
                         currentPartitionPlan.Operation == PartitionOperationKind.DeleteAndCreateCustomSize))
                    {
                        currentPartitionPlan.RequestedSizeMegabytes = requestedSizeMegabytes;
                        RebuildPlanPreview();
                    }
                    SetStatus("Target size set via slider: " + PartitionManagerEngine.FormatSize(requestedSizeMegabytes), Accent);
                }
                return;
            }

            int btnRight = px + pw - 266;
            if (Hit(mx, my, btnRight, sliderY, 62, 26)) { AdjustRequestedSize(-1024L); return; }
            if (Hit(mx, my, btnRight + 68, sliderY, 62, 26)) { AdjustRequestedSize(1024L); return; }
            if (Hit(mx, my, btnRight + 136, sliderY, 62, 26))
            {
                requestedSizeMegabytes = PartitionManagerEngine.MinZonderqMegabytes;
                AdjustRequestedSize(0);
                return;
            }
            if (Hit(mx, my, btnRight + 204, sliderY, 62, 26) && currentLayoutMap != null &&
                selectedRegionIndex >= 0 && selectedRegionIndex < currentLayoutMap.Regions.Count)
            {
                requestedSizeMegabytes = currentLayoutMap.Regions[selectedRegionIndex].SizeMegabytes;
                AdjustRequestedSize(0);
                return;
            }

            // Action toolbar at cy + 370 (6 buttons)
            int actY = cy + 370;
            int actW = (pw - 30) / 6;
            if (Hit(mx, my, px, actY, actW, 34))
            {
                if (currentLayoutMap != null && selectedRegionIndex >= 0 && selectedRegionIndex < currentLayoutMap.Regions.Count)
                {
                    DiskRegion r = currentLayoutMap.Regions[selectedRegionIndex];
                    SelectPartitionOperation(r.IsUnallocated
                        ? PartitionOperationKind.CreateInFreeSpace
                        : PartitionOperationKind.UseExistingPartition);
                }
                else
                {
                    SetStatus("Select a partition or free space region first.", Warning);
                }
                return;
            }
            if (Hit(mx, my, px + (actW + 6) * 1, actY, actW, 34)) { TryShrinkOrResizeSelectedRegion(); return; }
            if (Hit(mx, my, px + (actW + 6) * 2, actY, actW, 34)) { SelectPartitionOperation(PartitionOperationKind.DeleteOnly); return; }
            if (Hit(mx, my, px + (actW + 6) * 3, actY, actW, 34)) { SelectPartitionOperation(PartitionOperationKind.FormatFat32Only); return; }
            if (Hit(mx, my, px + (actW + 6) * 4, actY, actW, 34)) { SelectPartitionOperation(PartitionOperationKind.EraseWholeDiskAutomatic); return; }
            if (Hit(mx, my, px + (actW + 6) * 5, actY, actW, 34)) { RunPartitionDryRun(); return; }

            int footerY = cy + ch - 74;
            if (Hit(mx, my, cx + 16, footerY, 130, 36))
            {
                GoToScreen(ScreenSelectDisk);
            }
            else if (Hit(mx, my, cx + 156, footerY, 310, 36))
            {
                ToggleFallbackBootx64Consent();
            }
            else if (Hit(mx, my, cx + cw - 226, footerY, 210, 36))
            {
                OpenEraseConfirmationModal();
            }
        }

        private void HandleEraseModalMouse(int mx, int my, int cx, int cy, int cw, int ch)
        {
            int modalW = 720;
            int modalH = 472;
            int modalX = cx + (cw - modalW) / 2;
            int modalY = cy + (ch - modalH) / 2;
            int btnY = modalY + modalH - 54;

            // Cancel button
            if (Hit(mx, my, modalX + 24, btnY, 180, 40))
            {
                showEraseWarningModal = false;
                Array.Clear(confirmDiskIdChars, 0, confirmDiskIdChars.Length);
                confirmDiskIdLength = 0;
                cachedConfirmDiskIdText = string.Empty;
                SetStatus("Disk erase confirmation cancelled. No changes were made.", Warning);
                return;
            }

            // Erase Disk and Install button
            if (Hit(mx, my, modalX + modalW - 268, btnY, 244, 40))
            {
                TryConfirmEraseModal();
            }
        }

        private void HandleUserSetupMouse(int mx, int my, int cx, int cy, int cw, int ch)
        {
            int fieldX = cx + 240;
            int fieldW = 460;
            int fieldH = 38;

            if (Hit(mx, my, fieldX, cy + 130, fieldW, fieldH))
            {
                activeUserField = 0;
                return;
            }
            if (Hit(mx, my, fieldX, cy + 196, fieldW, fieldH))
            {
                activeUserField = 1;
                return;
            }
            if (Hit(mx, my, fieldX, cy + 262, fieldW, fieldH))
            {
                activeUserField = 2;
                return;
            }
            if (Hit(mx, my, fieldX, cy + 328, fieldW, fieldH))
            {
                activeUserField = 3;
                return;
            }

            int footerY = cy + ch - 52;
            if (Hit(mx, my, cx + 16, footerY, 130, 38))
            {
                GoToScreen(ScreenInstallType);
            }
            else if (Hit(mx, my, cx + cw - 226, footerY, 210, 38))
            {
                TryBeginInstallation();
            }
        }

        private void HandleProgressMouse(int mx, int my, int cx, int cy, int cw, int ch)
        {
            if (!stepTracker.HasFailed)
                return;

            int footerY = cy + ch - 52;
            if (Hit(mx, my, cx + 16, footerY, 180, 38))
            {
                installationStarted = false;
                GoToScreen(ScreenSelectDisk);
            }
            else if (Hit(mx, my, cx + cw - 156, footerY, 140, 38))
            {
                Close();
            }
        }

        private void HandleCompleteMouse(int mx, int my, int cx, int cy, int cw, int ch)
        {
            int btnY = cy + 390;
            int restartX = cx + (cw / 2) - 230;
            int shutdownX = cx + (cw / 2) + 20;

            if (Hit(mx, my, restartX, btnY, 210, 48))
            {
                SystemPower.Reboot("installer-restart-button");
            }
            else if (Hit(mx, my, shutdownX, btnY, 210, 48))
            {
                SystemPower.Shutdown("installer-shutdown-button");
            }
        }

        private void MoveDiskSelection(int delta)
        {
            if (disks.Length == 0)
                return;

            if (selectedDiskIndex < 0)
                selectedDiskIndex = 0;
            else
                selectedDiskIndex = Math.Max(0, Math.Min(disks.Length - 1, selectedDiskIndex + delta));

            if (selectedDiskIndex < diskScrollOffset)
                diskScrollOffset = selectedDiskIndex;
            if (selectedDiskIndex >= diskScrollOffset + MaxVisibleDisks)
                diskScrollOffset = selectedDiskIndex - MaxVisibleDisks + 1;
        }

        private void TryAdvanceFromSelectDisk()
        {
            if (selectedDiskIndex < 0 || selectedDiskIndex >= disks.Length)
            {
                SetStatus("Please select a target disk before continuing.", Warning);
                return;
            }

            DiskCatalogEntry selected = disks[selectedDiskIndex];
            if (!selected.CanInstall)
            {
                SetStatus("Cannot install on " + selected.DiskId + ": " + selected.BlockReason, Danger);
                return;
            }

            GoToScreen(ScreenInstallType);
        }

        private void OpenEraseConfirmationModal()
        {
            if (selectedDiskIndex < 0 || selectedDiskIndex >= disks.Length)
            {
                SetStatus("No target disk selected.", Danger);
                return;
            }

            DiskCatalogEntry selected = disks[selectedDiskIndex];
            if (!selected.CanInstall)
            {
                SetStatus(selected.BlockReason, Danger);
                return;
            }

            RebuildPlanPreview();
            if (currentPlanPreview == null || !currentPlanPreview.IsValid)
            {
                SetStatus(currentPlanPreview != null ? currentPlanPreview.ValidationError : "Select a partition action before continuing.", Danger);
                return;
            }

            Array.Clear(confirmDiskIdChars, 0, confirmDiskIdChars.Length);
            confirmDiskIdLength = 0;
            cachedConfirmDiskIdText = string.Empty;
            showEraseWarningModal = true;
            SetStatus("Review operation plan and type '" + selected.DiskId + "' to confirm.", Warning);
        }

        private void TryConfirmEraseModal()
        {
            if (selectedDiskIndex < 0 || selectedDiskIndex >= disks.Length)
                return;

            DiskCatalogEntry selected = disks[selectedDiskIndex];
            string typed = confirmDiskIdLength > 0 ? new string(confirmDiskIdChars, 0, confirmDiskIdLength) : string.Empty;

            if (!InstallerInputValidator.ValidateDiskConfirmation(selected.DiskId, typed))
            {
                SetStatus("Confirmation mismatch: please type '" + selected.DiskId + "' exactly to proceed.", Danger);
                return;
            }

            if (currentPartitionPlan != null)
                currentPartitionPlan.UserConfirmedDestructiveAction = true;

            showEraseWarningModal = false;

            // Standalone DeleteOnly or FormatFat32Only executes immediately on confirmation and refreshes disk map
            if (currentPartitionPlan != null &&
                (currentPartitionPlan.Operation == PartitionOperationKind.DeleteOnly ||
                 currentPartitionPlan.Operation == PartitionOperationKind.FormatFat32Only))
            {
                bool opOk = DiskFormattingEngine.PrepareDiskFromPartitionPlan(
                    selected.IdentityToken,
                    typed,
                    currentPartitionPlan,
                    dryRun: false,
                    progressCallback: null,
                    out _,
                    out _,
                    out string opErr);
                RefreshHardwareAndDisks();
                RefreshPartitionManagerForSelectedDisk();
                SetStatus(opOk
                    ? "Partition operation completed. Disk layout refreshed."
                    : ("Partition operation failed: " + opErr),
                    opOk ? Good : Danger);
                return;
            }

            GoToScreen(ScreenUserSetup);
            SetStatus("Partition plan confirmed for " + selected.DiskId + ". Configure your user account.", Good);
        }

        private void TryBeginInstallation()
        {
            if (selectedDiskIndex < 0 || selectedDiskIndex >= disks.Length)
            {
                SetStatus("Target disk is no longer selected.", Danger);
                return;
            }

            string username = usernameLength > 0 ? new string(usernameChars, 0, usernameLength).Trim() : string.Empty;
            string hostname = hostnameLength > 0 ? new string(hostnameChars, 0, hostnameLength).Trim() : string.Empty;

            if (!InstallerInputValidator.ValidateUsername(username, out string userErr))
            {
                SetStatus(userErr, Danger);
                activeUserField = 0;
                return;
            }

            if (!InstallerInputValidator.ValidateHostname(hostname, out string hostErr))
            {
                SetStatus(hostErr, Danger);
                activeUserField = 1;
                return;
            }

            if (passwordLength <= 0)
            {
                SetStatus("Password cannot be empty.", Danger);
                activeUserField = 2;
                return;
            }

            if (confirmPasswordLength != passwordLength)
            {
                SetStatus("Password and Confirm Password do not match.", Danger);
                activeUserField = 3;
                return;
            }

            string passCheck = new string(passwordChars, 0, passwordLength);
            string confCheck = new string(confirmPasswordChars, 0, confirmPasswordLength);
            bool matches = Crypto.FixedTimeEquals(passCheck, confCheck);
            bool validPolicy = PasswordPolicy.Validate(passCheck, out string policyErr);
            passCheck = null;
            confCheck = null;

            if (!matches)
            {
                SetStatus("Password and Confirm Password do not match.", Danger);
                activeUserField = 3;
                return;
            }

            if (!validPolicy)
            {
                SetStatus(policyErr, Danger);
                activeUserField = 2;
                return;
            }

            DiskCatalogEntry targetDisk = disks[selectedDiskIndex];
            string typedConfirm = confirmDiskIdLength > 0
                ? new string(confirmDiskIdChars, 0, confirmDiskIdLength)
                : string.Empty;

            var request = new InstallationRequest
            {
                TargetDiskToken = targetDisk.IdentityToken,
                TypedDiskConfirmation = typedConfirm,
                PartitionLayout = chosenLayout,
                DualBootTargetPartitionStartLba = chosenLayout == InstallationPartitionLayout.DualBootAlongsideExistingOs
                    ? chosenDualBootPartitionLba
                    : 0UL,
                CustomPartitionPlan = (currentPartitionPlan != null && currentPartitionPlan.Operation != PartitionOperationKind.None)
                    ? currentPartitionPlan
                    : null,
                AllowOverwriteFallbackBootx64 = allowOverwriteFallbackBootx64,
                ZeroFillHeaderRegion = zeroFillExtendedHeader,
                Username = username,
                Hostname = hostname,
                PasswordBuffer = passwordChars,
                PasswordLength = passwordLength,
                ConfirmPasswordBuffer = confirmPasswordChars,
                ConfirmPasswordLength = confirmPasswordLength
            };

            installedDiskSummary = targetDisk.DiskId + " - " + targetDisk.Model + " (" + targetDisk.FormattedCapacity + ")";
            installedUserSummary = username + "@" + hostname;

            currentScreen = ScreenProgress;
            installationStarted = true;
            stepTracker.Reset();
            SetStatus("Installing ZonderqOS to " + targetDisk.DiskId + "...", Accent);
            GuiManager.PumpFrame();

            bool ok = SystemInstallerEngine.ExecuteInstallation(
                request,
                stepTracker,
                () =>
                {
                    SetStatus(stepTracker.CurrentStepName + " (" + stepTracker.ProgressPercent + "%)", Accent);
                    GuiManager.PumpFrame();
                },
                out string installError);

            ClearSensitiveBuffers();

            if (ok && stepTracker.IsCompleted && !stepTracker.HasFailed)
            {
                currentScreen = ScreenComplete;
                SetStatus("ZonderqOS installation completed and verified.", Good);
                GuiManager.PumpFrame();
            }
            else
            {
                currentScreen = ScreenProgress;
                SetStatus("Installation failed: " + (installError ?? stepTracker.ErrorMessage), Danger);
                GuiManager.PumpFrame();
            }
        }

        private void GoToScreen(int screen)
        {
            currentScreen = screen;
            showEraseWarningModal = false;
            switch (screen)
            {
                case ScreenWelcome:
                    SetStatus("Welcome to ZonderqOS Setup.", Accent);
                    break;
                case ScreenRequirements:
                    RefreshHardwareAndDisks();
                    SetStatus("Review hardware compatibility and detected disks.", Accent);
                    break;
                case ScreenSelectDisk:
                    RefreshHardwareAndDisks();
                    SetStatus("Select the destination disk for ZonderqOS installation.", Accent);
                    break;
                case ScreenInstallType:
                    RefreshPartitionManagerForSelectedDisk();
                    SetStatus("Partition Manager: select a partition or free space, set size, and run Dry Run or Continue.", Accent);
                    break;
                case ScreenUserSetup:
                    SetStatus("Create the primary administrator account and computer name.", Accent);
                    break;
            }
        }

        private void SetStatus(string msg, Color color)
        {
            statusMessage = string.IsNullOrEmpty(msg) ? "Ready" : msg;
            statusColor = color;
        }

        public override void Render(Canvas canvas)
        {
            if (!IsRunning || Window == null || !Window.Visible || Window.IsMinimized)
                return;

            Window.Render(canvas);

            int cx = Window.X + 16;
            int cy = Window.Y + 46;
            int cw = Window.Width - 32;
            int ch = Window.Height - 62;

            canvas.DrawFilledRectangle(Surface, Window.X + 1, Window.Y + 39, Window.Width - 2, Window.Height - 40);

            RenderStepHeaderBar(canvas, cx, cy, cw);

            switch (currentScreen)
            {
                case ScreenWelcome:
                    RenderWelcomeScreen(canvas, cx, cy, cw, ch);
                    break;
                case ScreenRequirements:
                    RenderRequirementsScreen(canvas, cx, cy, cw, ch);
                    break;
                case ScreenSelectDisk:
                    RenderSelectDiskScreen(canvas, cx, cy, cw, ch);
                    break;
                case ScreenInstallType:
                    RenderInstallTypeScreen(canvas, cx, cy, cw, ch);
                    break;
                case ScreenUserSetup:
                    RenderUserSetupScreen(canvas, cx, cy, cw, ch);
                    break;
                case ScreenProgress:
                    RenderProgressScreen(canvas, cx, cy, cw, ch);
                    break;
                case ScreenComplete:
                    RenderCompleteScreen(canvas, cx, cy, cw, ch);
                    break;
            }

            if (showEraseWarningModal)
            {
                RenderEraseWarningModal(canvas, cx, cy, cw, ch);
            }

            RenderStatusBar(canvas, cx, cy + ch - 8, cw);
        }

        private void RenderStepHeaderBar(Canvas canvas, int cx, int cy, int cw)
        {
            canvas.DrawFilledRectangle(HeaderBg, cx, cy, cw, 50);
            canvas.DrawRectangle(Border, cx, cy, cw, 50);
            canvas.DrawFilledRectangle(Accent, cx, cy, 4, 50);

            int stepW = (cw - 24) / StepLabels.Length;
            for (int i = 0; i < StepLabels.Length; i++)
            {
                int sx = cx + 12 + i * stepW;
                bool active = i == currentScreen;
                bool done = i < currentScreen || (currentScreen == ScreenComplete && i == ScreenComplete);
                Color badgeBg = active ? PanelSelected : done ? Color.FromArgb(24, 52, 40) : Panel;
                Color badgeBorder = active ? Accent : done ? Good : Border;
                Color textCol = active ? TextColor : done ? Good : Muted;

                canvas.DrawFilledRectangle(badgeBg, sx, cy + 10, stepW - 6, 30);
                canvas.DrawRectangle(badgeBorder, sx, cy + 10, stepW - 6, 30);
                SmallTextRenderer.DrawCentered(canvas, StepLabels[i], sx + 2, cy + 18, stepW - 10, textCol);
            }
        }

        private void RenderWelcomeScreen(Canvas canvas, int cx, int cy, int cw, int ch)
        {
            int boxX = cx + 24;
            int boxY = cy + 68;
            int boxW = cw - 48;

            canvas.DrawFilledRectangle(Panel, boxX, boxY, boxW, 130);
            canvas.DrawRectangle(Border, boxX, boxY, boxW, 130);
            canvas.DrawFilledRectangle(Accent, boxX, boxY, 4, 130);

            IconManager.DrawScaled(canvas, IconType.Start, boxX + 24, boxY + 26, 48, 48);
            SmallTextRenderer.Draw(canvas, "Welcome to ZonderqOS Setup", boxX + 90, boxY + 24, TextColor);
            SmallTextRenderer.Draw(canvas,
                "This wizard automates disk partitioning, FAT32 formatting, system file installation,",
                boxX + 90, boxY + 52, Muted);
            SmallTextRenderer.Draw(canvas,
                "A/B dual-slot configuration, and Limine + BootGuard bootloader setup.",
                boxX + 90, boxY + 74, Muted);
            SmallTextRenderer.Draw(canvas,
                Disk.IsLiveSession
                    ? "LIVE RAM ENVIRONMENT ACTIVE: No physical disk is modified until you confirm installation."
                    : "SYSTEM SESSION ACTIVE: You can install ZonderqOS onto an additional unmounted disk.",
                boxX + 90, boxY + 100, Good);

            // Version info card
            int infoY = boxY + 148;
            canvas.DrawFilledRectangle(PanelAlt, boxX, infoY, boxW, 118);
            canvas.DrawRectangle(Border, boxX, infoY, boxW, 118);
            SmallTextRenderer.Draw(canvas, "SYSTEM RELEASE INFORMATION", boxX + 20, infoY + 14, Accent);
            // Same product version as About/desktop badge; cached string, no per-frame concatenation.
            SmallTextRenderer.Draw(canvas, "Operating System:  ", boxX + 20, infoY + 38, TextColor);
            SmallTextRenderer.Draw(canvas, KernelBuildInfo.GetBuildBadge(), boxX + 20 + SmallTextRenderer.Width("Operating System:  "), infoY + 38, TextColor);
            SmallTextRenderer.Draw(canvas, "Kernel Engine:     Cosmos Kernel Gen3 " + ZonderqOS.SystemCore.KernelBuildInfo.CosmosSdkVersion + " NativeAOT (" + cpuArchText + ")", boxX + 20, infoY + 60, TextColor);
            SmallTextRenderer.Draw(canvas, "Boot Architecture: Limine v10 UEFI/BIOS + ZonderqOS EFI BootGuard (A/B Slot A & B)", boxX + 20, infoY + 82, TextColor);

            // Two main buttons: Install ZonderqOS / Try ZonderqOS without installing
            int btnY = cy + 360;
            int btnW = 290;
            int btnH = 54;
            DrawButton(canvas, cx + 60, btnY, btnW, btnH, "Install ZonderqOS", "Start guided disk installation", Accent, true);
            DrawButton(canvas, cx + 380, btnY, btnW, btnH, "Try ZonderqOS without installing", "Continue in Live desktop mode", Good, false);
        }

        private void RenderRequirementsScreen(Canvas canvas, int cx, int cy, int cw, int ch)
        {
            int boxX = cx + 20;
            int boxY = cy + 66;
            int boxW = cw - 40;

            SmallTextRenderer.Draw(canvas, "SYSTEM REQUIREMENTS & HARDWARE COMPATIBILITY", boxX, boxY, TextColor);
            SmallTextRenderer.Draw(canvas, "Verified hardware profile detected by the ZonderqOS kernel:", boxX, boxY + 20, Muted);

            int rowY = boxY + 50;
            int rowH = 54;
            int gap = 10;

            DrawRequirementRow(canvas, boxX, rowY, boxW, rowH, "CPU Architecture", cpuArchText + "  |  " + cpuBrandText, "SUPPORTED", Good);
            rowY += rowH + gap;
            DrawRequirementRow(canvas, boxX, rowY, boxW, rowH, "Available Memory (RAM)", ramText, "PASS", Good);
            rowY += rowH + gap;
            DrawRequirementRow(canvas, boxX, rowY, boxW, rowH, "BIOS / UEFI Firmware Mode", firmwareModeText, "DETECTED", Accent);
            rowY += rowH + gap;
            DrawRequirementRow(canvas, boxX, rowY, boxW, rowH, "Available Storage Disks", disksSummaryText,
                hardwareCompatible ? "READY" : "NO TARGET", hardwareCompatible ? Good : Warning);
            rowY += rowH + gap;
            DrawRequirementRow(canvas, boxX, rowY, boxW, rowH, "Hardware Compatibility", compatibilityText,
                hardwareCompatible ? "COMPATIBLE" : "CHECK DISK", hardwareCompatible ? Good : Warning);

            int footerY = cy + ch - 52;
            DrawButton(canvas, cx + 16, footerY, 130, 38, "Back", null, Muted, false);
            DrawButton(canvas, cx + 160, footerY, 170, 38, "Refresh (F5)", null, Accent, false);
            DrawButton(canvas, cx + cw - 176, footerY, 160, 38, "Next", null, Accent, true);
        }

        private void DrawRequirementRow(Canvas canvas, int x, int y, int w, int h, string label, string val, string badge, Color badgeCol)
        {
            canvas.DrawFilledRectangle(Panel, x, y, w, h);
            canvas.DrawRectangle(Border, x, y, w, h);
            canvas.DrawFilledRectangle(badgeCol, x, y, 4, h);
            SmallTextRenderer.Draw(canvas, label, x + 18, y + 12, Muted);
            SmallTextRenderer.DrawClipped(canvas, val ?? "Unknown", x + 18, y + 32, w - 180, TextColor);

            int bx = x + w - 140;
            canvas.DrawFilledRectangle(PanelAlt, bx, y + 13, 124, 28);
            canvas.DrawRectangle(badgeCol, bx, y + 13, 124, 28);
            SmallTextRenderer.DrawCentered(canvas, badge, bx + 4, y + 21, 116, badgeCol);
        }

        private void RenderSelectDiskScreen(Canvas canvas, int cx, int cy, int cw, int ch)
        {
            SmallTextRenderer.Draw(canvas, "SELECT INSTALLATION DISK", cx + 16, cy + 64, TextColor);
            SmallTextRenderer.Draw(canvas,
                "Select the physical disk where ZonderqOS will be installed. Protected boot/system media cannot be formatted.",
                cx + 16, cy + 82, Muted);

            int listX = cx + 16;
            int listY = cy + 104;
            int listW = 540;
            int rowH = 74;
            int rowGap = 8;

            if (disks.Length == 0)
            {
                canvas.DrawFilledRectangle(Panel, listX, listY, listW, 180);
                canvas.DrawRectangle(Border, listX, listY, listW, 180);
                SmallTextRenderer.Draw(canvas, "NO PHYSICAL DISKS DETECTED", listX + 20, listY + 30, Warning);
                SmallTextRenderer.Draw(canvas, "Attach a virtual or physical SATA/AHCI, NVMe, VirtIO or USB disk", listX + 20, listY + 56, Muted);
                SmallTextRenderer.Draw(canvas, "and press F5 to rescan.", listX + 20, listY + 76, Muted);
            }
            else
            {
                for (int row = 0; row < MaxVisibleDisks; row++)
                {
                    int idx = diskScrollOffset + row;
                    if (idx >= disks.Length)
                        break;

                    DiskCatalogEntry d = disks[idx];
                    int ry = listY + row * (rowH + rowGap);
                    bool sel = idx == selectedDiskIndex;
                    Color bg = sel ? PanelSelected : Panel;
                    Color borderCol = sel ? Accent : (d.CanInstall ? Border : Warning);

                    canvas.DrawFilledRectangle(bg, listX, ry, listW, rowH);
                    canvas.DrawRectangle(borderCol, listX, ry, listW, rowH);
                    canvas.DrawFilledRectangle(d.CanInstall ? Good : Warning, listX, ry, 4, rowH);

                    IconManager.DrawScaled(canvas, IconType.DiskManager, listX + 14, ry + 16, 28, 28);
                    SmallTextRenderer.DrawClipped(canvas,
                        d.DiskId + "  |  " + d.Model + "  (" + d.FormattedCapacity + ")",
                        listX + 52, ry + 12, listW - 190, TextColor);
                    SmallTextRenderer.DrawClipped(canvas,
                        "Bus: " + d.InterfaceType + "  |  Dev: " + d.DeviceName + "  |  Table: " + d.PartitionTableType,
                        listX + 52, ry + 32, listW - 64, Muted);
                    SmallTextRenderer.DrawClipped(canvas,
                        "FS: " + d.FilesystemsSummary + "  |  Data: " + (d.HasExistingData ? "Existing Data" : "Empty"),
                        listX + 52, ry + 50, listW - 64, d.HasExistingData ? Warning : Good);

                    string statusBadge = d.IsInstallationMedia ? "INSTALL MEDIA"
                        : d.IsActiveSystemDisk ? "SYSTEM DISK"
                        : d.CanInstall ? "AVAILABLE" : "PROTECTED";
                    Color badgeCol = d.CanInstall ? Good : Warning;
                    canvas.DrawFilledRectangle(PanelAlt, listX + listW - 128, ry + 8, 118, 22);
                    canvas.DrawRectangle(badgeCol, listX + listW - 128, ry + 8, 118, 22);
                    SmallTextRenderer.DrawCentered(canvas, statusBadge, listX + listW - 126, ry + 13, 114, badgeCol);
                }
            }

            // Right details panel showing all required fields explicitly
            int detX = listX + listW + 14;
            int detW = cw - listW - 46;
            int detH = 322;
            canvas.DrawFilledRectangle(Panel, detX, listY, detW, detH);
            canvas.DrawRectangle(Border, detX, listY, detW, detH);
            SmallTextRenderer.Draw(canvas, "SELECTED DISK DETAILS", detX + 14, listY + 14, Accent);
            canvas.DrawLine(Border, detX + 14, listY + 34, detX + detW - 14, listY + 34);

            if (selectedDiskIndex >= 0 && selectedDiskIndex < disks.Length)
            {
                DiskCatalogEntry d = disks[selectedDiskIndex];
                int dy = listY + 46;
                int step = 28;
                DrawDetailPair(canvas, detX + 14, dy, detW - 28, "Disk ID:", d.DiskId + " (" + d.DeviceName + ")", TextColor);
                dy += step;
                DrawDetailPair(canvas, detX + 14, dy, detW - 28, "Model:", d.Model, TextColor);
                dy += step;
                DrawDetailPair(canvas, detX + 14, dy, detW - 28, "Capacity:", d.FormattedCapacity, TextColor);
                dy += step;
                DrawDetailPair(canvas, detX + 14, dy, detW - 28, "Interface:", d.InterfaceType, TextColor);
                dy += step;
                DrawDetailPair(canvas, detX + 14, dy, detW - 28, "Partitions:", d.PartitionsSummary, TextColor);
                dy += step;
                DrawDetailPair(canvas, detX + 14, dy, detW - 28, "Filesystems:", d.FilesystemsSummary, TextColor);
                dy += step;
                DrawDetailPair(canvas, detX + 14, dy, detW - 28, "Existing Data:", d.HasExistingData ? "Yes (Will be erased)" : "No (Empty disk)",
                    d.HasExistingData ? Warning : Good);
                dy += step;
                DrawDetailPair(canvas, detX + 14, dy, detW - 28, "Install Media:", d.IsInstallationMedia ? "Yes (Protected)" : "No",
                    d.IsInstallationMedia ? Warning : Good);
                dy += step;
                DrawDetailPair(canvas, detX + 14, dy, detW - 28, "Eligibility:",
                    d.CanInstall ? "Eligible target disk" : d.BlockReason,
                    d.CanInstall ? Good : Danger);
            }
            else
            {
                SmallTextRenderer.Draw(canvas, "Click a disk on the left to inspect", detX + 14, listY + 60, Muted);
                SmallTextRenderer.Draw(canvas, "its partitions, filesystems, and", detX + 14, listY + 80, Muted);
                SmallTextRenderer.Draw(canvas, "installation eligibility.", detX + 14, listY + 100, Muted);
            }

            int footerY = cy + ch - 52;
            DrawButton(canvas, cx + 16, footerY, 130, 38, "Back", null, Muted, false);
            DrawButton(canvas, cx + 160, footerY, 170, 38, "Rescan (F5)", null, Accent, false);
            bool canNext = selectedDiskIndex >= 0 && selectedDiskIndex < disks.Length && disks[selectedDiskIndex].CanInstall;
            DrawButton(canvas, cx + cw - 176, footerY, 160, 38, "Next", null, canNext ? Accent : Muted, canNext);
        }

        private void DrawDetailPair(Canvas canvas, int x, int y, int w, string label, string val, Color valCol)
        {
            SmallTextRenderer.Draw(canvas, label, x, y, Muted);
            SmallTextRenderer.DrawClipped(canvas, string.IsNullOrWhiteSpace(val) ? "Unknown" : val, x + 108, y, Math.Max(40, w - 110), valCol);
        }

        private static Color RegionColor(DiskRegion r)
        {
            if (r == null || r.IsUnallocated) return Color.FromArgb(64, 76, 90);
            if (r.IsTargetZonderq) return Color.FromArgb(46, 184, 114);
            if (r.IsEfiSystem) return Color.FromArgb(52, 132, 224);
            if (r.IsLinuxSwap) return Color.FromArgb(224, 162, 54);
            if (r.IsForeignOs && (r.Filesystem ?? string.Empty).StartsWith("EXT", StringComparison.OrdinalIgnoreCase))
                return Color.FromArgb(132, 92, 214);
            if (r.IsForeignOs) return Color.FromArgb(48, 172, 194);
            return Color.FromArgb(88, 128, 168);
        }

        private void RenderDiskMapBar(Canvas canvas, int x, int y, int w, int h, string label, List<DiskRegion> regions, ulong totalMb)
        {
            ModernFontAtlas.DrawText(canvas, label, x, y + 3, ModernFontSize.Small, Muted, Surface);
            int barX = x + 108;
            int barW = Math.Max(40, w - 108);
            UiPainter.RoundedPanel(canvas, barX, y, barW, h, 4, PanelAlt, Border);

            if (regions == null || regions.Count == 0 || totalMb == 0)
            {
                ModernFontAtlas.DrawTextCentered(canvas, "No layout", barX, y + 4, barW, ModernFontSize.Small, Muted, PanelAlt);
                return;
            }

            int curX = barX + 2;
            int availW = barW - 4;
            int innerH = h - 4;
            for (int i = 0; i < regions.Count; i++)
            {
                DiskRegion r = regions[i];
                int segW = (i == regions.Count - 1)
                    ? Math.Max(8, (barX + barW - 2) - curX)
                    : Math.Max(14, (int)((r.SizeMegabytes * (ulong)availW) / Math.Max(1UL, totalMb)));
                if (curX + segW > barX + barW - 2)
                    segW = Math.Max(1, (barX + barW - 2) - curX);
                if (segW <= 0)
                    break;

                Color segCol = RegionColor(r);
                canvas.DrawFilledRectangle(segCol, curX, y + 2, segW - 1, innerH);
                if (segW >= 54)
                {
                    string tag = r.IsUnallocated ? "Free"
                        : r.IsTargetZonderq ? "ZonderqOS"
                        : r.IsEfiSystem ? "ESP"
                        : r.IsLinuxSwap ? "Swap"
                        : r.Filesystem;
                    ModernFontAtlas.DrawTextClipped(canvas, tag + " " + PartitionManagerEngine.FormatSize(r.SizeMegabytes),
                        curX + 4, y + 4, segW - 8, ModernFontSize.Small, Color.White, segCol);
                }
                curX += segW;
            }
        }

        private void RenderInstallTypeScreen(Canvas canvas, int cx, int cy, int cw, int ch)
        {
            int px = cx + 16;
            int pw = cw - 32;

            DiskCatalogEntry d = (selectedDiskIndex >= 0 && selectedDiskIndex < disks.Length)
                ? disks[selectedDiskIndex]
                : null;
            string header = d != null
                ? ("PARTITION MANAGER - " + d.DiskId + " (" + d.Model + ", " + d.FormattedCapacity + ", " + d.PartitionTableType + ")")
                : "PARTITION MANAGER";
            ModernFontAtlas.DrawTextClipped(canvas, header, px, cy + 56, pw, ModernFontSize.Subheading, TextColor, Surface);

            // Visual Disk Layout Bars: BEFORE & AFTER (Live Preview)
            ulong totalMb = currentLayoutMap != null && currentLayoutMap.TotalMegabytes > 0
                ? currentLayoutMap.TotalMegabytes
                : (d != null ? d.SizeMegabytes : 1UL);
            RenderDiskMapBar(canvas, px, cy + 84, pw, 22, "BEFORE:",
                currentLayoutMap != null ? currentLayoutMap.Regions : null, totalMb);
            RenderDiskMapBar(canvas, px, cy + 112, pw, 22, "AFTER (PLAN):",
                currentPlanPreview != null && currentPlanPreview.AfterRegions.Count > 0
                    ? currentPlanPreview.AfterRegions
                    : (currentLayoutMap != null ? currentLayoutMap.Regions : null), totalMb);

            // Legend + Table Header
            ModernFontAtlas.DrawTextClipped(canvas,
                "Choose a partition or free space (Up/Down), set GiB size (Left/Right/Slider), Dry Run (D), Shrink check (R).",
                px, cy + 140, pw, ModernFontSize.Small, Muted, Surface);

            int hdrY = cy + 158;
            canvas.DrawFilledRectangle(PanelAlt, px, hdrY, pw, 20);
            canvas.DrawRectangle(Border, px, hdrY, pw, 20);
            ModernFontAtlas.DrawText(canvas, "#", px + 8, hdrY + 3, ModernFontSize.Small, Muted, PanelAlt);
            ModernFontAtlas.DrawText(canvas, "TYPE", px + 44, hdrY + 3, ModernFontSize.Small, Muted, PanelAlt);
            ModernFontAtlas.DrawText(canvas, "FILESYSTEM", px + 210, hdrY + 3, ModernFontSize.Small, Muted, PanelAlt);
            ModernFontAtlas.DrawText(canvas, "SIZE / FREE", px + 340, hdrY + 3, ModernFontSize.Small, Muted, PanelAlt);
            ModernFontAtlas.DrawText(canvas, "STATUS", px + 530, hdrY + 3, ModernFontSize.Small, Muted, PanelAlt);

            // Partition & Unallocated Space Table (5 visible rows)
            int tableY = cy + 178;
            int rowH = 28;
            canvas.DrawFilledRectangle(Panel, px, tableY, pw, rowH * 5);
            canvas.DrawRectangle(Border, px, tableY, pw, rowH * 5);

            if (currentLayoutMap != null && currentLayoutMap.Regions.Count > 0)
            {
                for (int row = 0; row < 5; row++)
                {
                    int idx = regionScrollOffset + row;
                    if (idx >= currentLayoutMap.Regions.Count)
                        break;
                    DiskRegion r = currentLayoutMap.Regions[idx];
                    int ry = tableY + row * rowH;
                    bool sel = idx == selectedRegionIndex;
                    Color rowBg = sel ? PanelSelected : ((row & 1) == 0 ? Panel : PanelAlt);
                    canvas.DrawFilledRectangle(rowBg, px + 1, ry + 1, pw - 2, rowH - 2);
                    canvas.DrawFilledRectangle(RegionColor(r), px + 1, ry + 1, 4, rowH - 2);
                    if (sel)
                        canvas.DrawRectangle(Accent, px + 1, ry + 1, pw - 2, rowH - 2);

                    string numText = r.IsUnallocated ? "FREE" : ("P" + r.PartitionNumber);
                    string sizeText = PartitionManagerEngine.FormatSize(r.SizeMegabytes);
                    if (r.HasFreeSpaceInfo)
                        sizeText += " (" + PartitionManagerEngine.FormatSize(r.FreeMegabytes) + " free)";
                    Color stCol = r.IsEfiSystem || r.IsMounted ? Warning
                        : r.IsUnallocated ? Good
                        : r.IsLinuxSwap ? Accent
                        : Muted;

                    ModernFontAtlas.DrawText(canvas, numText, px + 8, ry + 7, ModernFontSize.Small, TextColor, rowBg);
                    ModernFontAtlas.DrawTextClipped(canvas, r.PartitionType, px + 44, ry + 7, 160, ModernFontSize.Small, TextColor, rowBg);
                    ModernFontAtlas.DrawTextClipped(canvas, r.Filesystem, px + 210, ry + 7, 124, ModernFontSize.Small, TextColor, rowBg);
                    ModernFontAtlas.DrawTextClipped(canvas, sizeText, px + 340, ry + 7, 184, ModernFontSize.Small, TextColor, rowBg);
                    ModernFontAtlas.DrawTextClipped(canvas, r.Status, px + 530, ry + 7, Math.Max(40, pw - 540), ModernFontSize.Small, stCol, rowBg);
                }
            }
            else
            {
                ModernFontAtlas.DrawText(canvas, "No partitions or usable regions detected.", px + 16, tableY + 20, ModernFontSize.Body, Warning, Panel);
            }

            // Size Slider & +/- GiB Controls
            int sliderY = cy + 332;
            ulong maxMb = (currentLayoutMap != null && selectedRegionIndex >= 0 && selectedRegionIndex < currentLayoutMap.Regions.Count)
                ? currentLayoutMap.Regions[selectedRegionIndex].SizeMegabytes
                : 0UL;
            string sizeLabel = maxMb >= PartitionManagerEngine.MinZonderqMegabytes
                ? ("Size: " + PartitionManagerEngine.FormatSize(requestedSizeMegabytes))
                : "Size: N/A";
            ModernFontAtlas.DrawTextClipped(canvas, sizeLabel, px, sliderY + 5, 134, ModernFontSize.Body, TextColor, Surface);

            int trackX = px + 140;
            int trackW = pw - 420;
            if (trackW > 60)
            {
                UiPainter.RoundedPanel(canvas, trackX, sliderY + 7, trackW, 12, 4, PanelAlt, Border);
                if (maxMb >= PartitionManagerEngine.MinZonderqMegabytes)
                {
                    ulong range = Math.Max(1UL, maxMb - PartitionManagerEngine.MinZonderqMegabytes);
                    ulong clamped = Math.Max(PartitionManagerEngine.MinZonderqMegabytes, Math.Min(maxMb, requestedSizeMegabytes));
                    int fillW = (int)(((clamped - PartitionManagerEngine.MinZonderqMegabytes) * (ulong)(trackW - 4)) / range);
                    if (fillW > 0)
                        canvas.DrawFilledRectangle(Accent, trackX + 2, sliderY + 9, fillW, 8);
                    int knobX = trackX + Math.Max(0, Math.Min(trackW - 10, fillW));
                    UiPainter.RoundedFill(canvas, knobX, sliderY + 3, 10, 20, 3, Accent);
                }
            }

            int btnRight = px + pw - 266;
            DrawButton(canvas, btnRight, sliderY, 62, 26, "-1 GiB", null, Accent, false);
            DrawButton(canvas, btnRight + 68, sliderY, 62, 26, "+1 GiB", null, Accent, false);
            DrawButton(canvas, btnRight + 136, sliderY, 62, 26, "Min", null, Muted, false);
            DrawButton(canvas, btnRight + 204, sliderY, 62, 26, "Max", null, Muted, false);

            // Action Toolbar (6 buttons)
            int actY = cy + 370;
            int actW = (pw - 30) / 6;
            bool isUse = currentPartitionPlan != null &&
                         (currentPartitionPlan.Operation == PartitionOperationKind.CreateInFreeSpace ||
                          currentPartitionPlan.Operation == PartitionOperationKind.UseExistingPartition);
            bool isResize = currentPartitionPlan != null && currentPartitionPlan.Operation == PartitionOperationKind.DeleteAndCreateCustomSize;
            bool isDel = currentPartitionPlan != null && currentPartitionPlan.Operation == PartitionOperationKind.DeleteOnly;
            bool isFmt = currentPartitionPlan != null && currentPartitionPlan.Operation == PartitionOperationKind.FormatFat32Only;
            bool isErase = currentPartitionPlan != null && currentPartitionPlan.Operation == PartitionOperationKind.EraseWholeDiskAutomatic;

            DrawButton(canvas, px, actY, actW, 34, "Use / Create", null, Good, isUse);
            DrawButton(canvas, px + (actW + 6) * 1, actY, actW, 34, "Shrink / Resize", null, Accent, isResize);
            DrawButton(canvas, px + (actW + 6) * 2, actY, actW, 34, "Delete Part", null, Warning, isDel);
            DrawButton(canvas, px + (actW + 6) * 3, actY, actW, 34, "Format FAT32", null, Warning, isFmt);
            DrawButton(canvas, px + (actW + 6) * 4, actY, actW, 34, "Erase Disk", null, Danger, isErase);
            DrawButton(canvas, px + (actW + 6) * 5, actY, actW, 34, "Dry Run (0W)", null, lastDryRunPassed ? Good : Accent, lastDryRunPassed);

            // Live Plan & Boot Impact Summary Box
            int sumY = cy + 412;
            UiPainter.RoundedPanel(canvas, px, sumY, pw, 62, 6, PanelAlt, Border);
            if (currentPlanPreview != null && currentPlanPreview.IsValid)
            {
                string opLine = currentPlanPreview.OperationsSummary.Count > 0
                    ? currentPlanPreview.OperationsSummary[0]
                    : "Plan ready.";
                ModernFontAtlas.DrawTextClipped(canvas, "PLAN: " + opLine, px + 12, sumY + 8, pw - 24, ModernFontSize.Small, TextColor, PanelAlt);
                ModernFontAtlas.DrawTextClipped(canvas, "BOOT: " + currentPlanPreview.BootImpactSummary, px + 12, sumY + 26, pw - 24, ModernFontSize.Small, Accent, PanelAlt);
                string warnLine = !string.IsNullOrEmpty(lastDryRunSummary)
                    ? lastDryRunSummary
                    : (currentPlanPreview.DataLossWarnings.Count > 0 ? currentPlanPreview.DataLossWarnings[0] : "No existing OS data will be modified.");
                Color warnCol = !string.IsNullOrEmpty(lastDryRunSummary) ? (lastDryRunPassed ? Good : Danger)
                    : (currentPlanPreview.IsDestructive ? Warning : Good);
                ModernFontAtlas.DrawTextClipped(canvas, warnLine, px + 12, sumY + 44, pw - 24, ModernFontSize.Small, warnCol, PanelAlt);
            }
            else
            {
                string hint = currentPlanPreview != null && !string.IsNullOrEmpty(currentPlanPreview.ValidationError)
                    ? currentPlanPreview.ValidationError
                    : "Select a disk region above and choose an action (no partition is auto-selected).";
                ModernFontAtlas.DrawTextClipped(canvas, hint, px + 12, sumY + 12, pw - 24, ModernFontSize.Small, Warning, PanelAlt);
                ModernFontAtlas.DrawTextClipped(canvas,
                    "Option: Erase Disk and Install ZonderqOS is available via 'Erase Disk' button with explicit confirmation.",
                    px + 12, sumY + 34, pw - 24, ModernFontSize.Small, Muted, PanelAlt);
            }

            int footerY = cy + ch - 74;
            DrawButton(canvas, cx + 16, footerY, 130, 36, "Back", null, Muted, false);
            string bootx64Btn = allowOverwriteFallbackBootx64
                ? "[X] Update /EFI/BOOT/BOOTX64.EFI (B)"
                : "[ ] Preserve /EFI/BOOT/BOOTX64.EFI (B)";
            DrawButton(canvas, cx + 156, footerY, 310, 36, bootx64Btn, null,
                allowOverwriteFallbackBootx64 ? Warning : Good, allowOverwriteFallbackBootx64);
            bool canContinue = currentPlanPreview != null && currentPlanPreview.IsValid;
            DrawButton(canvas, cx + cw - 226, footerY, 210, 36, "Review & Confirm", null, canContinue ? Warning : Muted, canContinue);
        }

        private void RenderEraseWarningModal(Canvas canvas, int cx, int cy, int cw, int ch)
        {
            int modalW = 720;
            int modalH = 472;
            int modalX = cx + (cw - modalW) / 2;
            int modalY = cy + (ch - modalH) / 2;

            bool fullErase = currentPartitionPlan != null &&
                             currentPartitionPlan.Operation == PartitionOperationKind.EraseWholeDiskAutomatic;
            Color hdrCol = fullErase || (currentPlanPreview != null && currentPlanPreview.IsDestructive) ? Danger : Accent;

            canvas.DrawFilledRectangle(DangerBg, modalX, modalY, modalW, modalH);
            canvas.DrawRectangle(hdrCol, modalX, modalY, modalW, modalH);
            canvas.DrawFilledRectangle(hdrCol, modalX, modalY, modalW, 38);

            string modalTitle = fullErase
                ? "WARNING: ALL DATA WILL BE DELETED (Erase Disk and Install ZonderqOS)"
                : "EXACT CHANGE PLAN & BOOTLOADER IMPACT — CONFIRM BEFORE WRITE";
            ModernFontAtlas.DrawTextClipped(canvas, modalTitle, modalX + 18, modalY + 10, modalW - 36, ModernFontSize.Body, Color.White, hdrCol);

            DiskCatalogEntry d = (selectedDiskIndex >= 0 && selectedDiskIndex < disks.Length)
                ? disks[selectedDiskIndex]
                : null;

            int ty = modalY + 46;
            if (d != null)
            {
                string warnSub = fullErase
                    ? "You are about to erase the selected disk. This action cannot be undone."
                    : ("Target Disk: " + d.DiskId + " (" + d.Model + ", " + d.FormattedCapacity + ", " + d.PartitionTableType + ")");
                ModernFontAtlas.DrawTextClipped(canvas, warnSub, modalX + 22, ty, modalW - 44, ModernFontSize.Body, Warning, DangerBg);
            }

            ty += 24;
            canvas.DrawFilledRectangle(Panel, modalX + 22, ty, modalW - 44, 212);
            canvas.DrawRectangle(Border, modalX + 22, ty, modalW - 44, 212);
            int ly = ty + 8;
            if (currentPlanPreview != null)
            {
                for (int i = 0; i < currentPlanPreview.OperationsSummary.Count && i < 4; i++)
                {
                    ModernFontAtlas.DrawTextClipped(canvas, currentPlanPreview.OperationsSummary[i],
                        modalX + 34, ly, modalW - 68, ModernFontSize.Small, TextColor, Panel);
                    ly += 18;
                }
                for (int i = 0; i < currentPlanPreview.EfiAndBootPlanDetails.Count && i < 4; i++)
                {
                    ModernFontAtlas.DrawTextClipped(canvas, "EFI: " + currentPlanPreview.EfiAndBootPlanDetails[i],
                        modalX + 34, ly, modalW - 68, ModernFontSize.Small, Accent, Panel);
                    ly += 18;
                }
                for (int i = 0; i < currentPlanPreview.DataLossWarnings.Count && i < 2; i++)
                {
                    ModernFontAtlas.DrawTextClipped(canvas, "DATA: " + currentPlanPreview.DataLossWarnings[i],
                        modalX + 34, ly, modalW - 68, ModernFontSize.Small, Warning, Panel);
                    ly += 18;
                }
                ModernFontAtlas.DrawTextClipped(canvas, "BOOT: " + currentPlanPreview.BootImpactSummary,
                    modalX + 34, ly, modalW - 68, ModernFontSize.Small, Good, Panel);
            }

            ty += 224;
            string expectedId = d != null ? d.DiskId : "DISK-0";
            ModernFontAtlas.DrawTextClipped(canvas,
                "Type '" + expectedId + "' below to explicitly confirm this disk operation:",
                modalX + 22, ty, modalW - 44, ModernFontSize.Body, TextColor, DangerBg);

            int inputY = ty + 24;
            canvas.DrawFilledRectangle(Surface, modalX + 22, inputY, 320, 36);
            canvas.DrawRectangle(Accent, modalX + 22, inputY, 320, 36);
            string typed = cachedConfirmDiskIdText;
            ModernFontAtlas.DrawText(canvas, typed + "_", modalX + 34, inputY + 10, ModernFontSize.Body, TextColor, Surface);

            bool confirmed = d != null && InstallerInputValidator.ValidateDiskConfirmation(d.DiskId, typed);
            int btnY = modalY + modalH - 54;
            DrawButton(canvas, modalX + 24, btnY, 180, 40, "Cancel", null, Muted, false);
            string confirmLabel = fullErase ? "Erase Disk and Install" : "Confirm & Continue";
            DrawButton(canvas, modalX + modalW - 268, btnY, 244, 40, confirmLabel, null,
                confirmed ? hdrCol : Muted, confirmed);
        }

        private void RenderUserSetupScreen(Canvas canvas, int cx, int cy, int cw, int ch)
        {
            SmallTextRenderer.Draw(canvas, "USER ACCOUNT & COMPUTER SETUP", cx + 24, cy + 66, TextColor);
            SmallTextRenderer.Draw(canvas,
                "Create your user account. Credentials are hashed with PBKDF2-HMAC-SHA256 (never stored in plaintext).",
                cx + 24, cy + 84, Muted);

            int labelX = cx + 40;
            int fieldX = cx + 240;
            int fieldW = 460;
            int fieldH = 38;

            DrawInputField(canvas, labelX, fieldX, cy + 130, fieldW, fieldH, "Username:", cachedUsernameText, activeUserField == 0, "e.g. alice (letters, digits, _, -)");
            DrawInputField(canvas, labelX, fieldX, cy + 196, fieldW, fieldH, "Computer Name:", cachedHostnameText, activeUserField == 1, "e.g. zonderq-pc");
            DrawMaskedInputField(canvas, labelX, fieldX, cy + 262, fieldW, fieldH, "Password:", passwordLength, activeUserField == 2, "Minimum 8 characters (letters + digits)");
            DrawMaskedInputField(canvas, labelX, fieldX, cy + 328, fieldW, fieldH, "Confirm Password:", confirmPasswordLength, activeUserField == 3, "Re-enter the same password");

            int footerY = cy + ch - 52;
            DrawButton(canvas, cx + 16, footerY, 130, 38, "Back", null, Muted, false);
            DrawButton(canvas, cx + cw - 226, footerY, 210, 38, "Install Now", null, Good, true);
        }

        private void DrawInputField(Canvas canvas, int labelX, int fieldX, int y, int w, int h,
            string label, string value, bool focused, string hint)
        {
            SmallTextRenderer.Draw(canvas, label, labelX, y + 12, TextColor);
            canvas.DrawFilledRectangle(focused ? PanelSelected : Panel, fieldX, y, w, h);
            canvas.DrawRectangle(focused ? Accent : Border, fieldX, y, w, h);
            string safeVal = value ?? string.Empty;
            SmallTextRenderer.DrawClipped(canvas, safeVal, fieldX + 12, y + 12, w - 30, TextColor);
            if (focused)
            {
                int caretX = fieldX + 12 + Math.Min(SmallTextRenderer.Width(safeVal), w - 30);
                SmallTextRenderer.Draw(canvas, "_", caretX, y + 12, Accent);
            }
            if (!string.IsNullOrEmpty(hint))
                SmallTextRenderer.Draw(canvas, hint, fieldX, y + h + 6, Muted);
        }

        private void DrawMaskedInputField(Canvas canvas, int labelX, int fieldX, int y, int w, int h,
            string label, int maskLength, bool focused, string hint)
        {
            SmallTextRenderer.Draw(canvas, label, labelX, y + 12, TextColor);
            canvas.DrawFilledRectangle(focused ? PanelSelected : Panel, fieldX, y, w, h);
            canvas.DrawRectangle(focused ? Accent : Border, fieldX, y, w, h);
            int maxChars = Math.Max(0, (w - 30) / 6);
            int visible = Math.Min(maskLength, Math.Min(maxChars, PasswordMask.Length));
            if (visible > 0)
                SmallTextRenderer.DrawRange(canvas, PasswordMask, 0, visible, fieldX + 12, y + 12, TextColor);
            if (focused)
                SmallTextRenderer.Draw(canvas, "_", fieldX + 12 + visible * 6, y + 12, Accent);
            if (!string.IsNullOrEmpty(hint))
                SmallTextRenderer.Draw(canvas, hint, fieldX, y + h + 6, Muted);
        }

        private void RenderProgressScreen(Canvas canvas, int cx, int cy, int cw, int ch)
        {
            int boxX = cx + 28;
            int boxW = cw - 56;

            SmallTextRenderer.Draw(canvas,
                stepTracker.HasFailed ? "INSTALLATION FAILED" : "INSTALLING ZONDERQOS",
                boxX, cy + 66,
                stepTracker.HasFailed ? Danger : TextColor);
            SmallTextRenderer.Draw(canvas,
                "Target: " + installedDiskSummary,
                boxX, cy + 86, Muted);

            // Real progress bar
            int barY = cy + 112;
            int barH = 28;
            canvas.DrawFilledRectangle(Panel, boxX, barY, boxW, barH);
            canvas.DrawRectangle(Border, boxX, barY, boxW, barH);

            int pct = stepTracker.ProgressPercent;
            int fillW = ((boxW - 4) * pct) / 100;
            if (fillW > 0)
            {
                canvas.DrawFilledRectangle(stepTracker.HasFailed ? Danger : Accent, boxX + 2, barY + 2, fillW, barH - 4);
            }
            SmallTextRenderer.DrawCentered(canvas,
                stepTracker.CurrentStepName + " - " + pct + "%",
                boxX, barY + 8, boxW, TextColor);

            // List of all 9 installation steps
            int listY = cy + 154;
            int rowH = 30;
            for (int i = 0; i < InstallerStepTracker.StepCount; i++)
            {
                int ry = listY + i * (rowH + 4);
                int state = stepTracker.GetStepState(i);
                string badge = state == InstallerStepTracker.StateCompleted ? "[DONE]"
                    : state == InstallerStepTracker.StateActive ? "[ACTIVE]"
                    : state == InstallerStepTracker.StateFailed ? "[FAILED]"
                    : "[PENDING]";
                Color col = state == InstallerStepTracker.StateCompleted ? Good
                    : state == InstallerStepTracker.StateActive ? Accent
                    : state == InstallerStepTracker.StateFailed ? Danger
                    : Muted;

                canvas.DrawFilledRectangle(Panel, boxX, ry, boxW, rowH);
                canvas.DrawRectangle(Border, boxX, ry, boxW, rowH);
                canvas.DrawFilledRectangle(col, boxX, ry, 4, rowH);
                SmallTextRenderer.Draw(canvas, badge, boxX + 16, ry + 8, col);
                SmallTextRenderer.Draw(canvas, InstallerStepTracker.GetStepTitle(i), boxX + 118, ry + 8, TextColor);
            }

            if (stepTracker.HasFailed)
            {
                int errY = cy + ch - 96;
                canvas.DrawFilledRectangle(DangerBg, boxX, errY, boxW, 38);
                canvas.DrawRectangle(Danger, boxX, errY, boxW, 38);
                SmallTextRenderer.DrawClipped(canvas, "ERROR: " + stepTracker.ErrorMessage, boxX + 12, errY + 12, boxW - 24, Danger);

                int footerY = cy + ch - 52;
                DrawButton(canvas, cx + 16, footerY, 180, 38, "Back to Disk Select", null, Warning, false);
                DrawButton(canvas, cx + cw - 156, footerY, 140, 38, "Close", null, Muted, false);
            }
        }

        private void RenderCompleteScreen(Canvas canvas, int cx, int cy, int cw, int ch)
        {
            int boxX = cx + 40;
            int boxY = cy + 82;
            int boxW = cw - 80;

            canvas.DrawFilledRectangle(Panel, boxX, boxY, boxW, 270);
            canvas.DrawRectangle(Good, boxX, boxY, boxW, 270);
            canvas.DrawFilledRectangle(Good, boxX, boxY, 5, 270);

            SmallTextRenderer.Draw(canvas, "ZonderqOS has been successfully installed.", boxX + 28, boxY + 26, Good);
            SmallTextRenderer.Draw(canvas,
                "All partitions, FAT32 filesystems, system files, A/B boot slots, and Limine bootloader",
                boxX + 28, boxY + 56, TextColor);
            SmallTextRenderer.Draw(canvas,
                "have been written and cryptographically verified on the target disk.",
                boxX + 28, boxY + 76, TextColor);

            SmallTextRenderer.Draw(canvas, "Installed Target Disk:  " + installedDiskSummary, boxX + 28, boxY + 118, Accent);
            SmallTextRenderer.Draw(canvas, "Configured Account:     " + installedUserSummary, boxX + 28, boxY + 142, Accent);
            SmallTextRenderer.Draw(canvas, "Bootloader & Slot A:    Limine UEFI/BIOS + EFI BootGuard (Slot A Healthy)", boxX + 28, boxY + 166, Good);
            SmallTextRenderer.Draw(canvas, "IMPORTANT: Remove the installation ISO or USB drive before restarting so the", boxX + 28, boxY + 206, Warning);
            SmallTextRenderer.Draw(canvas, "computer boots directly from the newly installed ZonderqOS disk.", boxX + 28, boxY + 226, Warning);

            int btnY = cy + 390;
            int restartX = cx + (cw / 2) - 230;
            int shutdownX = cx + (cw / 2) + 20;
            DrawButton(canvas, restartX, btnY, 210, 48, "Restart Now", null, Good, true);
            DrawButton(canvas, shutdownX, btnY, 210, 48, "Shut Down", null, Accent, false);
        }

        private void RenderStatusBar(Canvas canvas, int cx, int y, int cw)
        {
            canvas.DrawFilledRectangle(HeaderBg, cx, y - 22, cw, 24);
            canvas.DrawRectangle(Border, cx, y - 22, cw, 24);
            canvas.DrawFilledRectangle(statusColor, cx + 8, y - 13, 6, 6);
            SmallTextRenderer.DrawClipped(canvas, statusMessage, cx + 22, y - 15, cw - 30, statusColor);
        }

        private static void DrawButton(Canvas canvas, int x, int y, int w, int h,
            string title, string subtitle, Color accent, bool primary)
        {
            Color bg = primary ? PanelSelected : Panel;
            canvas.DrawFilledRectangle(bg, x, y, w, h);
            canvas.DrawRectangle(accent, x, y, w, h);
            canvas.DrawFilledRectangle(accent, x, y, 4, h);

            if (string.IsNullOrEmpty(subtitle))
            {
                SmallTextRenderer.DrawCentered(canvas, title, x + 6, y + (h - 10) / 2, w - 12, TextColor);
            }
            else
            {
                SmallTextRenderer.Draw(canvas, title, x + 16, y + 11, TextColor);
                SmallTextRenderer.Draw(canvas, subtitle, x + 16, y + 31, Muted);
            }
        }

        private static bool Hit(int px, int py, int x, int y, int w, int h)
        {
            return px >= x && px < x + w && py >= y && py < y + h;
        }
    }
}
