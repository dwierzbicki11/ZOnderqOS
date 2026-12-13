using System.Collections.Generic;
using Cosmos.Kernel.System.Storage;
using ZonderqOS.Hardware;
using ZonderqOS.Storage;
using ZonderqOS.SystemCore;

namespace ZonderqOS.Platform
{
    /// <summary>
    /// x86-64 platform diagnostics counterpart (no-op for SystemDoctor checks to
    /// preserve existing x64 behavior; provides summary output for platdiag).
    /// </summary>
    public static class PlatformDiagnostics
    {
        public static void RunHealthChecks(List<SystemCheckResult> results)
        {
        }

        public static List<string> BuildReportLines()
        {
            var lines = new List<string>(12);
            CpuHardwareInfo cpu = CpuHardwareInfo.Detect();
            lines.Add("=== ZonderqOS x86-64 Platform Diagnostics ===");
            lines.Add("Architecture:  " + cpu.Architecture);
            lines.Add("Firmware:      " + LimineBootMediaDetector.FirmwareModeName);
            lines.Add("CPU:           " + cpu.Brand + " (" + cpu.Vendor + ")");
            lines.Add("Memory:        Usable=" + (PhysicalMemoryDetector.UsableBytes / (1024UL * 1024UL)) +
                      " MiB (Low<4G=" + (PhysicalMemoryDetector.LowMemUsableBytes / (1024UL * 1024UL)) +
                      " MiB, High>=4G=" + (PhysicalMemoryDetector.HighMemUsableBytes / (1024UL * 1024UL)) + " MiB)");
            lines.Add("Storage:       CosmosDevices=" + StorageManager.DeviceCount);
            return lines;
        }

        public static void DumpToSerial(List<string> lines)
        {
            if (lines == null) return;
            for (int i = 0; i < lines.Count; i++)
            {
                X64.SerialMemoryTelemetry.WriteAscii("[PLATDIAG] ");
                X64.SerialMemoryTelemetry.WriteAscii(lines[i]);
                X64.SerialMemoryTelemetry.WriteChar('\n');
            }
        }
    }
}
