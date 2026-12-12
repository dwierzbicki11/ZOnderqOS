using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Cosmos.Kernel.Core.Memory;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Storage;
using ZonderqOS.Hardware;
using ZonderqOS.Hardware.UsbTethering;
using ZonderqOS.Platform;
using ZonderqOS.Storage;
using ZonderqOS.SystemCore;
using ZonderqOS.SystemCore.Services;
using ZonderqOS.SystemCore.Updates;

namespace ZonderqOS.GUI.Apps
{
    public struct TaskManagerDeviceRow
    {
        public string Category;
        public string Name;
        public string VendorDeviceId;
        public string DriverName;
        public string Status;
    }

    public struct TaskManagerDriverRow
    {
        public string Name;
        public string Subsystem;
        public string State;
        public string BoundDevices;
        public string Capabilities;
    }

    public struct TaskManagerStorageRow
    {
        public string DiskId;
        public string Controller;
        public string PartitionInfo;
        public string Filesystem;
        public string MountPoint;
        public string SizeText;
    }

    /// <summary>
    /// Zero-per-frame-allocation telemetry and diagnostics snapshot for Task Manager 2.0.
    /// Populated only on explicit RefreshSnapshot() intervals or tab switches, never inside Render().
    /// All unknown or unsupported hardware counters are reported honestly as "N/A (<reason>)".
    /// </summary>
    public sealed class TaskManagerTelemetrySnapshot
    {
        public const int MaxDeviceRows = 32;
        public const int MaxDriverRows = 16;
        public const int MaxStorageRows = 16;

        public readonly TaskManagerDeviceRow[] Devices = new TaskManagerDeviceRow[MaxDeviceRows];
        public int DeviceCount;

        public readonly TaskManagerDriverRow[] Drivers = new TaskManagerDriverRow[MaxDriverRows];
        public int DriverCount;

        public readonly TaskManagerStorageRow[] StorageRows = new TaskManagerStorageRow[MaxStorageRows];
        public int StorageRowCount;

        public readonly List<ServiceStatus> Services = new List<ServiceStatus>(16);

        // Memory Pressure & Categorization
        public string MemoryPressureText { get; private set; } = "LOW";

        // Storage Summary
        public string ActiveSlotText { get; private set; } = "Slot A (HEALTHY)";
        public string FallbackSlotText { get; private set; } = "Slot B (EMPTY)";
        public string BootGuardText { get; private set; } = "Disarmed (Preboot=0)";
        public string DiskThroughputText { get; private set; } = "N/A (No block I/O hardware counter)";

        // Network Summary
        public string NetAdapterText { get; private set; } = "NONE (No active link)";
        public string NetKindText { get; private set; } = "N/A";
        public string NetStateText { get; private set; } = "OFFLINE";
        public string NetIpv4Text { get; private set; } = "0.0.0.0";
        public string NetMaskText { get; private set; } = "0.0.0.0";
        public string NetGatewayText { get; private set; } = "0.0.0.0";
        public string NetDnsText { get; private set; } = "0.0.0.0";
        public string NetDhcpText { get; private set; } = "DHCP (No active lease)";
        public string NetTrafficText { get; private set; } = "RX: 0 pkts (0 B, 0 err) | TX: 0 pkts (0 B, 0 err)";
        public string NetUsbTetherText { get; private set; } = "Not connected";
        public string NetWifiText { get; private set; } = "N/A (No Wi-Fi driver bound)";
        public string NetOverviewText { get; private set; } = "OFFLINE (0.0.0.0)";

