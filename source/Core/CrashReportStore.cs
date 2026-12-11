using System;
using System.IO;
using System.Text;
using System.Threading;

namespace ZonderqOS.SystemCore
{
    internal enum CrashPhase { Boot = 1, Runtime = 2 }
    internal enum CrashKind { Unknown, Managed, OutOfMemory, InvalidOperation, Io }

    internal struct CrashSnapshot
    {
        public CrashPhase Phase;
        public CrashKind Kind;
        public int ErrorCode;
        public long SampleUptime;
        public ulong TotalPages;
        public ulong FreePages;
    }

    public static class CrashReportStore
    {
        public const string CrashDirectory = "/var/crash";
        public const string LastCrashPath = CrashDirectory + "/last-panic.txt";
        private static int gate;
        private static CrashSnapshot snapshot;
        private static long sampleUptime;
        private static ulong totalPages;
        private static ulong freePages;

        // Called from normal boot and the existing guardian cycle. Keep the last complete sample.
        internal static void SampleMemory(ulong total, ulong free)
        {
            long uptime = (long)BootTelemetry.UptimeSeconds;
            if (Interlocked.CompareExchange(ref gate, 1, 0) != 0)
                return;
            totalPages = total;
            freePages = free;
            sampleUptime = uptime;
            Volatile.Write(ref gate, 0);
        }

        // Critical context: one non-waiting attempt, fixed scalar storage, no formatting or I/O.
        internal static void Capture(Exception? exception, CrashPhase phase)
        {
            if (Interlocked.CompareExchange(ref gate, 1, 0) != 0)
                return;
            snapshot = new CrashSnapshot
            {
                Phase = phase,
                Kind = exception switch
                {
                    OutOfMemoryException => CrashKind.OutOfMemory,
                    InvalidOperationException => CrashKind.InvalidOperation,
                    IOException => CrashKind.Io,
                    null => CrashKind.Unknown,
                    _ => CrashKind.Managed
                },
                ErrorCode = exception == null ? 0 : exception.HResult,
                SampleUptime = sampleUptime,
                TotalPages = totalPages,
                FreePages = freePages
            };
            Volatile.Write(ref gate, 0);
        }

        internal static bool TryGetSnapshot(out CrashSnapshot value)
        {
            value = default;
            if (Interlocked.CompareExchange(ref gate, 1, 0) != 0)
                return false;
            value = snapshot;
            Volatile.Write(ref gate, 0);
            return value.Phase != 0;
        }

        internal static void AppendSnapshot(StringBuilder output, CrashSnapshot value)
        {
            output.AppendLine("Phase=" + value.Phase);
            output.AppendLine("ExceptionKind=" + value.Kind);
            output.AppendLine("HResult=0x" + unchecked((uint)value.ErrorCode).ToString("X8"));
            output.AppendLine("SampleUptimeSeconds=" + value.SampleUptime);
            output.AppendLine("SampleFreePages=" + value.FreePages);
            output.AppendLine("SampleTotalPages=" + value.TotalPages);
        }

        public static bool TryRead(out string report, out string error)
        {
            report = string.Empty;
            error = string.Empty;
            if (TryGetSnapshot(out CrashSnapshot current))
            {
                var output = new StringBuilder(256);
                output.AppendLine("=== Latest in-memory kernel panic ===");
                AppendSnapshot(output, current);
                report = output.ToString();
                return true;
            }

            // Prior releases could persist reports containing raw exception and log text.
            if (!SecurityContext.IsAuthenticated || SecurityContext.CurrentUid != 0)
            {
                error = "No in-memory panic report. Historical disk reports require root.";
                return false;
            }

            try
            {
                if (!File.Exists(LastCrashPath))
                {
                    error = "No panic report exists.";
                    return false;
                }

                if (new FileInfo(LastCrashPath).Length > 64 * 1024)
                {
                    error = "Historical crash report size exceeds the limit.";
                    return false;
                }

                report = File.ReadAllText(LastCrashPath);
                return true;
            }
            catch
            {
                error = "Cannot read historical crash report.";
                return false;
            }
        }

        public static bool TryClear(out string error)
        {
            error = string.Empty;
            if (!SecurityContext.IsAuthenticated || SecurityContext.CurrentUid != 0)
            {
                error = "Only authenticated root can clear crash reports.";
                return false;
            }

            if (Interlocked.CompareExchange(ref gate, 1, 0) != 0)
            {
                error = "Crash snapshot is being accessed. Try again.";
                return false;
            }
            snapshot = default;
            Volatile.Write(ref gate, 0);

            try
            {
                if (File.Exists(LastCrashPath))
                    File.Delete(LastCrashPath);
                PermissionManager.RemovePermission(LastCrashPath);
                return true;
            }
            catch
            {
                error = "Cannot clear historical crash report.";
                return false;
            }
        }
    }
}
