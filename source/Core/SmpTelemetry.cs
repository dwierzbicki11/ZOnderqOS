using System;
using System.Runtime.InteropServices;
using ZonderqOS.Platform;

namespace ZonderqOS.SystemCore
{
    /// <summary>
    /// Real kernel SMP/SMT telemetry and scheduler control bridge.
    /// Reads live per-CPU counters from Cosmos SchedulerManager / CpuLocal.
    /// </summary>
    public static partial class SmpTelemetry
    {
#if ZONDERQ_SMP_TELEMETRY
        [LibraryImport("*", EntryPoint = "RhGetCurrentCpuId")]
        [SuppressGCTransition]
        private static partial uint NativeGetCurrentCpuId();

        [LibraryImport("*", EntryPoint = "RhGetSchedulerCpuCount")]
        [SuppressGCTransition]
        private static partial uint NativeGetSchedulerCpuCount();

        [LibraryImport("*", EntryPoint = "RhGetManagedApCount")]
        [SuppressGCTransition]
        private static partial int NativeGetManagedApCount();

        [LibraryImport("*", EntryPoint = "RhGetCurrentSchedulerThreadId")]
        [SuppressGCTransition]
        private static partial uint NativeGetCurrentThreadId();

        [LibraryImport("*", EntryPoint = "RhSchedulerCpuAccountingAvailable")]
        [SuppressGCTransition]
        private static partial int NativeAccountingAvailable();

        [LibraryImport("*", EntryPoint = "RhGetSchedulerCpuBusyTicks")]
        [SuppressGCTransition]
        private static partial long NativeGetCpuBusyTicks(uint cpuId);

        [LibraryImport("*", EntryPoint = "RhGetSchedulerCpuIdleTicks")]
        [SuppressGCTransition]
        private static partial long NativeGetCpuIdleTicks(uint cpuId);

        [LibraryImport("*", EntryPoint = "RhGetSchedulerCpuContextSwitches")]
        [SuppressGCTransition]
        private static partial ulong NativeGetCpuContextSwitches(uint cpuId);

        [LibraryImport("*", EntryPoint = "RhSetCpuTopology")]
        [SuppressGCTransition]
        private static partial void NativeSetCpuTopology(uint cpuId, uint coreId, uint smtGroup);

        [LibraryImport("*", EntryPoint = "RhSetThreadAffinity")]
        [SuppressGCTransition]
        private static partial void NativeSetThreadAffinity(uint threadId, ulong mask);

        [LibraryImport("*", EntryPoint = "RhGetPendingTaskCount")]
        [SuppressGCTransition]
        private static partial int NativeGetPendingTaskCount(uint cpuId);

        [LibraryImport("*", EntryPoint = "RhGetLapicIdForLogicalCpu")]
        [SuppressGCTransition]
        private static partial uint NativeGetLapicIdForLogicalCpu(uint cpuId);
#else
        private static uint NativeGetCurrentCpuId() => 0;
        private static uint NativeGetSchedulerCpuCount() => 1;
        private static int NativeGetManagedApCount() => 0;
        private static uint NativeGetCurrentThreadId() => uint.MaxValue;
        private static int NativeAccountingAvailable() => 0;
        private static long NativeGetCpuBusyTicks(uint cpuId) => 0;
        private static long NativeGetCpuIdleTicks(uint cpuId) => 0;
        private static ulong NativeGetCpuContextSwitches(uint cpuId) => 0;
        private static void NativeSetCpuTopology(uint cpuId, uint coreId, uint smtGroup) { }
        private static void NativeSetThreadAffinity(uint threadId, ulong mask) { }
        private static int NativeGetPendingTaskCount(uint cpuId) => 0;
        private static uint NativeGetLapicIdForLogicalCpu(uint cpuId) => cpuId;
#endif

        public static bool IsAvailable => NativeAccountingAvailable() == 1;

        public static uint CurrentCpuId => IsAvailable ? NativeGetCurrentCpuId() : 0;

        public static uint CpuCount
        {
            get
            {
                if (!IsAvailable)
                    return 1;
                uint c = NativeGetSchedulerCpuCount();
                return c > 0 ? c : 1;
            }
        }