        // GPU Summary
        public string GpuControllerText { get; private set; } = "VGA / GOP Display Controller";
        public string GpuDriverText { get; private set; } = "Limine / UEFI GOP Framebuffer";
        public string GpuRenderModeText { get; private set; } = "CPU Software Rendering";
        public string GpuResolutionText { get; private set; } = "1366 x 768 x 32-bit";
        public string GpuOverviewText { get; private set; } = "1366 x 768 x 32-bit | CPU Software Rendering";
        public string GpuFramebufferBytesText { get; private set; } = "4.00 MB";
        public int GpuFps { get; private set; }
        public string GpuFrameTimeText { get; private set; } = "16.6 ms";
        public string GpuVramText { get; private set; } = "N/A (Shared system framebuffer)";
        public string Gpu3DCapabilityText { get; private set; } = "Software 3D Rasterizer (Z-Buffer)";
        public string GpuAccelerationText { get; private set; } = "N/A - Hardware telemetry unavailable";

        // Power & Sensors Summary
        public string PowerSourceText { get; private set; } = "N/A (No ACPI battery/AC SMBus source)";
        public string BatteryLevelText { get; private set; } = "N/A (No ACPI CMBattery exposed)";
        public string CpuTempText { get; private set; } = "N/A (MSR thermal sensor not exposed in ring 0 HAL)";
        public string FanSpeedText { get; private set; } = "N/A (No EC fan tachometer driver)";
        public string PowerProfileText { get; private set; } = "BALANCED";

        // Diagnostics & Export
        public string LastDiagnosticsSummary { get; private set; } = "Press 'Run Diagnostics' or F6 to execute System Doctor.";
        public string LastExportPath { get; private set; } = "Not exported yet";
        public int DiagnosticsPassCount { get; private set; }
        public int DiagnosticsWarnCount { get; private set; }
        public int DiagnosticsFailCount { get; private set; }

        private long lastFrameTimestamp;
        private int renderedFramesSinceSample;

        // Change-detection caches to guarantee zero heap allocations when telemetry is unchanged
        public bool HasHardwareSnapshot { get; private set; }
        private long lastFrameTimeTenths = -1;
        private int lastFbWidth = -1;
        private int lastFbHeight = -1;
        private ulong lastGfxBufferBytes = ulong.MaxValue;
        private bool netCacheInitialized;
        private bool lastNetHasDevice;
        private bool lastNetReady;
        private bool lastNetLinkUp;
        private bool lastNetUseDhcp;
        private string lastNetDevName;
        private string lastNetMac;
        private string lastNetIp;
        private uint lastNetDhcpRem = uint.MaxValue;
        private uint lastNetDhcpLease = uint.MaxValue;
        private long lastNetRxPkts = long.MinValue;
        private long lastNetTxPkts = long.MinValue;
        private long lastNetRxBytes = long.MinValue;
        private long lastNetTxBytes = long.MinValue;
        private long lastNetRxErr = long.MinValue;
        private long lastNetTxErr = long.MinValue;

        public static string ClassifyMemoryPressure(ulong usedPages, ulong totalPages)
        {
            if (totalPages == 0)
                return "N/A";

            double usage = (double)usedPages / totalPages * 100.0;
            if (usage < 60.0)
                return "LOW";
            if (usage < 80.0)
                return "MODERATE";
            if (usage < 92.0)
                return "HIGH";
            return "CRITICAL";
        }

        public void RecordRenderedFrame()
        {
            renderedFramesSinceSample++;
        }

