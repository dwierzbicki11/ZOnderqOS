using System;
using System.Collections.Generic;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI.Apps
{
    public enum AppCategory
    {
        System = 1,
        Tools = 2,
        Files = 3,
        Games = 4
    }

    public enum StartMenuPlacement
    {
        None = 0,
        Pinned = 1,
        Tool = 2
    }

    public static class AppIds
    {
        public const string Terminal = "terminal";
        public const string FileManager = "file-manager";
        public const string Notepad = "notepad";
        public const string ImageViewer = "image-viewer";
        public const string Calculator = "calculator";
        public const string Calendar = "calendar";
        public const string NetworkCenter = "network-center";
        public const string DiskManager = "disk-manager";
        public const string TaskManager = "task-manager";
        public const string Settings = "settings";
        public const string ConfigManager = "config-manager";
        public const string Diagnostics = "diagnostics";
        public const string EventViewer = "event-viewer";
        public const string About = "about";
        public const string AppCenter = "app-center";
        public const string Minesweeper = "minesweeper";
        public const string Snake = "snake";
        public const string Tetris = "tetris";
        public const string Paint = "paint";
        public const string Screenshot = "screenshot";
        public const string HexViewer = "hex-viewer";
        public const string MusicPlayer = "music-player";
        public const string Breakout = "breakout";
        public const string Game2048 = "game-2048";
        public const string ThemeStudio = "theme-studio";
        public const string Solitaire = "solitaire";
        public const string Demo3D = "demo-3d";
        public const string Timer = "timer";
        public const string BasicIde = "basic-ide";
        public const string SpaceInvaders = "space-invaders";
        public const string PassVault = "pass-vault";
        public const string SysBenchmark = "sys-benchmark";
        public const string SpriteStudio = "sprite-studio";
        public const string SecurityCenter = "security-center";
        public const string SystemUpdater = "system-updater";
        public const string QuickNotes = "quick-notes";
        public const string Chiptune = "chiptune";
        public const string Battleship = "battleship";
        public const string Welcome = "welcome";
        public const string Installer = "zonderq-installer";
        public const string WebBrowser = "web-browser";
    }

    public sealed class AppDescriptor
    {
        public string Id { get; }
        public string Name { get; }
        public string MenuName { get; }
        public string DesktopName { get; }
        public string Description { get; }
        public AppCategory Category { get; }
        public IconType Icon { get; }
        public StartMenuPlacement StartPlacement { get; }
        public int StartOrder { get; }
        public int DesktopOrder { get; }
        public bool ShowInAppCenter { get; }
        public Action Launcher { get; }

        public AppDescriptor(
            string id,
            string name,
            string menuName,
            string desktopName,
            string description,
            AppCategory category,
            IconType icon,
            Action launcher,
            StartMenuPlacement startPlacement,
            int startOrder,
            int desktopOrder,
            bool showInAppCenter)
        {
            Id = id ?? string.Empty;
            Name = name ?? string.Empty;
            MenuName = string.IsNullOrEmpty(menuName) ? Name : menuName;
            DesktopName = string.IsNullOrEmpty(desktopName) ? Name : desktopName;
            Description = description ?? string.Empty;
            Category = category;
            Icon = icon;
            Launcher = launcher;
            StartPlacement = startPlacement;
            StartOrder = startOrder;
            DesktopOrder = desktopOrder;
            ShowInAppCenter = showInAppCenter;
        }

        public bool Launch()
        {
            if (Launcher == null)
                return false;

            try
            {
                Launcher();
                return true;
            }
            catch (Exception ex)
            {
                string appName = string.IsNullOrEmpty(Name) ? Id : Name;
                string err = ex != null ? ex.Message : "Unknown launch error";
                try
                {
                    global::ZonderqOS.SystemLogger.Log(
                        global::ZonderqOS.SystemLogLevel.Error,
                        "APP-LAUNCH",
                        "Failed to launch application '" + appName + "': " + err);
                    global::ZonderqOS.NotificationService.Post(
                        global::ZonderqOS.NotificationKind.Warning,
                        "APP LAUNCH FAILED",
                        appName,
                        "Could not open application: " + err);
                }
                catch
                {
                }
                return false;
            }
        }
    }

    /// <summary>
    /// Session-local source of truth for built-in GUI applications. App metadata and
    /// launch actions are registered once by GuiManager, then reused by Start Menu,
    /// desktop shortcuts and App Center.
    /// </summary>
    public sealed class AppRegistry
    {
        private readonly List<AppDescriptor> applications = new List<AppDescriptor>(16);

        public int Count
        {
            get { return applications.Count; }
        }

        public AppDescriptor GetAt(int index)
        {
            if (index < 0 || index >= applications.Count)
                return null;
            return applications[index];
        }

        public bool Register(AppDescriptor descriptor)
        {
            if (descriptor == null || string.IsNullOrWhiteSpace(descriptor.Id) || descriptor.Launcher == null)
                return false;

            for (int i = 0; i < applications.Count; i++)
            {
                if (string.Equals(applications[i].Id, descriptor.Id, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            applications.Add(descriptor);
            return true;
        }

        public AppDescriptor Find(string id)
        {
            if (string.IsNullOrEmpty(id))
                return null;

            for (int i = 0; i < applications.Count; i++)
            {
                AppDescriptor descriptor = applications[i];
                if (string.Equals(descriptor.Id, id, StringComparison.OrdinalIgnoreCase))
                    return descriptor;
            }

            return null;
        }

        public bool Launch(string id)
        {
            AppDescriptor descriptor = Find(id);
            return descriptor != null && descriptor.Launch();
        }

        public int AppCenterCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < applications.Count; i++)
                {
                    if (applications[i].ShowInAppCenter)
                        count++;
                }
                return count;
            }
        }
    }
}
