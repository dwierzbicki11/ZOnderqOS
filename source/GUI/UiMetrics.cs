namespace ZonderqOS.GUI
{
    /// <summary>Shared Gen3 desktop dimensions. Keep hit boxes rectangular for compatibility.</summary>
    internal static class UiMetrics
    {
        // Gen3 density scale. Values deliberately remain integral: the Cosmos
        // software canvas has no sub-pixel layout and hit boxes must match paint.
        internal const int SpaceXs = 4;
        internal const int SpaceSm = 8;
        internal const int SpaceMd = 12;
        internal const int SpaceLg = 16;
        internal const int SpaceXl = 24;
        internal const int ControlHeight = 34;
        internal const int CompactControlHeight = 30;
        internal const int TouchTarget = 40;

        internal const int WindowRadius = 12;
        internal const int MenuRadius = 12;
        internal const int CardRadius = 10;
        internal const int ButtonRadius = 8;
        internal const int TileRadius = 7;
        internal const int InputRadius = 7;
        internal const int WindowShadow = 5;
        internal const int HeaderHeight = 40;
        internal const int SidebarWidth = 210;
        internal const int ScrollBarWidth = 10;
        internal const int MinimumWindowWidth = 320;
        internal const int MinimumWindowHeight = 220;

        internal static int ResponsiveMargin(int width)
        {
            if (width >= 1600) return SpaceXl;
            if (width >= 1000) return SpaceLg;
            return SpaceSm;
        }

        internal static int ResponsiveSidebar(int width)
        {
            if (width < 620) return 0;
            if (width < 900) return 176;
            return SidebarWidth;
        }
    }
}