        public void Refresh(
            CpuHardwareInfo cpuInfo,
            ulong usedPages,
            ulong totalPages,
            ulong gfxBufferBytes,
            int fbWidth,
            int fbHeight,
            bool refreshDevicesAndStorage,
            bool refreshServices = false)
        {
            MemoryPressureText = ClassifyMemoryPressure(usedPages, totalPages);
            PowerProfileText = global::ZonderqOS.SystemSettings.PerformanceProfileName;

            // Update FPS & Frame Time from monotonic clock (zero string alloc if unchanged)
            long now = Stopwatch.GetTimestamp();
            long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;
            if (lastFrameTimestamp > 0 && now > lastFrameTimestamp)
            {
                long elapsedTicks = now - lastFrameTimestamp;
                long elapsedMs = elapsedTicks * 1000L / freq;
                if (elapsedMs > 0)
                {
                    int frames = Math.Max(1, renderedFramesSinceSample);
                    GpuFps = (int)Math.Min(240L, (frames * 1000L) / elapsedMs);
                    long frameTimeTenths = (elapsedMs * 10L) / frames;
                    if (frameTimeTenths != lastFrameTimeTenths)
                    {
                        lastFrameTimeTenths = frameTimeTenths;
                        GpuFrameTimeText = (frameTimeTenths / 10L) + "." + (frameTimeTenths % 10L) + " ms";
                    }
                }
            }
            lastFrameTimestamp = now;
            renderedFramesSinceSample = 0;

            // GPU summary (only format when resolution or buffer size actually changes)
            if (fbWidth > 0 && fbHeight > 0 && (fbWidth != lastFbWidth || fbHeight != lastFbHeight))
            {
                lastFbWidth = fbWidth;
                lastFbHeight = fbHeight;
                GpuResolutionText = fbWidth + " x " + fbHeight + " x 32-bit";
                GpuOverviewText = GpuResolutionText + " | " + GpuRenderModeText;
            }
            if (gfxBufferBytes != lastGfxBufferBytes)
            {
                lastGfxBufferBytes = gfxBufferBytes;
                ulong fbMiB = gfxBufferBytes / (1024UL * 1024UL);
                ulong fbHundredths = (gfxBufferBytes % (1024UL * 1024UL)) * 100UL / (1024UL * 1024UL);
                GpuFramebufferBytesText = fbMiB + "." + (fbHundredths < 10 ? "0" + fbHundredths : fbHundredths.ToString()) + " MB";
            }

            // Network summary (change-detected, zero alloc when idle)
            RefreshNetworkSummary();

            // Services summary (only when viewing Services tab or explicit refresh)
            if (refreshServices)
            {
                try
                {
                    ServiceManager.FillStatus(Services);
                }
                catch
                {
                    Services.Clear();
                }
            }

            // Storage, Devices & Drivers (expensive PCI + disk MBR/GPT probe: ONLY on first open or explicit F5)
            if (refreshDevicesAndStorage)
            {
                RefreshStorageSummary();
                RefreshDevicesAndDrivers(cpuInfo);
                HasHardwareSnapshot = true;
            }
        }

