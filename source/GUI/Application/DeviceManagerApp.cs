using System;
using System.Collections.Generic;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Storage;
using ZonderqOS.GUI.Icons;
using ZonderqOS.Hardware;
using ZonderqOS.Platform;
using ZonderqOS.SystemCore;

namespace ZonderqOS.GUI.Apps
{
    public sealed class DeviceManagerApp : SettingsToolWindow
    {
        private const int MaxItems = 8;
        private readonly string[] names = new string[MaxItems];
        private readonly string[] descriptions = new string[MaxItems];
        private readonly string[] values = new string[MaxItems];
        private int itemCount;
        private int viewMode; // 0 network, 1 storage, 2 pci & usb bus, 3 audio & graphics
        private int selectedIndex;

        public DeviceManagerApp(int x, int y)
            : base("Device Manager", "System devices & Hardware Inspector - ZOnderqOS", x, y, 940, 620)
        {
            RefreshData();
        }

        private string GetCategoryLabel()
        {
            return viewMode switch
            {
                0 => "NETWORK",
                1 => "STORAGE",
                2 => "PCI & USB BUS",
                3 => "AUDIO & GRAPHICS",
                _ => "NETWORK"
            };
        }

        protected override IconType HeaderIcon => IconType.Settings;

        protected override void RenderContent(Canvas canvas)
        {
            DrawRow(canvas, 0, IconType.Settings,
                "CATEGORY", "Click to cycle: NETWORK -> STORAGE -> PCI & USB -> AUDIO & GRAPHICS",
                GetCategoryLabel(), Accent);

            for (int row = 1; row <= 5; row++)
            {
                int index = row - 1;
                if (index < itemCount)
                {
                    bool selected = index == selectedIndex;
                    DrawRow(canvas, row, viewMode == 1 ? IconType.Folder : IconType.Settings,
                        names[index], descriptions[index], values[index], selected ? Accent : Text);
                }
                else
                {
                    DrawRow(canvas, row, IconType.File,
                        index == 0 && itemCount == 0 ? "NO DEVICES" : "-",
                        string.Empty, string.Empty, Muted);
                }
            }

            string actionTitle = viewMode == 0 ? "SET ACTIVE INTERFACE"
                : viewMode == 1 ? "RESCAN PARTITIONS"
                : "EXPORT HW COMPAT REPORT";
            string actionDesc = viewMode == 0 ? "Apply the saved IPv4 profile to the selected adapter"
                : viewMode == 1 ? "No formatting; rescan the partition table only"
                : "Save Hardware Compatibility Report to /updates or /var/log";

            DrawRow(canvas, 6, IconType.Refresh,
                actionTitle,
                actionDesc,
                (itemCount > 0 || viewMode >= 2) ? "EXECUTE" : "NONE",
                (itemCount > 0 || viewMode >= 2) ? Warning : Muted);
        }