        public static int ActiveCpuCount => IsAvailable ? 1 + NativeGetManagedApCount() : 1;

        public static uint CurrentThreadId => IsAvailable ? NativeGetCurrentThreadId() : uint.MaxValue;

        public static long GetCpuBusyTicks(uint cpuId) => IsAvailable ? NativeGetCpuBusyTicks(cpuId) : 0;

        public static long GetCpuIdleTicks(uint cpuId) => IsAvailable ? NativeGetCpuIdleTicks(cpuId) : 0;

        public static ulong GetCpuContextSwitches(uint cpuId) => IsAvailable ? NativeGetCpuContextSwitches(cpuId) : 0;

        public static int GetPendingTaskCount(uint cpuId) => IsAvailable ? NativeGetPendingTaskCount(cpuId) : 0;

        public static int GetTotalPendingTasks()
        {
            uint count = CpuCount;
            int total = 0;
            for (uint i = 0; i < count; i++)
            {
                total += GetPendingTaskCount(i);
            }
            return total;
        }

        public static ulong GetTotalContextSwitches()
        {
            uint count = CpuCount;
            ulong total = 0;
            for (uint i = 0; i < count; i++)
            {
                total += GetCpuContextSwitches(i);
            }
            return total;
        }

        public static void SetThreadAffinity(uint threadId, ulong cpuMask)
        {
            if (IsAvailable && cpuMask != 0)
            {
                NativeSetThreadAffinity(threadId, cpuMask);
            }
        }

        /// <summary>
        /// Pushes CPUID physical-core / SMT-sibling relationships into the kernel scheduler
        /// so new threads prefer idle physical cores before sharing SMT siblings.
        /// </summary>
        public static void SyncTopologyToScheduler()
        {
            if (!IsAvailable)
                return;

            CpuHardwareInfo hw = CpuHardwareInfo.Detect();
            uint cpuCount = CpuCount;
            int threadsPerCore = hw.ThreadsPerCore > 0 ? hw.ThreadsPerCore : 1;
            int smtMaskWidth = hw.SmtMaskWidth;
            if (smtMaskWidth <= 0 && threadsPerCore > 1)
            {
                int v = threadsPerCore - 1;
                while (v > 0)
                {
                    smtMaskWidth++;
                    v >>= 1;
                }
            }

            uint smtMask = smtMaskWidth > 0 ? ((1u << smtMaskWidth) - 1u) : 0u;
            for (uint cpu = 0; cpu < cpuCount; cpu++)
            {
                uint apicId = NativeGetLapicIdForLogicalCpu(cpu);
                uint coreId = smtMaskWidth > 0 ? (apicId >> smtMaskWidth) : apicId;
                uint smtGroup = smtMaskWidth > 0 ? (apicId & smtMask) : 0u;
                NativeSetCpuTopology(cpu, coreId, smtGroup);
            }
        }

        /// <summary>
        /// Computes real per-CPU utilization percentages (0..100) from BusyTicks and IdleTicks deltas.
        /// </summary>
        public static int SampleCpuUsage(long[] prevBusy, long[] prevIdle, int[] usagePercent)
        {
            uint count = CpuCount;
            int n = Math.Min((int)count, Math.Min(prevBusy.Length, Math.Min(prevIdle.Length, usagePercent.Length)));
            if (n <= 0)
                return 0;

            int sum = 0;
            for (int i = 0; i < n; i++)
            {
                long busy = GetCpuBusyTicks((uint)i);
                long idle = GetCpuIdleTicks((uint)i);
                long dBusy = busy - prevBusy[i];
                long dIdle = idle - prevIdle[i];
                prevBusy[i] = busy;
                prevIdle[i] = idle;

                if (dBusy < 0) dBusy = 0;
                if (dIdle < 0) dIdle = 0;
                long total = dBusy + dIdle;
                int pct = total > 0 ? (int)((dBusy * 100L) / total) : 0;
                if (pct < 0) pct = 0;
                if (pct > 100) pct = 100;
                usagePercent[i] = pct;
                sum += pct;
            }
            return sum / n;
        }
    }
}