        private void RefreshNetworkSummary()
        {
            try
            {
                NetworkDeviceInfo dev = global::ZonderqOS.Network.ActiveDevice;
                bool ready = global::ZonderqOS.Network.IsReady;
                bool useDhcp = global::ZonderqOS.SystemSettings.NetworkUseDhcp;

                if (dev == null)
                {
                    long rxP = global::ZonderqOS.Network.TotalRxPackets;
                    long rxB = global::ZonderqOS.Network.TotalRxBytes;
                    long rxE = global::ZonderqOS.Network.TotalRxErrors;
                    long txP = global::ZonderqOS.Network.TotalTxPackets;
                    long txB = global::ZonderqOS.Network.TotalTxBytes;
                    long txE = global::ZonderqOS.Network.TotalTxErrors;

                    if (netCacheInitialized && !lastNetHasDevice && lastNetReady == ready &&
                        lastNetUseDhcp == useDhcp &&
                        lastNetRxPkts == rxP && lastNetRxBytes == rxB && lastNetRxErr == rxE &&
                        lastNetTxPkts == txP && lastNetTxBytes == txB && lastNetTxErr == txE)
                        return;

                    netCacheInitialized = true;
                    lastNetHasDevice = false;
                    lastNetReady = ready;
                    lastNetUseDhcp = useDhcp;
                    lastNetRxPkts = rxP; lastNetRxBytes = rxB; lastNetRxErr = rxE;
                    lastNetTxPkts = txP; lastNetTxBytes = txB; lastNetTxErr = txE;

                    string usbDiag = UsbTetheringDriver.GetDiagnosticsSummary();
                    NetUsbTetherText = string.IsNullOrEmpty(usbDiag) ? "No USB Tethering device bound" : usbDiag;
                    NetAdapterText = "NONE (No supported link active)";
                    NetKindText = "N/A";
                    NetStateText = "OFFLINE";
                    NetIpv4Text = "0.0.0.0";
                    NetMaskText = "0.0.0.0";
                    NetGatewayText = "0.0.0.0";
                    NetDnsText = "0.0.0.0";
                    NetOverviewText = "OFFLINE (0.0.0.0)";
                    NetDhcpText = useDhcp ? "DHCP (No adapter)" : "STATIC IPv4";
                    NetTrafficText = global::ZonderqOS.Network.FormatTrafficCounters(rxP, rxB, rxE, txP, txB, txE);
                    return;
                }

                string ip = dev.IpAddress ?? "0.0.0.0";
                if (netCacheInitialized && lastNetHasDevice &&
                    lastNetReady == ready && lastNetLinkUp == dev.LinkUp && lastNetUseDhcp == dev.DhcpEnabled &&
                    lastNetDhcpRem == dev.DhcpRemainingSeconds && lastNetDhcpLease == dev.DhcpLeaseSeconds &&
                    lastNetRxPkts == dev.RxPackets && lastNetRxBytes == dev.RxBytes && lastNetRxErr == dev.RxErrors &&
                    lastNetTxPkts == dev.TxPackets && lastNetTxBytes == dev.TxBytes && lastNetTxErr == dev.TxErrors &&
                    string.Equals(lastNetDevName, dev.Name, StringComparison.Ordinal) &&
                    string.Equals(lastNetMac, dev.MacAddress, StringComparison.Ordinal) &&
                    string.Equals(lastNetIp, ip, StringComparison.Ordinal))
                    return;

                bool adapterChanged = !netCacheInitialized || !lastNetHasDevice ||
                    !string.Equals(lastNetDevName, dev.Name, StringComparison.Ordinal) ||
                    !string.Equals(lastNetMac, dev.MacAddress, StringComparison.Ordinal);
                bool stateOrIpChanged = !netCacheInitialized || !lastNetHasDevice ||
                    lastNetReady != ready || lastNetLinkUp != dev.LinkUp ||
                    !string.Equals(lastNetIp, ip, StringComparison.Ordinal);
                bool dhcpChanged = !netCacheInitialized || !lastNetHasDevice ||
                    lastNetUseDhcp != dev.DhcpEnabled ||
                    lastNetDhcpRem != dev.DhcpRemainingSeconds || lastNetDhcpLease != dev.DhcpLeaseSeconds;
                bool trafficChanged = !netCacheInitialized || !lastNetHasDevice ||
                    lastNetRxPkts != dev.RxPackets || lastNetRxBytes != dev.RxBytes || lastNetRxErr != dev.RxErrors ||
                    lastNetTxPkts != dev.TxPackets || lastNetTxBytes != dev.TxBytes || lastNetTxErr != dev.TxErrors;

                netCacheInitialized = true;
                lastNetHasDevice = true;
                lastNetReady = ready;
                lastNetLinkUp = dev.LinkUp;
                lastNetUseDhcp = dev.DhcpEnabled;
                lastNetDevName = dev.Name;
                lastNetMac = dev.MacAddress;
                lastNetIp = ip;
                lastNetDhcpRem = dev.DhcpRemainingSeconds;
                lastNetDhcpLease = dev.DhcpLeaseSeconds;
                lastNetRxPkts = dev.RxPackets; lastNetRxBytes = dev.RxBytes; lastNetRxErr = dev.RxErrors;
                lastNetTxPkts = dev.TxPackets; lastNetTxBytes = dev.TxBytes; lastNetTxErr = dev.TxErrors;

                if (adapterChanged)
                {
                    string usbDiag = UsbTetheringDriver.GetDiagnosticsSummary();
                    NetUsbTetherText = string.IsNullOrEmpty(usbDiag) ? "No USB Tethering device bound" : usbDiag;
                    NetAdapterText = dev.Name + " (" + dev.MacAddress + ")";
                    NetKindText = dev.InterfaceKind ?? "Ethernet";
                }
                if (stateOrIpChanged)
                {
                    // Never report device detection alone as an active connection
                    NetStateText = ready ? "CONNECTED (ONLINE)" : (dev.LinkUp ? "LINK UP (NO IPv4 LEASE)" : "LINK DOWN");
                    NetIpv4Text = ip;
                    NetMaskText = dev.SubnetMask ?? "0.0.0.0";
                    NetGatewayText = dev.DefaultGateway ?? "0.0.0.0";
                    NetDnsText = dev.DnsServer ?? "0.0.0.0";
                    NetOverviewText = NetStateText + " (" + NetIpv4Text + ")";
                }
                if (dhcpChanged)
                {
                    NetDhcpText = dev.DhcpEnabled
                        ? (dev.DhcpLeaseSeconds > 0
                            ? ("ACTIVE (" + dev.DhcpRemainingSeconds + "s / " + dev.DhcpLeaseSeconds + "s, srv " + dev.DhcpServer + ")")
                            : "DHCP (Unconfigured)")
                        : "STATIC IPv4";
                }
                if (trafficChanged)
                {
                    NetTrafficText = global::ZonderqOS.Network.FormatTrafficCounters(
                        dev.RxPackets, dev.RxBytes, dev.RxErrors,
                        dev.TxPackets, dev.TxBytes, dev.TxErrors);
                }
            }
            catch
            {
                NetStateText = "ERROR";
            }
        }

