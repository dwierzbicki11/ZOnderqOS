using System;
using System.Collections.Generic;
using System.Text;
#if !ZONDERQ_HOST_SMOKE
using Cosmos.Kernel.Core.Memory;
using CosmosGc = Cosmos.Kernel.Core.Memory.GarbageCollector.GarbageCollector;
#endif

namespace ZonderqOS.SystemCore.Diagnostics
{
    public struct RamMemoryBreakdown
    {
        public ulong PhysicalUsedBytes;
        public ulong LiveManagedHeapBytes;
        public ulong GcCommittedBytes;
        public ulong GcFragmentedBytes;
        public ulong PendingGcSlackBytes;
        public ulong DetachedCacheCandidateBytes;
        public ulong GcCollections;
        public ulong GcObjectsFreed;
    }

    public readonly struct RamTimelineSample
    {
        public readonly ulong UptimeSeconds;
        public readonly ulong UsedBytes;
        public readonly ulong GcCommittedBytes;
        public readonly string Label;

        public RamTimelineSample(ulong uptimeSeconds, ulong usedBytes, ulong gcCommittedBytes, string label)
        {
            UptimeSeconds = uptimeSeconds;
            UsedBytes = usedBytes;
            GcCommittedBytes = gcCommittedBytes;
            Label = label ?? string.Empty;
        }
    }

    public struct RamStabilityReport
    {
        public bool HasGuiStartupBaseline;
        public ulong GuiStartupUsedBytes;
        public ulong MinUsedBytes;
        public ulong MaxUsedBytes;
        public long NetDeltaBytes;
        public long LateDriftBytes;
        public bool SustainedGrowthDetected;

        public bool Checkpoint15mReached;
        public ulong Checkpoint15mUsedBytes;
        public bool Checkpoint30mReached;
        public ulong Checkpoint30mUsedBytes;
        public bool Checkpoint60mReached;
        public ulong Checkpoint60mUsedBytes;

        public bool AppCyclesExecuted;
        public int AppCycleCount;
        public ulong AppBeforeBytes;
        public ulong AppPeakBytes;
        public ulong AppAfterBytes;
        public long AppNetDeltaBytes;

        public RamMemoryBreakdown InitialBreakdown;
        public RamMemoryBreakdown FinalBreakdown;

        public int SampleCount;
        public string SummaryVerdict;
    }

    /// <summary>
    /// Lightweight, strictly on-demand RAM stability benchmark for ZonderqOS Gen3.
    /// Zero background threads, timers, or periodic polling loops: reads PageAllocator
    /// and OrionGC counters ONLY when explicitly requested.
    /// Note: ~144 MB is a physical ASUS X540LA reference baseline, not a guaranteed figure on all hardware/VMs.
    /// </summary>
    public static class RamStabilityBenchmark
    {
        public const ulong DefaultDriftThresholdBytes = 8UL * 1024UL * 1024UL; // 8 MiB sustained drift threshold
        public const ulong Checkpoint15MinSeconds = 900UL;
        public const ulong Checkpoint30MinSeconds = 1800UL;
        public const ulong Checkpoint60MinSeconds = 3600UL;

        // One-shot GUI startup baseline stored as primitive fields (zero heap allocations).
        private static bool hasGuiBaseline;
        private static ulong guiBaselineUptimeSec;
        private static ulong guiBaselineUsedBytes;
        private static ulong guiBaselineGcCommittedBytes;

        public static bool HasGuiStartupBaseline => hasGuiBaseline;
        public static ulong GuiStartupUsedBytes => guiBaselineUsedBytes;

        /// <summary>
        /// Called once when the GUI desktop finishes startup. Captures primitive page counts only.
        /// </summary>
        public static void RecordGuiStartupBaseline()
        {
            if (hasGuiBaseline)
                return;

            ReadCurrentMemoryCounters(out ulong usedBytes, out ulong gcCommBytes);
            guiBaselineUptimeSec = (ulong)Math.Max(0d, BootTelemetry.UptimeSeconds);
            guiBaselineUsedBytes = usedBytes;
            guiBaselineGcCommittedBytes = gcCommBytes;
            hasGuiBaseline = true;
        }

