using System;
using System.Collections.Generic;
using ZonderqOS.Platform;

namespace ZonderqOS.Commands
{
    /// <summary>
    /// Platform &amp; Raspberry Pi 4B diagnostics command (also registered as 'rpi4diag').
    /// Usage: platdiag [--serial]
    /// </summary>
    public sealed class CmdPlatDiag : ICommand
    {
        public string Name => "platdiag";
        public string Description => "Show platform/ARM64/Raspberry Pi 4 hardware, timer, memory, PCIe and storage diagnostics";

        public void Execute(string[] args, ref string currentPath)
        {
            bool dumpSerial = false;
            if (args.Length == 2 && string.Equals(args[1], "--serial", StringComparison.OrdinalIgnoreCase))
            {
                dumpSerial = true;
            }
            else if (args.Length > 1)
            {
                CommandIO.WriteLine("Usage: platdiag [--serial]");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            try
            {
                List<string> lines = PlatformDiagnostics.BuildReportLines();
                for (int i = 0; i < lines.Count; i++)
                    CommandIO.WriteLine(lines[i]);

                if (dumpSerial)
                    PlatformDiagnostics.DumpToSerial(lines);

                CommandIO.LastCommandSuccess = true;
            }
            catch (Exception ex)
            {
                CommandIO.WriteLine("platdiag: " + ex.Message);
                CommandIO.LastCommandSuccess = false;
            }
        }
    }
}