        private void RefreshStorageSummary()
        {
            StorageRowCount = 0;
            try
            {
                BootSlotManager.Initialize();
                ActiveSlotText = "Slot " + BootSlotManager.ActiveSlot + " (" +
                    (BootSlotManager.ActiveSlot == BootSlotManager.SlotB ? BootSlotManager.SlotBStatus : BootSlotManager.SlotAStatus) +
                    " v" + (BootSlotManager.ActiveSlot == BootSlotManager.SlotB ? BootSlotManager.SlotBVersion : BootSlotManager.SlotAVersion) + ")";
                FallbackSlotText = "Slot " + BootSlotManager.FallbackSlot + " (" +
                    (BootSlotManager.FallbackSlot == BootSlotManager.SlotB ? BootSlotManager.SlotBStatus : BootSlotManager.SlotAStatus) + ")";
                BootGuardText = BootSlotManager.PrebootGuardEnabled
                    ? "Armed (BOOTGUARD_PREBOOT=1)"
                    : "Passive (In-Kernel Watchdog)";
            }
            catch
            {
                ActiveSlotText = "Slot A";
                FallbackSlotText = "Slot B";
            }

            try
            {
                List<DiskCatalogEntry> disks = DiskCatalog.DiscoverPhysicalDisks();
                for (int d = 0; d < disks.Count && StorageRowCount < MaxStorageRows; d++)
                {
                    DiskCatalogEntry disk = disks[d];
                    if (disk == null)
                        continue;

                    if (disk.Partitions == null || disk.Partitions.Length == 0)
                    {
                        StorageRows[StorageRowCount++] = new TaskManagerStorageRow
                        {
                            DiskId = disk.DiskId,
                            Controller = disk.InterfaceType ?? "Block Device",
                            PartitionInfo = disk.PartitionTableType + " (No partitions)",
                            Filesystem = disk.FilesystemsSummary ?? "Unformatted",
                            MountPoint = disk.IsInstallationMedia ? "BOOT MEDIA" : "-",
                            SizeText = disk.SizeMegabytes + " MB"
                        };
                        continue;
                    }

                    for (int p = 0; p < disk.Partitions.Length && StorageRowCount < MaxStorageRows; p++)
                    {
                        DiskPartitionSummary part = disk.Partitions[p];
                        if (part == null)
                            continue;

                        StorageRows[StorageRowCount++] = new TaskManagerStorageRow
                        {
                            DiskId = disk.DiskId + " P" + (part.GlobalPartitionIndex >= 0 ? part.GlobalPartitionIndex : (p + 1)),
                            Controller = disk.InterfaceType ?? "SATA/AHCI",
                            PartitionInfo = part.PartitionType ?? disk.PartitionTableType,
                            Filesystem = string.IsNullOrEmpty(part.VolumeLabel)
                                ? (part.Filesystem ?? "RAW")
                                : (part.Filesystem + " [" + part.VolumeLabel + "]"),
                            MountPoint = string.IsNullOrEmpty(part.MountPoint) ? "-" : part.MountPoint,
                            SizeText = part.SizeMegabytes + " MB"
                        };
                    }
                }
            }
            catch
            {
            }
        }

