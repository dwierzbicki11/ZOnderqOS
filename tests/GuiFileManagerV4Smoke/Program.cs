using System;
using ZonderqOS.GUI;

internal static class Program
{
    private static int assertions;

    private static void Assert(bool condition, string message)
    {
        assertions++;
        if (!condition)
            throw new InvalidOperationException("ASSERTION FAILED: " + message);
    }

    public static int Main()
    {
        TestBreadcrumbParsing();
        TestBreadcrumbTruncation();
        TestViewModes();
        TestResponsiveLayoutAcrossResolutions();
        Console.WriteLine("GuiFileManagerV4Smoke PASS (" + assertions + " assertions)");
        return 0;
    }

    private static void TestBreadcrumbParsing()
    {
        var buf = new BreadcrumbSegment[FileManagerBreadcrumbs.MaxSegments];

        int c0 = FileManagerBreadcrumbs.BuildSegments("/", buf);
        Assert(c0 == 1, "Root path produces 1 segment");
        Assert(buf[0].Label == "Root" && buf[0].FullPath == "/", "Root label and path");

        int c1 = FileManagerBreadcrumbs.BuildSegments("/root/Documents/Reports/", buf);
        Assert(c1 == 4, "Deep path produces 4 segments");
        Assert(buf[1].Label == "root" && buf[1].FullPath == "/root", "Segment 1");
        Assert(buf[2].Label == "Documents" && buf[2].FullPath == "/root/Documents", "Segment 2");
        Assert(buf[3].Label == "Reports" && buf[3].FullPath == "/root/Documents/Reports", "Segment 3");

        int c2 = FileManagerBreadcrumbs.BuildSegments("\\mnt//usb\\\\photos\\", buf);
        Assert(c2 == 4, "Backslashes and duplicate slashes normalized");
        Assert(buf[3].FullPath == "/mnt/usb/photos", "Normalized deep path");

        int c3 = FileManagerBreadcrumbs.BuildSegments(null, buf);
        Assert(c3 == 1 && buf[0].FullPath == "/", "Null path falls back to Root");
    }

    private static void TestBreadcrumbTruncation()
    {
        var raw = new BreadcrumbSegment[FileManagerBreadcrumbs.MaxSegments];
        var vis = new BreadcrumbSegment[FileManagerBreadcrumbs.MaxSegments];
        var xs = new int[FileManagerBreadcrumbs.MaxSegments];
        var ws = new int[FileManagerBreadcrumbs.MaxSegments];

        int rawCount = FileManagerBreadcrumbs.BuildSegments("/root/Documents/Projects/ZonderqOS/Kernel/GUI/Apps", raw);
        Assert(rawCount == 8, "8 segments built");

        // Wide layout fits all 8
        int wideCount = FileManagerBreadcrumbs.ComputeVisibleLayout(raw, rawCount, 1000, 7, 10, 14, vis, xs, ws);
        Assert(wideCount == 8, "Wide bar shows all 8 segments");
        Assert(vis[wideCount - 1].FullPath == "/root/Documents/Projects/ZonderqOS/Kernel/GUI/Apps", "Last segment preserved");

        // Narrow layout (800x600 window) inserts ellipsis and keeps Root + trailing segments within width
        int narrowW = 240;
        int narrowCount = FileManagerBreadcrumbs.ComputeVisibleLayout(raw, rawCount, narrowW, 7, 10, 14, vis, xs, ws);
        Assert(narrowCount >= 3, "Narrow bar shows Root + ... + trailing");
        Assert(vis[0].FullPath == "/", "First visible segment is Root");
        Assert(vis[1].IsEllipsis && vis[1].Label == "...", "Second visible segment is ellipsis");
        Assert(vis[narrowCount - 1].Label == "Apps", "Current folder always visible");
        for (int i = 0; i < narrowCount; i++)
        {
            Assert(xs[i] >= 0 && ws[i] > 0 && xs[i] + ws[i] <= narrowW, "Pill stays within availableWidth");
            if (i > 0)
                Assert(xs[i] >= xs[i - 1] + ws[i - 1], "Pills never overlap");
        }

        // Ultra-narrow fallback never crashes or returns negative coords
        int tinyCount = FileManagerBreadcrumbs.ComputeVisibleLayout(raw, rawCount, 60, 7, 10, 14, vis, xs, ws);
        Assert(tinyCount == 1 && xs[0] == 0 && ws[0] <= 60, "Tiny width falls back to single clamped segment");
        int zeroCount = FileManagerBreadcrumbs.ComputeVisibleLayout(raw, rawCount, 0, 7, 10, 14, vis, xs, ws);
        Assert(zeroCount == 0, "Zero width produces 0 segments");
    }