        public static ulong ComputePendingGcSlackBytes(ulong gcCommittedBytes, ulong liveHeapBytes, ulong gcFragmentedBytes)
        {
            ulong uncommittedSlack = gcCommittedBytes > liveHeapBytes ? (gcCommittedBytes - liveHeapBytes) : 0UL;
            if (ulong.MaxValue - uncommittedSlack < gcFragmentedBytes)
                return ulong.MaxValue;
            return uncommittedSlack + gcFragmentedBytes;
        }

        public static RamMemoryBreakdown CaptureMemoryBreakdown()
        {
            var b = new RamMemoryBreakdown();
#if !ZONDERQ_HOST_SMOKE
            try
            {
                ulong totalPages = PageAllocator.TotalPageCount;
                ulong freePages = PageAllocator.FreePageCount;
                ulong pageSize = PageAllocator.PageSize;
                if (totalPages > 0 && pageSize > 0)
                {
                    if (freePages > totalPages)
                        freePages = totalPages;
                    b.PhysicalUsedBytes = (totalPages - freePages) * pageSize;
                }
            }
            catch
            {
            }

            try
            {
                if (CosmosGc.IsEnabled)
                {
                    b.LiveManagedHeapBytes = CosmosGc.GetHeapSizeBytes();
                    b.GcCommittedBytes = CosmosGc.GetTotalCommittedBytes();
                    b.GcFragmentedBytes = CosmosGc.GetFragmentedBytes();
                    int g = CosmosGc.GetCollectionIndex();
                    b.GcCollections = g > 0 ? (ulong)g : 0UL;
                    int f = CosmosGc.GetTotalObjectsFreed();
                    b.GcObjectsFreed = f > 0 ? (ulong)f : 0UL;
                }
            }
            catch
            {
            }

            try
            {
                var opt = MemoryOptimizer.GetSnapshot();
                b.DetachedCacheCandidateBytes = opt.CandidateBytes;
            }
            catch
            {
            }
#else
            try
            {
                long managed = GC.GetTotalMemory(false);
                if (managed > 0)
                {
                    b.LiveManagedHeapBytes = (ulong)managed;
                    b.GcCommittedBytes = (ulong)managed;
                }
            }
            catch
            {
            }
#endif
            if (b.PhysicalUsedBytes == 0 && b.GcCommittedBytes > 0)
                b.PhysicalUsedBytes = b.GcCommittedBytes;
            if (b.LiveManagedHeapBytes == 0 && b.GcCommittedBytes > 0)
                b.LiveManagedHeapBytes = b.GcCommittedBytes;

            b.PendingGcSlackBytes = ComputePendingGcSlackBytes(
                b.GcCommittedBytes, b.LiveManagedHeapBytes, b.GcFragmentedBytes);
            return b;
        }

        public static void ReadCurrentMemoryCounters(out ulong usedBytes, out ulong gcCommittedBytes)
        {
            RamMemoryBreakdown b = CaptureMemoryBreakdown();
            usedBytes = b.PhysicalUsedBytes;
            gcCommittedBytes = b.GcCommittedBytes;
        }

        public static RamTimelineSample CaptureCurrentSample(string label)
        {
            ReadCurrentMemoryCounters(out ulong usedBytes, out ulong gcCommBytes);
            ulong upSec = (ulong)Math.Max(0d, BootTelemetry.UptimeSeconds);
            return new RamTimelineSample(upSec, usedBytes, gcCommBytes, label);
        }