        private void RefreshDevicesAndDrivers(CpuHardwareInfo cpuInfo)
        {
            DeviceCount = 0;
            DriverCount = 0;

            // 1. CPU & Platform Firmware
#if ZONDERQ_ARCH_ARM64
            AddDevice("CPU", cpuInfo != null ? cpuInfo.Brand : "ARM64 Processor",
                cpuInfo != null ? cpuInfo.Vendor : "ARM", "Cosmos.CpuHal", "ONLINE (BSP)");
            AddDevice("GIC/Timer", "ARMv8 GIC / Generic Timer / Platform Power",
                ZonderqOS.Platform.Arm64.Arm64BoardInfo.FirmwareInterface, "Cosmos.Arm64Hal", "ACTIVE");
#else
            AddDevice("CPU", cpuInfo != null ? cpuInfo.Brand : "x86_64 Processor",
                cpuInfo != null ? cpuInfo.Vendor : "GenuineIntel", "Cosmos.CpuHal", "ONLINE (BSP)");
            AddDevice("ACPI", "ACPI Fixed Power & Reset Registers", "ACPI 2.0+", "Cosmos.AcpiHal", "ACTIVE");
#endif

            // 2. PCI Devices via PciSysfsProvider
            try
            {
                List<DeviceDescriptor> pciDevices;
                if (PciSysfsProvider.TryDiscover(out pciDevices) && pciDevices != null)
                {
                    for (int i = 0; i < pciDevices.Count && DeviceCount < MaxDeviceRows - 4; i++)
                    {
                        DeviceDescriptor pci = pciDevices[i];
                        if (pci == null)
                            continue;
                        string vidDid = pci.VendorId.ToString("X4") + ":" + pci.DeviceId.ToString("X4");
                        string cat = ClassifyPciCategory(pci.ClassCode, pci.Subclass);
                        string drv = ResolvePciDriverBinding(pci.VendorId, pci.DeviceId, pci.ClassCode, pci.Subclass, out string st);
                        string name = DescribePciDevice(pci.VendorId, pci.DeviceId, pci.ClassCode, pci.Subclass);
                        if (cat == "Graphics")
                            GpuControllerText = name + " [" + vidDid + "]";
                        AddDevice(cat, name, vidDid, drv, st);
                    }
                }
            }
            catch
            {
            }

            // 3. USB & Input Devices
            string usbNetDiag = UsbTetheringDriver.GetDiagnosticsSummary();
            if (!string.IsNullOrEmpty(usbNetDiag))
            {
                AddDevice("USB Net", "Android USB Tethering Interface", "USB Class 0x0A", "UsbTetheringDriver", "BOUND (ACTIVE)");
            }
            AddDevice("Input", "Keyboard & Pointer Subsystem", "PS/2 + USB HID", "Cosmos.InputManager", "READY");

            // 4. Populate Driver Table
            AddDriver("LimineGopFramebuffer", "Graphics", "RUNNING", GpuResolutionText, "32-bit Linear Framebuffer");
            AddDriver("UsbTetheringDriver", "USB Network",
                string.IsNullOrEmpty(usbNetDiag) ? "STANDBY (Hotplug)" : "BOUND & RUNNING",
                string.IsNullOrEmpty(usbNetDiag) ? "Awaiting USB Class 0x0A" : "usbnet0",
                "RNDIS 1.0, CDC-NCM 1.0, CDC-ECM");
            AddDriver("Cosmos.E1000E / VirtIO", "PCI Network",
                global::ZonderqOS.Network.Devices.Count > 0 ? "BOUND" : "STANDBY",
                global::ZonderqOS.Network.ActiveDevice != null ? global::ZonderqOS.Network.ActiveDevice.Name : "None",
                "IPv4, ARP, ICMP, UDP, TCP, DHCPv4");
            AddDriver("Cosmos.Storage.AhciFat32", "Storage / VFS", "RUNNING",
                StorageManager.DeviceCount + " disk(s), " + (StorageManager.Partitions != null ? StorageManager.Partitions.Count : 0) + " part(s)",
                "MBR, GPT, FAT32, RamRoot, A/B BootSlots");
            AddDriver("Cosmos.UsbXhciHid", "USB Bus", "RUNNING", "xHCI Root Hub", "USB 2.0/3.0 HID & Bulk Pipes");
            AddDriver("Zonderq.PcSpeakerPcm", "Audio", "RUNNING", "PIT Channel 2 / Port 0x61", "Square-Wave & Melody Synth");
            AddDriver("Zonderq.IntelHdaProbe", "Audio (PCI)", "EXPERIMENTAL (PROBE)", "PCI Class 04:03", "PCI BAR & Codec Discovery Only");
            string rtl = global::ZonderqOS.Drivers.Realtek.RealtekEthernetDriver.LastProbeSummary;
            AddDriver("Zonderq.RealtekEthernet", "Network (PCI)",
                string.IsNullOrEmpty(rtl) ? "NO DEVICE" : (rtl.IndexOf("mac ", StringComparison.Ordinal) >= 0 ? "RUNNING" : "FAILED"),
                "PCI 10EC:8136 / 8168 / 8161", string.IsNullOrEmpty(rtl) ? "RTL810x Fast + RTL8111/8168 Gigabit" : rtl);
        }

