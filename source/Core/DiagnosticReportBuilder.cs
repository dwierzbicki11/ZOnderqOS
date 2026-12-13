using System;
using System.Text;
using Cosmos.Kernel.System.Storage;
using ZonderqOS.Hardware;
using ZonderqOS.Platform;
#if ZONDERQ_COSMOS_INPUT_API
using Cosmos.Kernel.System.Diagnostics;
#endif

namespace ZonderqOS.SystemCore
{
    /// <summary>
    /// Exports allowlisted fields only. Free-form log text, exception text, hardware
    /// descriptions, identifiers from devices and network configuration never enter the export.
    /// </summary>
    public static class DiagnosticReportBuilder
    {
        private const int InventoryLimit = 64;
        private const int RecentErrorLimit = 32;

        public static string Build()
        {
            HardwareSnapshot info = HardwareSnapshot.Capture();
            var text = new StringBuilder(4096);
            text.AppendLine("=== ZonderqOS System Diagnostics ===");
            text.AppendLine("ZonderqOS=" + KernelBuildInfo.DisplayVersion);
            text.AppendLine("Kernel=" + KernelBuildInfo.KernelVersion + " (build " + KernelBuildInfo.KernelBuild + ")");
            text.AppendLine("CosmosSdk=" + KernelBuildInfo.CosmosVersion);
            text.AppendLine("Architecture=" + KernelBuildInfo.Architecture);
            text.AppendLine("UptimeSeconds=" + (long)BootTelemetry.UptimeSeconds);

            text.AppendLine("\n[HARDWARE]");
            text.AppendLine("PhysicalCores=" + info.PhysicalCores);
            text.AppendLine("LogicalProcessors=" + info.LogicalProcessors);
            text.AppendLine("OnlineCpuCount=" + info.OnlineCpuCount);
            text.AppendLine("L1Bytes=" + info.L1Bytes);
            text.AppendLine("L2Bytes=" + info.L2Bytes);
            text.AppendLine("L3Bytes=" + info.L3Bytes);
            text.AppendLine("HypervisorPresent=" + info.HypervisorPresent);
            AppendPci(text);

            text.AppendLine("\n[MEMORY]");
            text.AppendLine("TotalBytes=" + info.TotalMemoryBytes);
            text.AppendLine("UsedBytes=" + info.UsedMemoryBytes);
            text.AppendLine("FreeBytes=" + info.FreeMemoryBytes);
            text.AppendLine("AllocatorBytes=" + info.HeapMemoryBytes);

            text.AppendLine("\n[GUARDIAN]");
            text.AppendLine("Running=" + MemoryGuardian.IsRunning);
            text.AppendLine("Cycles=" + MemoryGuardian.CycleCount);
            text.AppendLine("Warnings=" + MemoryGuardian.WarningCount);
            text.AppendLine("CriticalAlerts=" + MemoryGuardian.CriticalCount);
            text.AppendLine("Faults=" + MemoryGuardian.FaultCount);

            AppendStorage(text, info);
            AppendDrivers(text);
            AppendNetwork(text);

            text.AppendLine("\n[RECENT_SYSTEM_ERRORS]");
            var events = new SystemLogEntry[SystemLogger.Capacity];
            int count = SystemLogger.CopyRecent(events, out _);
            int written = 0;
            for (int i = 0; i < count && written < RecentErrorLimit; i++)
            {
                if (events[i].Level < SystemLogLevel.Error)
                    continue;
                text.AppendLine(SystemLogger.FormatMetadata(events[i]));
                written++;
            }

            if (written == 0)
                text.AppendLine("(no retained errors)");

            text.AppendLine("\n[LAST_CRASH]");
            if (CrashReportStore.TryGetSnapshot(out CrashSnapshot snapshot))
                CrashReportStore.AppendSnapshot(text, snapshot);
            else
                text.AppendLine("(no RAM snapshot available)");

            return text.ToString();
        }

        private static void AppendStorage(StringBuilder text, HardwareSnapshot info)
        {
            text.AppendLine("\n[STORAGE]");
            text.AppendLine("BlockDevices=" + info.StorageDeviceCount);
            text.AppendLine("Partitions=" + info.StoragePartitionCount);
            try
            {
                for (int i = 0; i < Math.Min(info.StorageDeviceCount, InventoryLimit); i++)
                {
                    var disk = StorageManager.GetDevice(i);
                    if (disk != null)
                        text.AppendLine("Disk" + i + " Blocks=" + disk.BlockCount + " BlockBytes=" + disk.BlockSize);
                }
                var partitions = StorageManager.Partitions;
                for (int i = 0; partitions != null && i < Math.Min(partitions.Count, InventoryLimit); i++)
                {
                    var partition = partitions[i];
                    text.AppendLine("Part" + i + " StartBlock=" + partition.StartSector +
                        " Blocks=" + partition.BlockCount + " BlockBytes=" + partition.BlockSize);
                }
                if (info.StorageDeviceCount > InventoryLimit || info.StoragePartitionCount > InventoryLimit)
                    text.AppendLine("InventoryTruncated=true");
            }
            catch
            {
                text.AppendLine("StorageInventory=unavailable");
            }
        }

