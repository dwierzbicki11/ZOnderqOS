using System;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Storage;
using Cosmos.Kernel.System.FileSystem;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI.Apps
{
    public sealed class StorageInfoApp : SettingsToolWindow
    {
        private const int MaxItems = 16;
        private readonly string[] names = new string[MaxItems];
        private readonly string[] descriptions = new string[MaxItems];
        private readonly string[] values = new string[MaxItems];
        private int itemCount;
        private int viewMode; // 0 devices, 1 partitions, 2 mounts
        private int offset;

        public StorageInfoApp(int x, int y)
            : base("Disks and partitions", "Data storage - ZOnderqOS", x, y, 940, 620)
        {
            RefreshData();
        }

        protected override IconType HeaderIcon => IconType.DiskManager;

        protected override void RenderContent(Canvas canvas)
        {
            string mode = viewMode == 0 ? "DEVICES" : viewMode == 1 ? "PARTITIONS" : "MOUNTS";
            DrawRow(canvas, 0, IconType.Folder,
                "VIEW", "Click to cycle: devices / partitions / mounts", mode, Accent);

            for (int row = 1; row <= 6; row++)
            {
                int index = offset + row - 1;
                if (index < itemCount)
                {
                    DrawRow(canvas, row, IconType.Folder,
                        names[index] ?? "N/A", descriptions[index] ?? string.Empty,
                        values[index] ?? string.Empty, Text);
                }
                else
                {
                    DrawRow(canvas, row, IconType.File,
                        row == 1 && itemCount == 0 ? "NO DATA" : "-",
                        row == 1 && itemCount == 0 ? "No items in this view" : string.Empty,
                        string.Empty, Muted);
                }
            }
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
                    LoadDevices();
                else if (viewMode == 1)
                    LoadPartitions();
                else
                    LoadMounts();
            }
            catch
            {
                itemCount = 0;
            }

            int maxOffset = System.Math.Max(0, itemCount - 6);
            if (offset > maxOffset)
                offset = maxOffset;
        }

        private void LoadDevices()
        {
            int count = StorageManager.DeviceCount;
            for (int i = 0; i < count && itemCount < MaxItems; i++)
            {
                var device = StorageManager.GetDevice(i);
                if (device == null)
                    continue;

                ulong blockSize = device.BlockSize > 0 ? (ulong)device.BlockSize : 0UL;
                ulong sizeMb = blockSize > 0UL
                    ? ((ulong)device.BlockCount * blockSize) / 1024UL / 1024UL
                    : 0UL;
                names[itemCount] = device.Name;
                descriptions[itemCount] = "BLOCK DEVICE  |  BLOCK " + blockSize + " B";
                values[itemCount] = sizeMb + " MB";
                itemCount++;
            }
        }

        private void LoadPartitions()
        {
            if (StorageManager.Partitions == null)
                return;

            int count = StorageManager.Partitions.Count;
            for (int i = 0; i < count && itemCount < MaxItems; i++)
            {
                Partition part = StorageManager.Partitions[i];
                if (part == null)
                    continue;

                ulong blockSize = part.BlockSize > 0 ? (ulong)part.BlockSize : 0UL;
                ulong sizeMb = blockSize > 0UL
                    ? ((ulong)part.BlockCount * blockSize) / 1024UL / 1024UL
                    : 0UL;
                string mount = global::ZonderqOS.GUI.StorageMountManager.GetMountPoint(i);
                string hostName = (part.Host != null && !string.IsNullOrEmpty(part.Host.Name))
                    ? part.Host.Name
                    : "N/A";
                names[itemCount] = part.Name;
                descriptions[itemCount] = "HOST " + hostName + "  |  LBA " + part.StartSector;
                values[itemCount] = string.IsNullOrEmpty(mount) ? sizeMb + " MB" : sizeMb + " MB  " + mount;
                itemCount++;
            }
        }

        private void LoadMounts()
        {
            if (VfsManager.Mounts == null)
                return;

            foreach (VfsMount mount in VfsManager.Mounts)
            {
                if (itemCount >= MaxItems)
                    break;
                if (mount == null)
                    continue;
                names[itemCount] = mount.MountPoint;
                descriptions[itemCount] = "VFS " + mount.Name;
                values[itemCount] = "SRC " + mount.Source;
                itemCount++;
            }
        }

        protected override void OnClick(int mouseX, int mouseY)
        {
            int row = HitRow(mouseX, mouseY, 7);
            if (row == 0)
            {
                viewMode++;
                if (viewMode > 2)
                    viewMode = 0;
                offset = 0;
                RefreshData();
                SetStatus("STORAGE VIEW CHANGED", Accent);
                return;
            }

            if (row >= 1 && row <= 6)
            {
                int index = offset + row - 1;
                if (index < itemCount)
                    SetStatus("ITEM SELECTED - INFORMATION IS READ-ONLY", Good);
            }
        }

        protected override void OnScroll(int steps)
        {
            offset = System.Math.Max(0, System.Math.Min(System.Math.Max(0, itemCount - 6), offset + steps));
        }

        protected override void OnKeyboard(KeyEvent key)
        {
            if (key.Key == ConsoleKeyEx.RightArrow)
            {
                if (offset + 6 < itemCount)
                    offset++;
            }
            else if (key.Key == ConsoleKeyEx.LeftArrow)
            {
                if (offset > 0)
                    offset--;
            }
        }
    }
}