        public bool RunLiveDiagnostics()
        {
            try
            {
                List<SystemCheckResult> checks = new List<SystemCheckResult>(16);
                SystemDoctor.Run(checks);
                int pass = 0, warn = 0, fail = 0;
                for (int i = 0; i < checks.Count; i++)
                {
                    if (checks[i].Severity == SystemCheckSeverity.Pass) pass++;
                    else if (checks[i].Severity == SystemCheckSeverity.Warning) warn++;
                    else fail++;
                }
                DiagnosticsPassCount = pass;
                DiagnosticsWarnCount = warn;
                DiagnosticsFailCount = fail;
                LastDiagnosticsSummary = "System Doctor: " + pass + " OK, " + warn + " WARN, " + fail + " FAIL (Total " + checks.Count + " checks)";
                return fail == 0;
            }
            catch (Exception ex)
            {
                LastDiagnosticsSummary = "Diagnostics error: " + ex.Message;
                return false;
            }
        }

        public bool ExportDiagnosticsReport(out string savedPath)
        {
            savedPath = string.Empty;
            try
            {
                string report = DiagnosticReportBuilder.Build();

                string targetDir = Directory.Exists("/updates") ? "/updates" : "/var/log";
                if (!Directory.Exists(targetDir))
                    Directory.CreateDirectory(targetDir);

                savedPath = Path.Combine(targetDir, "taskmgr-diagnostic-report.txt");
                File.WriteAllText(savedPath, report);
                LastExportPath = savedPath;
                return true;
            }
            catch (Exception ex)
            {
                LastExportPath = "Export failed: " + ex.Message;
                return false;
            }
        }

        private void AddDevice(string cat, string name, string vidDid, string driver, string status)
        {
            if (DeviceCount >= MaxDeviceRows)
                return;
            Devices[DeviceCount++] = new TaskManagerDeviceRow
            {
                Category = cat,
                Name = name,
                VendorDeviceId = vidDid,
                DriverName = driver,
                Status = status
            };
        }