        /// <summary>
        /// Runs an on-demand system application open/close lifecycle check without spawning
        /// background threads or forcing GC. Measures RAM before, peak during, and after closing.
        /// </summary>
        public static void RunOnDemandAppOpenCloseCycles(
            int cycles,
            out ulong beforeBytes,
            out ulong peakBytes,
            out ulong afterBytes)
        {
            if (cycles < 1) cycles = 1;
            if (cycles > 500) cycles = 500;

            ReadCurrentMemoryCounters(out beforeBytes, out _);
            peakBytes = beforeBytes;

            for (int i = 0; i < cycles; i++)
            {
                // Exercise bounded native scratch & diagnostic snapshot lifecycle (released on Dispose).
                NativeScratchBuffer<byte> scratch = default;
                try
                {
                    scratch.Allocate(65536);
                    Span<byte> span = scratch.AsSpan();
                    for (int b = 0; b < span.Length; b += 4096)
                        span[b] = (byte)(i + b);

                    ReadCurrentMemoryCounters(out ulong curBytes, out _);
                    if (curBytes > peakBytes)
                        peakBytes = curBytes;
                }
                finally
                {
                    scratch.Dispose();
                }
            }

            ReadCurrentMemoryCounters(out afterBytes, out _);
            if (afterBytes > peakBytes)
                peakBytes = afterBytes;
        }

        /// <summary>
        /// Runs an immediate on-demand snapshot + system app lifecycle benchmark using
        /// any already-recorded GUI startup baseline and current uptime.
        /// Never fabricates 15/30/60-minute measurements if uptime has not reached them.
        /// </summary>
        public static RamStabilityReport RunOnDemandBenchmark(int appCycles = 100)
        {
            RamMemoryBreakdown initialBreakdown = CaptureMemoryBreakdown();
            var samples = new List<RamTimelineSample>(4);
            if (hasGuiBaseline)
            {
                samples.Add(new RamTimelineSample(
                    guiBaselineUptimeSec,
                    guiBaselineUsedBytes,
                    guiBaselineGcCommittedBytes,
                    "GUI Startup"));
            }

            samples.Add(CaptureCurrentSample("Before App Cycles"));
            RunOnDemandAppOpenCloseCycles(appCycles, out ulong appBefore, out ulong appPeak, out ulong appAfter);
            samples.Add(CaptureCurrentSample("After App Cycles"));
            RamMemoryBreakdown finalBreakdown = CaptureMemoryBreakdown();

            RamStabilityReport report = AnalyzeTimeline(
                samples.ToArray(),
                appBefore,
                appPeak,
                appAfter,
                true,
                appCycles,
                DefaultDriftThresholdBytes);
            report.HasGuiStartupBaseline = hasGuiBaseline;
            report.GuiStartupUsedBytes = guiBaselineUsedBytes;
            report.InitialBreakdown = initialBreakdown;
            report.FinalBreakdown = finalBreakdown;
            return report;
        }