        private static void AppendPci(StringBuilder text)
        {
            try
            {
                if (PciSysfsProvider.TryDiscover(out var devices) && devices != null)
                {
                    text.AppendLine("PciFunctions=" + devices.Count);
                    for (int i = 0; i < Math.Min(devices.Count, InventoryLimit); i++)
                    {
                        DeviceDescriptor node = devices[i];
                        if (node != null)
                            text.AppendLine("Pci" + i + " Vendor=" + node.VendorId.ToString("X4") +
                                " Device=" + node.DeviceId.ToString("X4") +
                                " Class=" + node.ClassCode.ToString("X2") + ":" + node.Subclass.ToString("X2"));
                    }
                    if (devices.Count > InventoryLimit)
                        text.AppendLine("PciInventoryTruncated=true");
                    return;
                }
            }
            catch { }

            text.AppendLine("PciInventory=unavailable");
        }

        private static void AppendDrivers(StringBuilder text)
        {
            text.AppendLine("\n[DRIVERS]");
#if ZONDERQ_COSMOS_INPUT_API
            try
            {
                text.AppendLine("Started=" + DriverDiagnostics.IsStarted);
                int count = DriverDiagnostics.NodeCount;
                text.AppendLine("Nodes=" + count);
                for (int i = 0; i < Math.Min(count, InventoryLimit); i++)
                {
                    if (!DriverDiagnostics.TryGetNode(i, out DeviceNodeInfo node))
                        continue;
                    string bus = node.BusName switch
                    {
                        "pci" => "pci", "usb" => "usb", "ps2" => "ps2", "platform" => "platform", _ => "other"
                    };
                    string state = node.State switch
                    {
                        DeviceNodeState.Bound => "bound",
                        DeviceNodeState.Unbound => "unbound",
                        DeviceNodeState.Pending => "pending",
                        _ => "retracted"
                    };
                    // Driver names are code identifiers assigned by the SDK, never a device description.
                    text.AppendLine("Node" + i + " Bus=" + bus + " State=" + state +
                        " Driver=" + DriverName(node.DriverName));
                }
                if (count > InventoryLimit)
                    text.AppendLine("InventoryTruncated=true");
                return;
            }
            catch { }
#endif
            text.AppendLine("DriverInventory=unavailable");
        }

        private static string DriverName(string name) => name switch
        {
            "AhciDriver" => "AhciDriver", "NvmeDriver" => "NvmeDriver", "VirtioBlkDriver" => "VirtioBlkDriver",
            "XhciDriver" => "XhciDriver", "EhciDriver" => "EhciDriver", "UsbHubDriver" => "UsbHubDriver",
            "UsbMassStorageDriver" => "UsbMassStorageDriver", "I8042Driver" => "I8042Driver",
            "Ps2KeyboardDriver" => "Ps2KeyboardDriver", "Ps2MouseDriver" => "Ps2MouseDriver",
            "UsbKeyboardDriver" => "UsbKeyboardDriver", "UsbMouseDriver" => "UsbMouseDriver",
            "PciHostDriver" => "PciHostDriver", "E1000EDriver" => "E1000EDriver",
            "VirtioNetDriver" => "VirtioNetDriver", "UsbTetheringDriver" => "UsbTetheringDriver",
            null or "" => "none",
            _ => "other"
        };

        private static void AppendNetwork(StringBuilder text)
        {
            text.AppendLine("\n[NETWORK]");
            text.AppendLine("Ready=" + Network.IsReady);
            try
            {
                var interfaces = Network.AllDetectedInterfaces;
                var active = Network.ActiveDevice;
                int count = interfaces.Count;
                text.AppendLine("DetectedInterfaces=" + count);
                for (int i = 0; i < Math.Min(count, InventoryLimit); i++)
                {
                    NetworkDeviceInfo device = interfaces[i];
                    if (device != null)
                        text.AppendLine("Interface" + i + " DriverSupported=" + device.DriverSupported +
                            " LinkUp=" + device.LinkUp + " Ready=" + device.Ready + " Active=" + (device == active));
                }
                if (count > InventoryLimit)
                    text.AppendLine("InventoryTruncated=true");
            }
            catch
            {
                text.AppendLine("NetworkInventory=unavailable");
            }
        }
    }
}