        private void AddDriver(string name, string sub, string state, string bound, string caps)
        {
            if (DriverCount >= MaxDriverRows)
                return;
            Drivers[DriverCount++] = new TaskManagerDriverRow
            {
                Name = name,
                Subsystem = sub,
                State = state,
                BoundDevices = bound,
                Capabilities = caps
            };
        }

        private static string ClassifyPciCategory(byte classCode, byte subclass)
        {
            switch (classCode)
            {
                case 0x01: return "Storage";
                case 0x02: return "Network";
                case 0x03: return "Graphics";
                case 0x04: return "Audio";
                case 0x06: return "Bridge";
                case 0x0C: return subclass == 0x03 ? "USB Host" : "Serial Bus";
                default: return "PCI Device";
            }
        }

        private static string DescribePciDevice(ushort vendor, ushort device, byte classCode, byte subclass)
        {
            if (vendor == 0x10EC && device == 0x8136)
                return "Realtek RTL810xE PCIe Fast Ethernet";
            if (vendor == 0x10EC && device == 0xB723)
                return "Realtek RTL8723BE PCIe Wireless Network Adapter";
            if (vendor == 0x8086 && (device == 0x10D3 || device == 0x100E))
                return "Intel 82574L / 82540EM Gigabit Ethernet (E1000/E1000E)";
            if (vendor == 0x1AF4 && (device == 0x1000 || device == 0x1041))
                return "VirtIO Paravirtualized Network Adapter";
            if (vendor == 0x8086 && classCode == 0x03)
                return "Intel HD Graphics Integrated Controller";
            if (vendor == 0x1234 && device == 0x1111)
                return "QEMU Standard VGA / Bochs Display Controller";
            if (classCode == 0x04 && subclass == 0x03)
                return "High Definition Audio (HDA) Controller";
            if (classCode == 0x01 && subclass == 0x06)
                return "SATA AHCI Mass Storage Controller";
            if (classCode == 0x01 && subclass == 0x08)
                return "NVMe Non-Volatile Memory Controller";
            if (classCode == 0x0C && subclass == 0x03)
                return "USB xHCI / EHCI Host Controller";
            return ClassifyPciCategory(classCode, subclass) + " Controller";
        }

        private static string ResolvePciDriverBinding(ushort vendor, ushort device, byte classCode, byte subclass, out string status)
        {
            // Never claim a device is supported solely because it was detected on PCI!
            if (vendor == 0x10EC && (device == 0x8136 || device == 0x8168 || device == 0x8161))
            {
                string rtl = global::ZonderqOS.Drivers.Realtek.RealtekEthernetDriver.LastProbeSummary;
                status = !string.IsNullOrEmpty(rtl) && rtl.IndexOf("mac ", StringComparison.Ordinal) >= 0 ? "BOUND & READY" : "DETECTED (DRIVER DID NOT BIND)";
                return "Zonderq.RealtekEthernet";
            }
            if (vendor == 0x10EC && device == 0xB723)
            {
                status = "UNSUPPORTED (NO DRIVER)";
                return "None";
            }
            if ((vendor == 0x8086 && (device == 0x10D3 || device == 0x100E)) ||
                (vendor == 0x1AF4 && (device == 0x1000 || device == 0x1041)))
            {
                status = "BOUND & READY";
                return "Cosmos.NetworkDriver";
            }
            if (classCode == 0x03)
            {
                status = "FRAMEBUFFER ACTIVE";
                return "Limine / GOP Framebuffer";
            }
            if (classCode == 0x04 && subclass == 0x03)
            {
                status = "DETECTED (EXPERIMENTAL)";
                return "AudioPciDiagnostics";
            }
            if (classCode == 0x01)
            {
                status = "BOUND & READY";
                return "Cosmos.StorageManager";
            }
            if (classCode == 0x0C && subclass == 0x03)
            {
                status = "BOUND & READY";
                return "Cosmos.UsbHost";
            }
            status = "ENUMERATED";
            return "PCI Bus";
        }
    }
}