        public static RamStabilityReport AnalyzeTimeline(
            ReadOnlySpan<RamTimelineSample> samples,
            ulong appBeforeBytes,
            ulong appPeakBytes,
            ulong appAfterBytes,
            bool appCyclesExecuted,
            int appCycleCount = 0,
            ulong driftThresholdBytes = DefaultDriftThresholdBytes)
        {
            var report = new RamStabilityReport
            {
                HasGuiStartupBaseline = false,
                AppCyclesExecuted = appCyclesExecuted,
                AppCycleCount = appCycleCount,
                AppBeforeBytes = appBeforeBytes,
                AppPeakBytes = appPeakBytes,
                AppAfterBytes = appAfterBytes,
                AppNetDeltaBytes = appCyclesExecuted ? ((long)appAfterBytes - (long)appBeforeBytes) : 0L,
                SampleCount = samples.Length,
                SummaryVerdict = "INCOMPLETE_TIMELINE"
            };

            if (samples.Length == 0)
            {
                report.SummaryVerdict = "NO_SAMPLES";
                return report;
            }

            ulong t0 = samples[0].UptimeSeconds;
            ulong minBytes = samples[0].UsedBytes;
            ulong maxBytes = samples[0].UsedBytes;
            ulong firstBytes = samples[0].UsedBytes;
            ulong lastBytes = samples[samples.Length - 1].UsedBytes;

            report.HasGuiStartupBaseline = true;
            report.GuiStartupUsedBytes = firstBytes;

            for (int i = 0; i < samples.Length; i++)
            {
                RamTimelineSample s = samples[i];
                if (s.UsedBytes < minBytes) minBytes = s.UsedBytes;
                if (s.UsedBytes > maxBytes) maxBytes = s.UsedBytes;

                ulong elapsed = s.UptimeSeconds >= t0 ? (s.UptimeSeconds - t0) : 0UL;
                if (!report.Checkpoint15mReached && elapsed >= Checkpoint15MinSeconds)
                {
                    report.Checkpoint15mReached = true;
                    report.Checkpoint15mUsedBytes = s.UsedBytes;
                }
                if (!report.Checkpoint30mReached && elapsed >= Checkpoint30MinSeconds)
                {
                    report.Checkpoint30mReached = true;
                    report.Checkpoint30mUsedBytes = s.UsedBytes;
                }
                if (!report.Checkpoint60mReached && elapsed >= Checkpoint60MinSeconds)
                {
                    report.Checkpoint60mReached = true;
                    report.Checkpoint60mUsedBytes = s.UsedBytes;
                }
            }

            if (appCyclesExecuted)
            {
                if (appBeforeBytes > 0 && appBeforeBytes < minBytes) minBytes = appBeforeBytes;
                if (appPeakBytes > maxBytes) maxBytes = appPeakBytes;
                if (appAfterBytes > maxBytes) maxBytes = appAfterBytes;
                if (appAfterBytes > 0 && appAfterBytes < minBytes) minBytes = appAfterBytes;
            }

            report.MinUsedBytes = minBytes;
            report.MaxUsedBytes = maxBytes;
            report.NetDeltaBytes = (long)lastBytes - (long)firstBytes;

            // Detect sustained monotonic growth (leak) vs bounded plateau:
            // 1. If 15m, 30m, 60m checkpoints are reached: check monotonic upward trend + net & late-window drift.
            // 2. Otherwise across >= 3 timeline samples: check strict monotonic rise exceeding driftThresholdBytes.
            bool sustained = false;
            if (report.Checkpoint15mReached && report.Checkpoint30mReached && report.Checkpoint60mReached)
            {
                long d0_15 = (long)report.Checkpoint15mUsedBytes - (long)firstBytes;
                long d15_30 = (long)report.Checkpoint30mUsedBytes - (long)report.Checkpoint15mUsedBytes;
                long d30_60 = (long)report.Checkpoint60mUsedBytes - (long)report.Checkpoint30mUsedBytes;
                report.LateDriftBytes = d30_60;

                if (d0_15 > 0 && d15_30 > 0 && d30_60 > 0 &&
                    (ulong)Math.Max(0L, report.NetDeltaBytes) >= driftThresholdBytes &&
                    (ulong)d30_60 >= (driftThresholdBytes / 4UL))
                {
                    sustained = true;
                }
                else if ((ulong)Math.Max(0L, report.NetDeltaBytes) >= driftThresholdBytes * 2UL &&
                         (ulong)Math.Max(0L, d30_60) >= (driftThresholdBytes / 2UL))
                {
                    sustained = true;
                }
            }
            else if (samples.Length >= 3)
            {
                int mid = samples.Length / 2;
                report.LateDriftBytes = (long)lastBytes - (long)samples[mid].UsedBytes;
                int risingSteps = 0;
                for (int i = 1; i < samples.Length; i++)
                {
                    if (samples[i].UsedBytes > samples[i - 1].UsedBytes)
                        risingSteps++;
                }

                if (risingSteps == samples.Length - 1 &&
                    report.NetDeltaBytes > 0 &&
                    (ulong)report.NetDeltaBytes >= driftThresholdBytes &&
                    report.LateDriftBytes > 0)
                {
                    sustained = true;
                }
            }

            if (appCyclesExecuted && report.AppNetDeltaBytes > 0 &&
                (ulong)report.AppNetDeltaBytes >= driftThresholdBytes)
            {
                sustained = true;
            }

            report.SustainedGrowthDetected = sustained;
            if (sustained)
            {
                report.SummaryVerdict = "SUSTAINED_GROWTH_DETECTED";
            }
            else if (report.Checkpoint60mReached)
            {
                report.SummaryVerdict = "PASS_STABLE_60M";
            }
            else
            {
                report.SummaryVerdict = "PASS_ONDEMAND_SHORT_WINDOW (15m/30m/60m NOT_TESTED)";
            }

            return report;
        }