        protected override void RefreshData()
        {
            for (int i = 0; i < MaxItems; i++)
            {
                names[i] = null;
                descriptions[i] = null;
                values[i] = null;
            }
            itemCount = 0;

            try
            {
                if (viewMode == 0)
                {
                    global::ZonderqOS.Network.Refresh();
                    var allNics = global::ZonderqOS.Network.AllDetectedInterfaces;
                    for (int i = 0; i < allNics.Count && itemCount < MaxItems; i++)
                    {
                        var device = allNics[i];
                        if (device == null)
                            continue;

                        names[itemCount] = device.Name + " (" + device.HardwareModel + ")";
                        descriptions[itemCount] = device.DriverSupported
                            ? ("MAC " + device.MacAddress + " | IP " + device.IpAddress + " | " + global::ZonderqOS.Network.GetTrafficCountersSummary())
                            : ("PCI " + device.PciAddress + " [" + device.VendorDeviceId + "] | No Cosmos " + ZonderqOS.SystemCore.KernelBuildInfo.CosmosSdkVersion + " driver bound");
                        bool active = device == global::ZonderqOS.Network.ActiveDevice;
                        values[itemCount] = !device.DriverSupported ? "NO DRIVER"
                            : (active ? "ACTIVE" : device.LinkUp ? "LINK UP" : device.Ready ? "READY" : "OFFLINE");
                        if (active)
                            selectedIndex = itemCount;
                        itemCount++;
                    }
                }
                else if (viewMode == 1)
                {
                    int count = StorageManager.DeviceCount;
                    for (int i = 0; i < count && itemCount < MaxItems; i++)
                    {
                        var device = StorageManager.GetDevice(i);
                        if (device == null)
                            continue;

                        ulong sizeMb = device.BlockCount * device.BlockSize / 1024UL / 1024UL;
                        names[itemCount] = device.Name;
                        descriptions[itemCount] = "BLOCK " + device.BlockSize + " B";
                        values[itemCount] = sizeMb + " MB";
                        itemCount++;
                    }
                }
                else if (viewMode == 2)
                {
                    List<DeviceDescriptor> pciList;
                    if (PciSysfsProvider.TryDiscover(out pciList) && pciList != null)
                    {
                        for (int i = 0; i < pciList.Count && itemCount < MaxItems; i++)
                        {
                            var d = pciList[i];
                            if (d == null) continue;
                            names[itemCount] = "PCI " + d.Id.Address + " [" + d.VendorId.ToString("X4") + ":" + d.DeviceId.ToString("X4") + "]";
                            descriptions[itemCount] = "Class " + d.ClassCode.ToString("X2") + ":" + d.Subclass.ToString("X2") + " | ProgIF " + d.ProgrammingInterface.ToString("X2");
                            values[itemCount] = "DETECTED";
                            itemCount++;
                        }
                    }
                }
                else
                {
                    names[itemCount] = "Framebuffer Graphics (32-bit Linear GOP)";
                    descriptions[itemCount] = ZonderqOS.GUI.Graphics3D.SoftwareRenderer3D.ProbeHardware3DCapability();
                    values[itemCount] = "SW RENDER";
                    itemCount++;

                    names[itemCount] = "Audio Controller Inventory";
                    descriptions[itemCount] = AudioPciDiagnostics.GetAudioSubsystemSummary();
                    values[itemCount] = "INSPECTED";
                    itemCount++;
                }
            }
            catch
            {
                itemCount = 0;
            }

            if (selectedIndex >= itemCount)
                selectedIndex = itemCount > 0 ? itemCount - 1 : 0;
        }

        protected override void OnClick(int mouseX, int mouseY)
        {
            int row = HitRow(mouseX, mouseY, 7);
            if (row == 0)
            {
                viewMode = (viewMode + 1) % 4;
                selectedIndex = 0;
                RefreshData();
                SetStatus("DEVICE CATEGORY CHANGED: " + GetCategoryLabel(), Accent);
                return;
            }

            if (row >= 1 && row <= 5)
            {
                int index = row - 1;
                if (index < itemCount)
                {
                    selectedIndex = index;
                    SetStatus("DEVICE SELECTED", Good);
                }
                return;
            }

            if (row != 6)
                return;

            if (viewMode == 0 && itemCount > 0)
            {
                bool ok = false;
                try
                {
                    ok = global::ZonderqOS.Network.SetActiveDevice(selectedIndex);
                }
                catch
                {
                    ok = false;
                }
                RefreshData();
                SetStatus(ok ? "ACTIVE INTERFACE CHANGED" : "FAILED TO CONFIGURE ADAPTER",
                    ok ? Good : Danger);
            }
            else if (viewMode == 1 && itemCount > 0)
            {
                try
                {
                    var device = StorageManager.GetDevice(selectedIndex);
                    if (device == null)
                    {
                        SetStatus("NO DISK SELECTED", Danger);
                        return;
                    }
                    StorageManager.RescanPartitions(device);
                    RefreshData();
                    SetStatus("PARTITION TABLE RELOADED", Good);
                }
                catch
                {
                    SetStatus("DISK RESCAN FAILED", Danger);
                }
            }
            else if (viewMode >= 2)
            {
                if (HardwareCompatibilityReporter.TryExportReport(out string path))
                    SetStatus("HW COMPAT REPORT SAVED: " + path, Good);
                else
                    SetStatus("REPORT GENERATED (" + path + ")", Warning);
            }
        }
    }
}