    private static void TestViewModes()
    {
        Assert(FileManagerViewLayout.GetLabel(FileManagerViewMode.Grid) == "Grid", "Grid label");
        Assert(FileManagerViewLayout.GetLabel(FileManagerViewMode.List) == "List", "List label");
        Assert(FileManagerViewLayout.GetLabel(FileManagerViewMode.Details) == "Details", "Details label");
        Assert(FileManagerViewLayout.Next(FileManagerViewMode.Grid) == FileManagerViewMode.List, "Grid->List");
        Assert(FileManagerViewLayout.Next(FileManagerViewMode.List) == FileManagerViewMode.Details, "List->Details");
        Assert(FileManagerViewLayout.Next(FileManagerViewMode.Details) == FileManagerViewMode.Grid, "Details->Grid");
    }

    private static void TestResponsiveLayoutAcrossResolutions()
    {
        // Tiny 300x170 client: command bar hidden, inspector hidden
        Assert(!FileManagerViewLayout.ShouldShowCommandBar(112, 88), "Tiny client hides command bar");
        Assert(FileManagerViewLayout.GetCommandBarOffset(112, 88) == 0, "Tiny client 0 offset");
        var tinyInsp = FileManagerViewLayout.ComputeInspector(184, 112, 300, 170);
        Assert(!tinyInsp.Visible && tinyInsp.ContentWidth == 112, "Tiny client hides inspector");

        // 800x600 desktop -> client ~744x454: command bar visible, inspector hidden for breathing room
        int gridW800 = 744 - 176 - 12;
        int gridH800 = 454 - 24 - 50 - 8;
        Assert(FileManagerViewLayout.ShouldShowCommandBar(gridW800, gridH800), "800x600 shows command bar");
        var insp800 = FileManagerViewLayout.ComputeInspector(184, gridW800, 744, 454);
        Assert(!insp800.Visible && insp800.ContentWidth == gridW800, "800x600 hides inspector");

        // 1360x768 desktop -> client ~1120x582: command bar + inspector visible
        int gridW1360 = 1120 - 176 - 12;
        int gridH1360 = 582 - 24 - 50 - 8;
        Assert(FileManagerViewLayout.ShouldShowCommandBar(gridW1360, gridH1360), "1360x768 shows command bar");
        var insp1360 = FileManagerViewLayout.ComputeInspector(184, gridW1360, 1120, 582);
        Assert(insp1360.Visible, "1360x768 shows inspector");
        Assert(insp1360.Width == 244, "1360x768 inspector width 244");
        Assert(insp1360.ContentWidth + insp1360.Width + FileManagerViewLayout.InspectorGap == gridW1360, "Exact horizontal budget 1360");

        // 1920x1080 desktop -> client ~1380x750: command bar + wider inspector visible
        int gridW1920 = 1380 - 176 - 12;
        int gridH1920 = 750 - 24 - 50 - 8;
        Assert(FileManagerViewLayout.ShouldShowCommandBar(gridW1920, gridH1920), "1920x1080 shows command bar");
        var insp1920 = FileManagerViewLayout.ComputeInspector(184, gridW1920, 1380, 750);
        Assert(insp1920.Visible && insp1920.Width == 272, "1920x1080 shows 272px inspector");
        Assert(insp1920.ContentWidth + insp1920.Width + FileManagerViewLayout.InspectorGap == gridW1920, "Exact horizontal budget 1920");
    }
}