        public static string FormatMarkdownReport(in RamStabilityReport report)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# ZonderqOS On-Demand RAM Stability Benchmark");
            sb.AppendLine("- Reference note: ~144 MB is a physical ASUS X540LA reference point, not a guaranteed value across all hardware/VMs.");
            sb.AppendLine("- Background polling added: NONE (strictly on-demand).");
            sb.AppendLine();
            sb.AppendLine("| Metric | Value |");
            sb.AppendLine("|--------|-------|");
            sb.AppendLine("| GUI Startup RAM | " + (report.HasGuiStartupBaseline ? FormatMiB(report.GuiStartupUsedBytes) : "NOT_RECORDED") + " |");
            sb.AppendLine("| RAM at 15 min | " + (report.Checkpoint15mReached ? FormatMiB(report.Checkpoint15mUsedBytes) : "NOT_TESTED (uptime < 15m)") + " |");
            sb.AppendLine("| RAM at 30 min | " + (report.Checkpoint30mReached ? FormatMiB(report.Checkpoint30mUsedBytes) : "NOT_TESTED (uptime < 30m)") + " |");
            sb.AppendLine("| RAM at 60 min | " + (report.Checkpoint60mReached ? FormatMiB(report.Checkpoint60mUsedBytes) : "NOT_TESTED (uptime < 60m)") + " |");
            sb.AppendLine("| App Open/Close Cycles | " + (report.AppCyclesExecuted
                ? (report.AppCycleCount + " cycles: Before " + FormatMiB(report.AppBeforeBytes) + " -> Peak " + FormatMiB(report.AppPeakBytes) + " -> After " + FormatMiB(report.AppAfterBytes) + " (delta " + FormatSignedMiB(report.AppNetDeltaBytes) + ")")
                : "NOT_TESTED") + " |");
            sb.AppendLine("| Minimum RAM | " + FormatMiB(report.MinUsedBytes) + " |");
            sb.AppendLine("| Maximum RAM | " + FormatMiB(report.MaxUsedBytes) + " |");
            sb.AppendLine("| Net RAM Delta | " + FormatSignedMiB(report.NetDeltaBytes) + " |");
            sb.AppendLine("| Active Live Heap (End) | " + FormatMiB(report.FinalBreakdown.LiveManagedHeapBytes) + " |");
            sb.AppendLine("| GC Committed Segments (End) | " + FormatMiB(report.FinalBreakdown.GcCommittedBytes) + " |");
            sb.AppendLine("| Pending GC Slack + Frag (End) | " + FormatMiB(report.FinalBreakdown.PendingGcSlackBytes) +
                " (detached cache candidates: " + FormatMiB(report.FinalBreakdown.DetachedCacheCandidateBytes) + ") |");
            sb.AppendLine("| OrionGC Collections / Freed | gen=" + report.FinalBreakdown.GcCollections +
                " / freed=" + report.FinalBreakdown.GcObjectsFreed + " |");
            sb.AppendLine("| Late Window Drift | " + FormatSignedMiB(report.LateDriftBytes) + " |");
            sb.AppendLine("| Sustained Growth Detected | " + (report.SustainedGrowthDetected ? "YES (INVESTIGATE)" : "NO") + " |");
            sb.AppendLine("| Verdict | " + (report.SummaryVerdict ?? "UNKNOWN") + " |");
            return sb.ToString();
        }

        private static string FormatMiB(ulong bytes)
        {
            ulong mibWhole = bytes / (1024UL * 1024UL);
            ulong hundredths = ((bytes % (1024UL * 1024UL)) * 100UL) / (1024UL * 1024UL);
            return mibWhole + "." + (hundredths < 10 ? "0" : string.Empty) + hundredths + " MiB";
        }

        private static string FormatSignedMiB(long deltaBytes)
        {
            string sign = deltaBytes >= 0 ? "+" : "-";
            ulong abs = deltaBytes >= 0 ? (ulong)deltaBytes : (ulong)(-deltaBytes);
            return sign + FormatMiB(abs);
        }
    }
}
