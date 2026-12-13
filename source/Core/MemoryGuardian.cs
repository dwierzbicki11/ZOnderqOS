using System;
using System.IO;
using System.Threading;
using Cosmos.Kernel.Core.Memory;

namespace ZonderqOS.SystemCore
{
    public static class MemoryGuardian
    {
        private const ulong RamWarningThresholdPercent = 25;
        private const ulong RamCriticalThresholdPercent = 15;
        private const int MaxLogByteLength = 1024 * 64;
        private const int LogMaintenanceCycles = 15; // 15 * 4s ~= once per minute
        private static readonly TimeSpan RamWarningInterval = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan RamCriticalInterval = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan FaultLogInterval = TimeSpan.FromMinutes(1);

        private static readonly object StatusLock = new object();
        private static long cycleCount;
        private static ulong lastFreePercent = 100;
        private static long warningCount;
        private static long criticalCount;
        private static long logTruncationCount;
        private static long faultCount;
        private static string lastFault = string.Empty;
        private static DateTime lastCheckTimeUtc = DateTime.MinValue;
        private static long formattedCheckTimeTicks = -1;
        private static string lastCheckTime = "never";
        private static bool logWrittenThisSession = false;

        public static long CycleCount { get { lock (StatusLock) return cycleCount; } }
        public static ulong LastFreePercent { get { lock (StatusLock) return lastFreePercent; } }
        public static long WarningCount { get { lock (StatusLock) return warningCount; } }
        public static long CriticalCount { get { lock (StatusLock) return criticalCount; } }
        public static long LogTruncationCount { get { lock (StatusLock) return logTruncationCount; } }
        public static long FaultCount { get { lock (StatusLock) return faultCount; } }
        public static string LastFault { get { lock (StatusLock) return lastFault; } }
        public static string LastCheckTime
        {
            get
            {
                DateTime checkedAt;
                lock (StatusLock)
                {
                    checkedAt = lastCheckTimeUtc;
                    if (checkedAt == DateTime.MinValue)
                        return "never";
                    if (checkedAt.Ticks == formattedCheckTimeTicks)
                        return lastCheckTime;
                    lastCheckTime = FormatTime(checkedAt);
                    formattedCheckTimeTicks = checkedAt.Ticks;
                    return lastCheckTime;
                }
            }
        }
        public static bool IsRunning => ProcessManager.IsRunning("sys_guardian");

        private static int startedFlag;

        public static void Initialize()
        {
            lock (StatusLock)
            {
                if (startedFlag != 0 || ProcessManager.IsRunning("sys_guardian"))
                    return;
            }

            try
            {
                ProcessManager.Start("sys_guardian", token =>
                {
                    long freq = System.Diagnostics.Stopwatch.Frequency > 0
                        ? System.Diagnostics.Stopwatch.Frequency
                        : 1000000L;
                    long warningIntervalTicks = (long)RamWarningInterval.TotalSeconds * freq;
                    long criticalIntervalTicks = (long)RamCriticalInterval.TotalSeconds * freq;
                    long lastWarningMono = -warningIntervalTicks;
                    long lastCriticalMono = -criticalIntervalTicks;

                    lock (StatusLock)
                    {
                        startedFlag = 1;
                    }

                    SystemLogger.Log(SystemLogLevel.Info, "GUARDIAN", "System guardian started.");

                    int guardianTick = 0;
                    while (!token.IsCancellationRequested)
                    {
                        long monoNow = System.Diagnostics.Stopwatch.GetTimestamp();

                        // Existing memory alarms keep their 4-second cadence.
                        if ((guardianTick++ & 1) == 0)
                        {
                        try
                        {
                            ulong totalPages = PageAllocator.TotalPageCount;
                            ulong freePages = PageAllocator.FreePageCount;
                            DateTime now = DateTime.UtcNow;

                            if (freePages > totalPages)
                                freePages = totalPages;
                            CrashReportStore.SampleMemory(totalPages, freePages);

                            ulong freePercent = totalPages == 0
                                ? 0
                                : (freePages * 100) / totalPages;

                            lock (StatusLock)
                            {
                                cycleCount++;
                                lastFreePercent = freePercent;
                                lastCheckTimeUtc = now;
                            }

                            if (totalPages == 0)
                            {
                                RecordFault("Page allocator reports zero total pages.", "InvalidOperation");
                            }
                            else if (freePercent <= RamCriticalThresholdPercent &&
                                     (monoNow - lastCriticalMono) >= criticalIntervalTicks)
                            {
                                lock (StatusLock)
                                    criticalCount++;
                                lastCriticalMono = monoNow;
                            }
                            else if (freePercent <= RamWarningThresholdPercent &&
                                     (monoNow - lastWarningMono) >= warningIntervalTicks)
                            {
                                lock (StatusLock)
                                    warningCount++;
                                lastWarningMono = monoNow;
                            }

                            // OrionGC performs its own collection from the allocator slow path.
                            // Do not call or request a manual collection from a scheduled thread:
                            // forcing a full mark/sweep outside the allocator path has caused
                            // #PF/#GP crashes in the GUI/input workload. Memory stability here is
                            // maintained by bounded buffers and reusable render/snapshot objects.
                        }
                        catch (Exception ex)
                        {
                            RecordFault(ex.Message, ex.GetType().Name);
                        }

                        }

                        // 10-second optimizer sample on the existing guardian thread.
                        try
                        {
                            MemoryOptimizer.SampleIfDue(monoNow, freq);
                        }
                        catch (Exception ex)
                        {
                            RecordFault(ex.Message, ex.GetType().Name);
                        }

                        if (token.WaitHandle.WaitOne(2000))
                            break;
                    }
                });

                // Wait briefly to confirm the process is registered
                Thread.Sleep(10);
                if (!ProcessManager.IsRunning("sys_guardian"))
                {
                    lock (StatusLock)
                        startedFlag = 0;
                    RecordFault("Guardian process failed to start", "ProcessStartFailed");
                }
            }
            catch (Exception ex)
            {
                lock (StatusLock)
                    startedFlag = 0;
                RecordFault(ex.Message, ex.GetType().Name);
            }
        }
        private static void RecordFault(string message, string exceptionType)
        {
            lock (StatusLock)
            {
                faultCount++;
                string typePrefix = string.IsNullOrEmpty(exceptionType) ? "" : exceptionType + ": ";
                lastFault = Safe(typePrefix + message);
            }
        }

        private static string Safe(string message)
        {
            if (string.IsNullOrEmpty(message))
                return "unknown";

            string value = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return value.Length <= 160 ? value : value.Substring(0, 160);
        }

        private static string FormatTime(DateTime value)
        {
            try
            {
                return value.Year.ToString("D4") + "-" +
                       value.Month.ToString("D2") + "-" +
                       value.Day.ToString("D2") + " " +
                       value.Hour.ToString("D2") + ":" +
                       value.Minute.ToString("D2") + ":" +
                       value.Second.ToString("D2") + "Z";
            }
            catch
            {
                return "TIME_ERROR";
            }
        }

    }
}
