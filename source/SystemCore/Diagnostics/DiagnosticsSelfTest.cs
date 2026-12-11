#if ZONDERQ_DIAGNOSTICS_TEST
using System;
using System.Diagnostics;
using Cosmos.Kernel.Core.Memory;

namespace ZonderqOS.SystemCore
{
    internal static class DiagnosticsSelfTest
    {
        internal static void Run()
        {
            string[] messages = new string[32];
            for (int i = 0; i < messages.Length; i++)
                messages[i] = "Diagnostic fixture " + i;
            var events = new SystemLogEntry[SystemLogger.Capacity];

            ulong freeBefore = PageAllocator.FreePageCount;
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < 100000; i++)
            {
                SystemLogger.Record(SystemLogLevel.Info, SystemEventCategory.Memory,
                    SystemEventCode.DiagnosticsSelfTest, messages[i % messages.Length]);
            }
            long elapsed = Stopwatch.GetTimestamp() - start;
            ulong freeAfter = PageAllocator.FreePageCount;
            int count = SystemLogger.CopyRecent(events, out _);
            bool pass = count == SystemLogger.Capacity &&
                events[0].Sequence - events[count - 1].Sequence == SystemLogger.Capacity - 1;

            const string privateText = "password=sample-secret token=sample-token cookie=sample-cookie";
            for (int i = 0; i < 100; i++)
                SystemLogger.Record(SystemLogLevel.Error, SystemEventCategory.Storage,
                    SystemEventCode.DiagnosticsSelfTest, privateText);
            SystemLogger.Record(SystemLogLevel.Warning, SystemEventCategory.Network,
                SystemEventCode.DiagnosticsSelfTest, "Link fixture");
            SystemLogger.CopyRecent(events, out _);
            pass &= events[1].RepeatCount == 100;
            CrashReportStore.Capture(new InvalidOperationException(privateText), CrashPhase.Runtime);
            pass &= CrashReportStore.TryGetSnapshot(out CrashSnapshot snapshot) &&
                snapshot.Kind == CrashKind.InvalidOperation;

            CommandIO.WriteLine("Events=100000 Capacity=" + count + " Repetitions=" + events[1].RepeatCount);
            CommandIO.WriteLine("PageBytes=" + PageAllocator.PageSize + " FreePagesBefore=" + freeBefore +
                " FreePagesAfter=" + freeAfter + " ElapsedTicks=" + elapsed +
                " StopwatchFrequency=" + Stopwatch.Frequency);
            CommandIO.WriteLine("DiagnosticsSelfTest=" + (pass ? "PASS" : "FAIL"));
            CommandIO.LastCommandSuccess = pass;
        }
    }
}
#endif
