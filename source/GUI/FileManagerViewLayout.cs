using System;

namespace ZonderqOS.GUI
{
    public enum FileManagerViewMode
    {
        Grid = 0,
        List = 1,
        Details = 2
    }

    public readonly struct FileManagerInspectorMetrics
    {
        public readonly bool Visible;
        public readonly int X;
        public readonly int Width;
        public readonly int ContentWidth;

        public FileManagerInspectorMetrics(bool visible, int x, int width, int contentWidth)
        {
            Visible = visible;
            X = x;
            Width = width;
            ContentWidth = contentWidth;
        }
    }

    public static class FileManagerViewLayout
    {
        public const int CommandBarHeightV4 = 40;
        public const int InspectorGap = 8;

        public static string GetLabel(FileManagerViewMode mode)
        {
            switch (mode)
            {
                case FileManagerViewMode.List: return "List";
                case FileManagerViewMode.Details: return "Details";
                default: return "Grid";
            }
        }

        public static FileManagerViewMode Next(FileManagerViewMode mode)
        {
            int next = ((int)mode + 1) % 3;
            return (FileManagerViewMode)next;
        }

        public static bool ShouldShowCommandBar(int contentWidth, int contentHeight)
        {
            return contentWidth >= 320 && contentHeight >= 152;
        }

        public static int GetCommandBarOffset(int contentWidth, int contentHeight)
        {
            return ShouldShowCommandBar(contentWidth, contentHeight) ? CommandBarHeightV4 + 6 : 0;
        }

        public static FileManagerInspectorMetrics ComputeInspector(
            int contentX,
            int availableContentWidth,
            int viewWidth,
            int viewHeight)
        {
            if (availableContentWidth <= 0)
                return new FileManagerInspectorMetrics(false, contentX, 0, 0);

            if (viewWidth < 920 || viewHeight < 340 || availableContentWidth < 560)
                return new FileManagerInspectorMetrics(false, contentX, 0, availableContentWidth);

            int inspectorWidth = viewWidth >= 1240 ? 272 : (viewWidth >= 1060 ? 244 : 220);
            if (availableContentWidth - inspectorWidth - InspectorGap < 340)
                return new FileManagerInspectorMetrics(false, contentX, 0, availableContentWidth);

            int mainWidth = availableContentWidth - inspectorWidth - InspectorGap;
            return new FileManagerInspectorMetrics(true, contentX + mainWidth + InspectorGap, inspectorWidth, mainWidth);
        }
    }
}
