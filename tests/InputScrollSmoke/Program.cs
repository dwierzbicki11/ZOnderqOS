using System;
using ZonderqOS.Drivers.UsbHid;
using ZonderqOS.GUI;

// MouseManager is stubbed (the real one lives in Cosmos); ScrollInput and the HID parser are production code.
namespace Cosmos.Kernel.System.Input
{
    public static class MouseManager
    {
        public static int ScrollDelta { get; set; }
    }
}

internal static class Program
{
    private static int failures;

    private static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok) failures++;
    }

    private static byte[] Hex(string s)
    {
        string[] p = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        byte[] b = new byte[p.Length];
        for (int i = 0; i < p.Length; i++) b[i] = Convert.ToByte(p[i], 16);
        return b;
    }

    private static int Main()
    {
        // Classic 3 button + wheel mouse.
        HidMouseReportLayout m = HidMouseReportLayout.Parse(Hex(
            "05 01 09 02 A1 01 09 01 A1 00 05 09 19 01 29 03 15 00 25 01 95 03 75 01 81 02 95 01 75 05 81 03 " +
            "05 01 09 30 09 31 09 38 15 81 25 7F 75 08 95 03 81 06 C0 C0"));
        Check(m.Valid && !m.UsesReportId, "wheel mouse valid, no report id");
        Check(m.ButtonsBit == 0 && m.ButtonCount == 3, "buttons at bit 0, 3 of them");
        Check(m.XBit == 8 && m.XSize == 8 && m.XSigned, "x at bit 8");
        Check(m.YBit == 16 && m.YSize == 8, "y at bit 16");
        Check(m.WheelBit == 24 && m.WheelSize == 8 && m.WheelSigned, "wheel at bit 24");
        Check(m.MinReportBytes == 4, "min report 4 bytes");
        byte[] rep = { 0x05, 0xFE, 0x02, 0xFF };
        Check(HidMouseReportLayout.ReadField(rep, m.ButtonsBit, 3, false) == 5, "buttons 101");
        Check(HidMouseReportLayout.ReadField(rep, m.XBit, 8, true) == -2, "x = -2");
        Check(HidMouseReportLayout.ReadField(rep, m.WheelBit, 8, true) == -1, "wheel = -1");

        // Report-id mouse, 12-bit XY and AC Pan (like many gaming / Logitech mice).
        HidMouseReportLayout g = HidMouseReportLayout.Parse(Hex(
            "05 01 09 02 A1 01 85 02 09 01 A1 00 05 09 19 01 29 05 15 00 25 01 95 05 75 01 81 02 95 01 75 03 81 01 " +
            "05 01 09 30 09 31 16 01 F8 26 FF 07 75 0C 95 02 81 06 09 38 15 81 25 7F 75 08 95 01 81 06 " +
            "05 0C 0A 38 02 15 81 25 7F 75 08 95 01 81 06 C0 C0"));
        Check(g.Valid && g.UsesReportId && g.ReportId == 2, "report-id mouse");
        Check(g.XBit == 8 && g.XSize == 12 && g.YBit == 20 && g.YSize == 12, "12-bit x/y");
        Check(g.WheelBit == 32 && g.PanBit == 40, "wheel and pan after xy");
        Check(g.MinReportBytes == 7, "min 7 bytes with id");

        // Keyboard descriptor: not a mouse.
        HidMouseReportLayout k = HidMouseReportLayout.Parse(Hex(
            "05 01 09 06 A1 01 05 07 19 E0 29 E7 15 00 25 01 75 01 95 08 81 02 95 01 75 08 81 01 95 06 75 08 15 00 25 65 05 07 19 00 29 65 81 00 C0"));
        Check(!k.Valid, "keyboard rejected");

        // Absolute tablet (no relative flag): rejected.
        HidMouseReportLayout t = HidMouseReportLayout.Parse(Hex(
            "05 01 09 02 A1 01 09 01 A1 00 05 09 19 01 29 03 15 00 25 01 95 03 75 01 81 02 95 01 75 05 81 01 " +
            "05 01 09 30 09 31 15 00 26 FF 7F 35 00 46 FF 7F 75 10 95 02 81 02 C0 C0"));
        Check(!t.Valid, "absolute tablet rejected");

        Check(!HidMouseReportLayout.Parse(new byte[] { 0x05 }).Valid, "truncated descriptor does not throw");
        Check(!HidMouseReportLayout.Parse(ReadOnlySpan<byte>.Empty).Valid, "empty descriptor");

        // ScrollInput.
        Cosmos.Kernel.System.Input.MouseManager.ScrollDelta = 500;       // stale value before the GUI started
        Check(ScrollInput.TakeFrameDelta() == 0, "baseline swallows stale delta");
        Cosmos.Kernel.System.Input.MouseManager.ScrollDelta += 2;
        Check(ScrollInput.TakeFrameDelta() == 240, "two notches = 240 units");
        Check(ScrollInput.TakeFrameDelta() == 0, "no new data = 0");
        Cosmos.Kernel.System.Input.MouseManager.ScrollDelta -= 1000;
        Check(ScrollInput.TakeFrameDelta() == -ScrollInput.MaxNotchesPerFrame * 120, "burst is clamped to the frame maximum");
        ScrollInput.AddFine(30); ScrollInput.AddFine(30);
        Check(ScrollInput.TakeFrameDelta() == 60, "fine units add up");
        ScrollInput.AddFine(1 << 28);
        Check(ScrollInput.TakeFrameDelta() == ScrollInput.MaxNotchesPerFrame * 120, "huge fine value is clamped");

        int rest = 0;
        Check(ScrollInput.ToSteps(120, 3, ref rest) == 3 && rest == 0, "1 notch = 3 lines");
        rest = 0;
        int sum = 0;
        for (int i = 0; i < 8; i++) sum += ScrollInput.ToSteps(15, 3, ref rest);
        Check(sum == 3 && rest == 0, "eight 15-unit touchpad ticks add up to 3 lines (remainder carried)");
        Check(ScrollInput.ToSteps(-120, 1) == -1 && ScrollInput.ToSteps(10, 1) == 1, "stateless variant moves at least one step");

        Console.WriteLine(failures == 0 ? "ALL PASS" : failures + " FAILED");
        return failures == 0 ? 0 : 1;
    }
}
