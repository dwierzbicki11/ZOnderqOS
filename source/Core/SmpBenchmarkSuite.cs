using System;
using System.Diagnostics;
using System.Threading;
using ZonderqOS.Platform;
#if !ZONDERQ_ARCH_ARM64
using ZonderqOS.Platform.X64;
#endif

namespace ZonderqOS.SystemCore
{
    public static class SmpBenchmarkSuite
    {
        private static void Emit(string line, bool toConsole)
        {
#if !ZONDERQ_ARCH_ARM64
            SerialMemoryTelemetry.WriteAscii(line + "\n");
#endif
            if (toConsole)
            {
                Console.WriteLine(line);
            }
        }

        public static void Run(bool toConsole = true)
        {
            SmpWorkerPool.Initialize();
            CpuHardwareInfo hw = CpuHardwareInfo.Detect();
            uint cpuCount = SmpTelemetry.CpuCount;
            int activeCpus = SmpTelemetry.ActiveCpuCount;
            long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1_000_000_000L;

            Emit("=== ZonderqOS SMP/SMT Benchmark & Proof Suite ===", toConsole);
            Emit("[SMP-BENCH] CPU=" + hw.Brand +
                 " PhysCores=" + hw.PhysicalCores +
                 " Logical=" + hw.LogicalProcessors +
                 " Active=" + activeCpus + "/" + cpuCount +
                 " SMT=" + (hw.SmtSupported ? "YES" : "NO"), toConsole);

            // 1. Single-thread vs Multi-thread Compute Scaling + Parallel Execution Proof
            const int WorkItems = 16;
            const int InnerIters = 8_000_000;

            long t1Start = Stopwatch.GetTimestamp();
            ulong seqChecksum = 0;
            for (int w = 0; w < WorkItems; w++)
            {
                seqChecksum += ComputeChunk(w, InnerIters);
            }
            long t1End = Stopwatch.GetTimestamp();
            long singleMs = Math.Max(1L, ((t1End - t1Start) * 1000L) / freq);

            int threadCount = Math.Min(WorkItems, Math.Max(1, activeCpus));
            long[] startTs = new long[threadCount];
            long[] endTs = new long[threadCount];
            uint[] observedCpu = new uint[threadCount];
            ulong[] partialSums = new ulong[threadCount];
            int[] done = new int[threadCount];

            long[] busyBefore = new long[cpuCount];
            ulong[] ctxBefore = new ulong[cpuCount];
            for (uint c = 0; c < cpuCount; c++)
            {
                busyBefore[c] = SmpTelemetry.GetCpuBusyTicks(c);
                ctxBefore[c] = SmpTelemetry.GetCpuContextSwitches(c);
            }

            long tNStart = Stopwatch.GetTimestamp();
            int nextChunk = 0;
            int readyBarrier = 0;
            Thread[] workers = new Thread[threadCount];
            for (int t = 0; t < threadCount; t++)
            {
                int slot = t;
                workers[t] = new Thread(() =>
                {
                    Interlocked.Increment(ref readyBarrier);
                    while (Volatile.Read(ref readyBarrier) < threadCount)
                    {
                        Thread.SpinWait(1);
                    }
                    startTs[slot] = Stopwatch.GetTimestamp();
                    observedCpu[slot] = SmpTelemetry.CurrentCpuId;
                    ulong acc = 0;
                    while (true)
                    {
                        int chunk = Interlocked.Increment(ref nextChunk) - 1;
                        if (chunk >= WorkItems)
                            break;
                        acc += ComputeChunk(chunk, InnerIters);
                    }
                    partialSums[slot] = acc;
                    endTs[slot] = Stopwatch.GetTimestamp();
                    Volatile.Write(ref done[slot], 1);
                });
                workers[t].Start();
            }

            for (int t = 0; t < threadCount; t++)
            {
                while (Volatile.Read(ref done[t]) == 0)
                {
                    Thread.SpinWait(8);
                }
            }
            long minStart = startTs[0];
            long maxEnd = endTs[0];
            for (int t = 1; t < threadCount; t++)
            {
                if (startTs[t] < minStart) minStart = startTs[t];
                if (endTs[t] > maxEnd) maxEnd = endTs[t];
            }
            long multiMs = Math.Max(1L, ((maxEnd - minStart) * 1000L) / freq);

            ulong parChecksum = 0;
            ulong cpuMask = 0;
            int distinctCpus = 0;
            for (int t = 0; t < threadCount; t++)
            {
                parChecksum += partialSums[t];
                uint cid = observedCpu[t];
                if (cid < 64)
                {
                    ulong bit = 1UL << (int)cid;
                    if ((cpuMask & bit) == 0)
                    {
                        cpuMask |= bit;
                        distinctCpus++;
                    }
                }
            }

            int overlapPairs = 0;
            for (int i = 0; i < threadCount; i++)
            {
                for (int j = i + 1; j < threadCount; j++)
                {
                    if (startTs[i] < endTs[j] && startTs[j] < endTs[i])
                    {
                        overlapPairs++;
                    }
                }
            }

            long speedupTenths = (singleMs * 10L) / multiMs;
            Emit("[SMP-BENCH] Compute 1T=" + singleMs + "ms " + threadCount + "T=" + multiMs + "ms" +
                 " Speedup=" + (speedupTenths / 10) + "." + (speedupTenths % 10) + "x" +
                 " Checksum=" + (seqChecksum == parChecksum ? "PASS" : "FAIL") +
                 " DistinctCPUs=" + distinctCpus + "/" + activeCpus +
                 " Overlaps=" + overlapPairs, toConsole);

            // 2. Parallel Memory Allocation + GC STW Stress
            long gcStart = Stopwatch.GetTimestamp();
            int allocThreads = Math.Max(1, Math.Min(4, activeCpus));
            int[] allocDone = new int[allocThreads];
            int[] allocOk = new int[allocThreads];
            for (int t = 0; t < allocThreads; t++)
            {
                int slot = t;
                Thread at = new Thread(() =>
                {
                    bool ok = true;
                    for (int iter = 0; iter < 400; iter++)
                    {
                        byte[] buf = new byte[256];
                        buf[0] = (byte)(slot + 1);
                        buf[255] = (byte)(iter & 0xFF);
                        if (buf[0] != (byte)(slot + 1) || buf[255] != (byte)(iter & 0xFF))
                        {
                            ok = false;
                            break;
                        }
                    }
                    allocOk[slot] = ok ? 1 : 0;
                    Volatile.Write(ref allocDone[slot], 1);
                });
                at.Start();
            }
            for (int t = 0; t < allocThreads; t++)
            {
                while (Volatile.Read(ref allocDone[t]) == 0)
                {
                    Thread.Sleep(1);
                }
            }
            GC.Collect();
            long gcEnd = Stopwatch.GetTimestamp();
            long gcMs = Math.Max(1L, ((gcEnd - gcStart) * 1000L) / freq);
            bool allAllocOk = true;
            for (int t = 0; t < allocThreads; t++)
            {
                if (allocOk[t] == 0) allAllocOk = false;
            }
            Emit("[SMP-BENCH] ParallelAlloc+GC(" + allocThreads + "T)=" + (allAllocOk ? "PASS" : "FAIL") +
                 " Time=" + gcMs + "ms", toConsole);

            // 3. Synchronization (Interlocked) Throughput
            long syncCounter = 0;
            int[] syncDone = new int[threadCount];
            long syncStart = Stopwatch.GetTimestamp();
            for (int t = 0; t < threadCount; t++)
            {
                int slot = t;
                SmpWorkerPool.TryEnqueue(() =>
                {
                    for (int k = 0; k < 50_000; k++)
                    {
                        Interlocked.Increment(ref syncCounter);
                    }
                    Volatile.Write(ref syncDone[slot], 1);
                });
            }
            for (int t = 0; t < threadCount; t++)
            {
                while (Volatile.Read(ref syncDone[t]) == 0)
                {
                    Thread.Sleep(1);
                }
            }
            long syncEnd = Stopwatch.GetTimestamp();
            long syncMs = Math.Max(1L, ((syncEnd - syncStart) * 1000L) / freq);
            long expectedSync = (long)threadCount * 50_000L;
            Emit("[SMP-BENCH] SyncInterlocked(" + threadCount + "T)=" +
                 (syncCounter == expectedSync ? "PASS" : "FAIL") +
                 " Ops=" + syncCounter + " Time=" + syncMs + "ms", toConsole);

            // 4. Thread Create/Join Churn
            long churnStart = Stopwatch.GetTimestamp();
            const int ChurnCount = 12;
            int churnCompleted = 0;
            for (int i = 0; i < ChurnCount; i++)
            {
                int flag = 0;
                Thread ct = new Thread(() =>
                {
                    Interlocked.Increment(ref churnCompleted);
                    Volatile.Write(ref flag, 1);
                });
                ct.Start();
                while (Volatile.Read(ref flag) == 0)
                {
                    Thread.Sleep(1);
                }
            }
            long churnEnd = Stopwatch.GetTimestamp();
            long churnMs = Math.Max(1L, ((churnEnd - churnStart) * 1000L) / freq);
            Emit("[SMP-BENCH] ThreadChurn(" + ChurnCount + ")=" +
                 (churnCompleted == ChurnCount ? "PASS" : "FAIL") +
                 " Time=" + churnMs + "ms", toConsole);

            // 5. Per-CPU Kernel Telemetry Delta
            for (uint c = 0; c < cpuCount; c++)
            {
                long db = SmpTelemetry.GetCpuBusyTicks(c) - busyBefore[c];
                ulong dc = SmpTelemetry.GetCpuContextSwitches(c) - ctxBefore[c];
                Emit("[SMP-BENCH] CPU" + c + " BusyTicks+=" + db + " CtxSw+=" + dc, toConsole);
            }

            bool proofOk = (seqChecksum == parChecksum) && allAllocOk && (syncCounter == expectedSync) &&
                           (churnCompleted == ChurnCount) && (activeCpus <= 1 || distinctCpus >= 2);
            Emit("[SMP-BENCH] RESULT=" + (proofOk ? "PASS" : "FAIL"), toConsole);
        }

        private static ulong ComputeChunk(int chunkId, int iters)
        {
            ulong x = (ulong)(chunkId + 1) * 0x9E3779B97F4A7C15UL;
            for (int i = 0; i < iters; i++)
            {
                x = (x * 6364136223846793005UL) + 1442695040888963407UL;
                x ^= x >> 17;
            }
            return x;
        }
    }
}
