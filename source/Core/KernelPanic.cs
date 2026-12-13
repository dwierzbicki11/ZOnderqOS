using System;
using System.Diagnostics;
using ZonderqOS.SystemCore;
using ZonderqOS.SystemCore.Updates;

namespace ZonderqOS
{
    /// <summary>
    /// Last-resort console diagnostics for uncaught kernel exceptions. Boot failures first
    /// enter the restricted recovery console; this screen remains the dependency-light
    /// fallback if recovery itself cannot stay alive.
    /// </summary>
    public static class KernelPanic
    {
        public static bool Show(Exception? exception, string phase, bool allowContinue)
        {
            bool bootFailure = phase == "BOOT";
            CrashReportStore.Capture(exception, bootFailure ? CrashPhase.Boot : CrashPhase.Runtime);
            string safePhase = string.IsNullOrEmpty(phase) ? "KERNEL" : phase;
            string message = exception == null ? "Unknown fatal error." : exception.Message;
            string typeName = exception == null ? "Exception" : exception.GetType().Name;

            if (!allowContinue && string.Equals(safePhase, "BOOT", StringComparison.OrdinalIgnoreCase))
            {
                // If boot fails during an unconfirmed update slot, trigger emergency rollback
                try
                {
                    if (!KernelBuildInfo.IsHealthyAndConfirmed &&
                        !string.IsNullOrEmpty(BootSlotManager.PendingSlot))
                    {
                        BootSlotManager.ManualRollback(out _);
                    }
                }
                catch
                {
                    // Fail-safe: ignore rollback exceptions during panic
                }

                try
                {
                    RecoveryMode.Run("BOOT FAILURE", exception, false);
                }
                catch
                {
                    // Fall back to the existing interactive panic screen.
                }
            }

            try
            {
                Console.BackgroundColor = ConsoleColor.DarkRed;
                Console.ForegroundColor = ConsoleColor.White;
                Console.Clear();

                Console.WriteLine("============================================================");
                Console.WriteLine("                    ZOnderqOS KERNEL PANIC");
                Console.WriteLine("============================================================");
                Console.WriteLine();
                Console.WriteLine("PHASE : " + safePhase);
                Console.WriteLine("TYPE  : " + typeName);
                Console.WriteLine("ERROR : " + message);
                Console.WriteLine("UPTIME: " + GetUptimeSeconds() + " s");
                Console.WriteLine("RAM   : " + GetMemorySummary());
                Console.WriteLine();
                Console.WriteLine("A bounded RAM snapshot is available through crashinfo.");
                Console.WriteLine();
                Console.WriteLine(allowContinue
                    ? "[R] Reboot   [S] Shutdown   [C] Continue at your own risk"
                    : "[R] Reboot   [S] Shutdown");
                ZonderqOS.Platform.PlatformFramebufferHooks.Flush();

                while (true)
                {
                    ConsoleKey key = Console.ReadKey(true).Key;
                    if (key == ConsoleKey.R)
                    {
                        SystemLogger.Log(SystemLogLevel.Warning, "PANIC", "Reboot requested from panic screen.");
                        ZonderqOS.Platform.PlatformPower.Reboot();
                    }
                    else if (key == ConsoleKey.S)
                    {
                        SystemLogger.Log(SystemLogLevel.Warning, "PANIC", "Shutdown requested from panic screen.");
                        ZonderqOS.Platform.PlatformPower.ShutdownOrHalt();
                    }
                    else if (allowContinue && key == ConsoleKey.C)
                    {
                        RestoreConsole();
                        return true;
                    }
                }
            }
            catch
            {
                try
                {
                    RestoreConsole();
                    Console.WriteLine("ZOnderqOS fatal kernel error: " + message);
                    Console.WriteLine("Press R to reboot or S to shut down.");
                    while (true)
                    {
                        ConsoleKey key = Console.ReadKey(true).Key;
                        if (key == ConsoleKey.R)
                            ZonderqOS.Platform.PlatformPower.Reboot();
                        else if (key == ConsoleKey.S)
                            ZonderqOS.Platform.PlatformPower.ShutdownOrHalt();
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        private static long GetUptimeSeconds()
        {
            try
            {
                long frequency = Stopwatch.Frequency;
                if (frequency <= 0)
                    return 0;
                long timestamp = Stopwatch.GetTimestamp();
                if (timestamp < 0)
                    return 0;
                return timestamp / frequency;
            }
            catch
            {
                return 0;
            }
        }

        private static string GetMemorySummary()
        {
            try
            {
                if (!CrashReportStore.TryGetSnapshot(out CrashSnapshot current) || current.TotalPages == 0)
                    return "unavailable";
                ulong total = current.TotalPages;
                ulong free = current.FreePages;
                return "last sampled pages free=" + free + " total=" + total;
            }
            catch
            {
                return "unavailable";
            }
        }

        private static void RestoreConsole()
        {
            try
            {
                Console.BackgroundColor = ConsoleColor.Black;
                Console.ForegroundColor = ConsoleColor.White;
                Console.Clear();
            }
            catch
            {
            }
        }
    }
}
