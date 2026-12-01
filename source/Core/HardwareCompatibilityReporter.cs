using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Cosmos.Kernel.System.Storage;
using ZonderqOS.GUI;
using ZonderqOS.Hardware;
using ZonderqOS.Platform;
using ZonderqOS.SystemCore.Updates;

namespace ZonderqOS.SystemCore
{
    /// <summary>
    /// Stage 7: Generates and exports structured Hardware Compatibility Reports
    /// distinguishing detected PCI/USB bus identities from verified bound drivers.
    /// </summary>
    public static class HardwareCompatibilityReporter
    {
        public static string ClassifyOverallCompatibility(bool hasDisplay, bool hasStorage, bool hasNetwork)
        {
            if (hasDisplay && hasStorage && hasNetwork)
                return "FULL_COMPATIBLE";
            if (hasDisplay && hasStorage)
                return "DESKTOP_READY_NO_NET";
            if (hasDisplay)
                return "LIVE_ONLY";
            return "MINIMAL_BOOT";
        }

        public static string GenerateReportText()
        {
            var sb = new StringBuilder(2048);
            HardwareSnapshot hw = HardwareSnapshot.Capture();

            bool hasDisplay = GuiManager.Instance != null && !GuiManager.Instance.Failed;
            bool hasStorage = false;
            try
            {
                hasStorage = StorageManager.DeviceCount > 0;
            }
            catch
            {
                hasStorage = false;
            }

            bool hasNetwork = global::ZonderqOS.Network.ActiveDevice != null &&
                              global::ZonderqOS.Network.ActiveDevice.Ready;

            string overallTier = ClassifyOverallCompatibility(hasDisplay, hasStorage, hasNetwork);

            sb.AppendLine("=== " + KernelBuildInfo.DisplayTitle.ToUpperInvariant() + " HARDWARE COMPATIBILITY REPORT ===");
            sb.AppendLine("Kernel: " + KernelBuildInfo.CosmosVersion + " (" + KernelBuildInfo.KernelVersion + ")");
            sb.AppendLine("Compatibility Tier: " + overallTier);
            sb.AppendLine();

            sb.AppendLine("[CPU & PLATFORM]");
            sb.AppendLine("Architecture: " + hw.Architecture);
            sb.AppendLine("CPU Vendor: " + hw.CpuVendor);
            sb.AppendLine("CPU Brand: " + hw.CpuBrand);
            sb.AppendLine("Detected Topology: " + hw.PhysicalCores + " physical / " + hw.LogicalProcessors + " logical");
            sb.AppendLine("Active Online Cores: " + hw.OnlineCpuCount + " (BSP Single-Core Active; SMP Paused)");
            sb.AppendLine();

            sb.AppendLine("[MEMORY]");
            sb.AppendLine("Allocator Pool: " + (hw.UsedMemoryBytes / (1024UL * 1024UL)) + " MB used / " + (hw.TotalMemoryBytes / (1024UL * 1024UL)) + " MB total");
            sb.AppendLine();

            sb.AppendLine("[DISPLAY & 3D]");
            sb.AppendLine("Render Pipeline: CPU Software Rendering (32-bit Linear Framebuffer + Software Z-Buffer)");
            sb.AppendLine("Hardware 3D Status: " + ZonderqOS.GUI.Graphics3D.SoftwareRenderer3D.ProbeHardware3DCapability());
            sb.AppendLine();

            sb.AppendLine("[NETWORK]");
            var netDev = global::ZonderqOS.Network.ActiveDevice;
            if (netDev != null)
            {
                sb.AppendLine("Active Interface: " + netDev.Name + " (MAC " + netDev.MacAddress + ")");
                sb.AppendLine("Link / Ready: LinkUp=" + netDev.LinkUp + ", Ready=" + netDev.Ready);
                sb.AppendLine("IPv4 / Gateway / DNS: " + netDev.IpAddress + " / " + netDev.DefaultGateway + " / " + netDev.DnsServer);
                sb.AppendLine("Traffic: " + global::ZonderqOS.Network.GetTrafficCountersSummary());
            }
            else
            {
                sb.AppendLine("Active Interface: NONE (No verified link active)");
            }
            sb.AppendLine();

            sb.AppendLine("[STORAGE & A/B BOOT SLOTS]");
            sb.AppendLine("Block Devices: " + hw.StorageDeviceCount + " | Partitions: " + hw.StoragePartitionCount);
            sb.AppendLine("Active Slot: " + BootSlotManager.ActiveSlot + " | Fallback Slot: " + BootSlotManager.FallbackSlot);
            sb.AppendLine("BootGuard Preboot Recovery: " + (BootSlotManager.PrebootGuardEnabled ? "ARMED_PREBOOT_EFI" : "KERNEL_ONLY"));
            sb.AppendLine();

            sb.AppendLine("[AUDIO SUBSYSTEM]");
            sb.AppendLine("Summary: " + AudioPciDiagnostics.GetAudioSubsystemSummary());
            sb.AppendLine();

            sb.AppendLine("[PCI BUS INVENTORY (Discovery != Bound Driver)]");
            List<DeviceDescriptor> pciList;
            if (PciSysfsProvider.TryDiscover(out pciList) && pciList != null)
            {
                for (int i = 0; i < pciList.Count; i++)
                {
                    var d = pciList[i];
                    if (d == null) continue;
                    sb.AppendLine("  PCI " + d.Id.Address + " [" + d.VendorId.ToString("X4") + ":" + d.DeviceId.ToString("X4") + "] class=" +
                        d.ClassCode.ToString("X2") + ":" + d.Subclass.ToString("X2"));
                }
            }
            else
            {
                sb.AppendLine("  PCI Configuration Space: Not enumerable or no devices reported.");
            }

            return sb.ToString();
        }

        public static bool TryExportReport(out string savedPath)
        {
            string report = GenerateReportText();
            string[] candidates = new string[]
            {
                "/updates/hwcompat-report.txt",
                "/var/log/hwcompat-report.txt",
                "/root/hwcompat-report.txt"
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                try
                {
                    string path = candidates[i];
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);
                    File.WriteAllText(path, report);
                    savedPath = path;
                    return true;
                }
                catch
                {
                }
            }

            savedPath = "N/A (VFS read-only or no writable mount)";
            return false;
        }
    }
}
