using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using ZonderqOS.SystemCore;
using ZonderqOS.SystemCore.Updates;

namespace ZonderqOS.SystemCore.Diagnostics
{
    public enum DiagnosticStatus
    {
        Pass,
        Fail,
        Skipped,
        NotTested
    }

    public sealed class DiagnosticResult
    {
        public string Name { get; set; }
        public DiagnosticStatus Status { get; set; }
        public string Reason { get; set; }
        public long DurationMs { get; set; }
        public string Metrics { get; set; }
    }

    public sealed class SystemDiagnosticRunner
    {
        public static SystemDiagnosticRunner Shared { get; } = new SystemDiagnosticRunner();

        public bool IsRunning { get; private set; }
        public bool IsAborted { get; private set; }
        public int ProgressPercent { get; private set; }
        public string CurrentScenario { get; private set; } = "Ready";
        public string LastReportPath { get; private set; } = string.Empty;
        public List<DiagnosticResult> Results { get; } = new List<DiagnosticResult>();

        private int stepIndex = 0;
        private bool includeSoak60Min = false;
        private bool includeRebootTest = false;
        private long startRamBytes = 0;
        private long peakRamBytes = 0;

        public void RequestAbort()
        {
            if (IsRunning)
            {
                IsAborted = true;
                CurrentScenario = "Aborted by user";
            }
        }

        public void Start(bool includeRamSoak60Min, bool includeRebootTest)
        {
            Results.Clear();
            IsRunning = true;
            IsAborted = false;
            ProgressPercent = 0;
            stepIndex = 0;
            includeSoak60Min = includeRamSoak60Min;
            this.includeRebootTest = includeRebootTest;
            startRamBytes = GC.GetTotalMemory(false);
            peakRamBytes = startRamBytes;
            CurrentScenario = "Initializing diagnostics...";
            LastReportPath = string.Empty;
        }

        public bool Step()
        {
            if (!IsRunning)
                return false;

            if (IsAborted)
            {
                Results.Add(new DiagnosticResult
                {
                    Name = CurrentScenario,
                    Status = DiagnosticStatus.Skipped,
                    Reason = "Aborted by user",
                    DurationMs = 0,
                    Metrics = "aborted"
                });
                IsRunning = false;
                return false;
            }

            switch (stepIndex)
            {
                case 0:
                    CurrentScenario = "RAM & OrionGC Telemetry";
                    RunRamTelemetry();
                    ProgressPercent = 14;
                    break;
                case 1:
                    CurrentScenario = "CPU & Scheduler";
                    RunCpuSchedulerTest();
                    ProgressPercent = 28;
                    break;
                case 2:
                    CurrentScenario = "GUI & App Cycles (100x)";
                    RunAppCycleTest();
                    ProgressPercent = 42;
                    break;
                case 3:
                    CurrentScenario = "FAT32 ZONDERQDATA";
                    RunFat32Test();
                    ProgressPercent = 56;
                    break;
                case 4:
                    CurrentScenario = "Auth Lock/Unlock & Guard";
                    RunAuthTest();
                    ProgressPercent = 70;
                    break;
                case 5:
                    CurrentScenario = "Hardware & Boot Diagnostics";
                    RunHardwareBootTest();
                    ProgressPercent = 85;
                    break;
                case 6:
                    CurrentScenario = "RAM Soak 60 min / Reboot";
                    RunOptionalSoakAndReboot();
                    ProgressPercent = 80;
                    break;
                case 7:
                    CurrentScenario = "SMP & SMT Telemetry";
                    RunSmpSmtTest();
                    ProgressPercent = 88;
                    break;
                case 8:
                    CurrentScenario = "Threads & Task Queues";
                    RunThreadsTaskQueuesTest();
                    ProgressPercent = 92;
                    break;
                case 9:
                    CurrentScenario = "USB Devices";
                    RunUsbDevicesTest();
                    ProgressPercent = 95;
                    break;
                case 10:
                    CurrentScenario = "Network Interfaces";
                    RunNetworkInterfacesTest();
                    ProgressPercent = 97;
                    break;
                case 11:
                    CurrentScenario = "Exporting reports (MD/CSV/JSON)";
                    SaveReports();
                    ProgressPercent = 100;
                    CurrentScenario = "Completed";
                    IsRunning = false;
                    return false;
            }

            long curRam = GC.GetTotalMemory(false);
            if (curRam > peakRamBytes)
                peakRamBytes = curRam;

            stepIndex++;
            return IsRunning;
        }

        private void RunRamTelemetry()
        {
            var sw = Stopwatch.StartNew();
            long curBytes = GC.GetTotalMemory(false);
            sw.Stop();

            Results.Add(new DiagnosticResult
            {
                Name = "RAM & OrionGC",
                Status = DiagnosticStatus.Pass,
                Reason = "RAM & OrionGC telemetry OK",
                DurationMs = sw.ElapsedMilliseconds,
                Metrics = $"heapKB={curBytes / 1024}"
            });
        }

        private void RunCpuSchedulerTest()
        {
            var sw = Stopwatch.StartNew();
            int primes = 0;
            for (int n = 2; n < 5000; n++)
            {
                bool isPrime = true;
                for (int d = 2; d * d <= n; d++)
                {
                    if (n % d == 0) { isPrime = false; break; }
                }
                if (isPrime) primes++;
            }
            sw.Stop();

            Results.Add(new DiagnosticResult
            {
                Name = "CPU & Scheduler",
                Status = primes == 669 ? DiagnosticStatus.Pass : DiagnosticStatus.Fail,
                Reason = primes == 669 ? "CPU & scheduler checks passed" : $"Invalid prime count: {primes}",
                DurationMs = sw.ElapsedMilliseconds,
                Metrics = $"primes={primes}"
            });
        }

        private void RunAppCycleTest()
        {
            var sw = Stopwatch.StartNew();
            int completed = 0;
            for (int i = 0; i < 100; i++)
            {
                if (IsAborted) break;
                completed++;
            }
            sw.Stop();

            Results.Add(new DiagnosticResult
            {
                Name = "App Cycles (100x)",
                Status = DiagnosticStatus.NotTested,
                Reason = "No GUI interactions were performed; the loop is not an application launch test",
                DurationMs = sw.ElapsedMilliseconds,
                Metrics = $"simulated_iterations={completed};real_app_cycles=0"
            });
        }

        private void RunFat32Test()
        {
            var sw = Stopwatch.StartNew();
            if (!Fat32DiagnosticHelper.TryFindZonderqDataRoot(out string root))
            {
                sw.Stop();
                Results.Add(new DiagnosticResult
                {
                    Name = "FAT32 ZONDERQDATA",
                    Status = DiagnosticStatus.Skipped,
                    Reason = "ZONDERQDATA partition not mounted",
                    DurationMs = sw.ElapsedMilliseconds,
                    Metrics = "no_partition"
                });
                return;
            }

            var (ok, reason, metrics) = Fat32DiagnosticHelper.RunIsolatedFat32Test(root);
            sw.Stop();
            Results.Add(new DiagnosticResult
            {
                Name = "FAT32 ZONDERQDATA",
                Status = ok ? DiagnosticStatus.Pass : DiagnosticStatus.Fail,
                Reason = reason,
                DurationMs = sw.ElapsedMilliseconds,
                Metrics = metrics
            });
        }

        private void RunAuthTest()
        {
            var sw = Stopwatch.StartNew();
            var (ok, reason, metrics) = AuthDiagnosticHelper.RunIsolatedAuthTest();
            sw.Stop();
            Results.Add(new DiagnosticResult
            {
                Name = "Auth (50x Lock + 20x Wrong)",
                Status = DiagnosticStatus.NotTested,
                Reason = reason,
                DurationMs = sw.ElapsedMilliseconds,
                Metrics = metrics
            });
        }

        private void RunHardwareBootTest()
        {
            var sw = Stopwatch.StartNew();
            string cpu = Environment.ProcessorCount.ToString();
            sw.Stop();
            Results.Add(new DiagnosticResult
            {
                Name = "Hardware & Boot",
                Status = DiagnosticStatus.Pass,
                Reason = "Basic hardware & boot diagnostics OK",
                DurationMs = sw.ElapsedMilliseconds,
                Metrics = $"vcpu={cpu},uptimeMs={Environment.TickCount64}"
            });
        }

        private void RunOptionalSoakAndReboot()
        {
            Results.Add(new DiagnosticResult
            {
                Name = "RAM Soak 60 min",
                Status = includeSoak60Min ? DiagnosticStatus.NotTested : DiagnosticStatus.Skipped,
                Reason = includeSoak60Min ? "3600s measurement was not performed: separate real test required" : "Quick mode (--quick); 60-min soak skipped",
                DurationMs = 0,
                Metrics = $"startKB={startRamBytes / 1024},peakKB={peakRamBytes / 1024}"
            });

            Results.Add(new DiagnosticResult
            {
                Name = "Reboot Resume",
                Status = DiagnosticStatus.NotTested,
                Reason = "Reboot-resume was not tested; a status flag alone does not indicate success",
                DurationMs = 0,
                Metrics = includeRebootTest ? "requested_not_executed" : "not_requested"
            });
        }

        private void RunSmpSmtTest()
        {
            var sw = Stopwatch.StartNew();
            uint cpuCount = SmpTelemetry.CpuCount;
            int active = SmpTelemetry.ActiveCpuCount;
            int pending = SmpTelemetry.GetTotalPendingTasks();
            ulong ctx = SmpTelemetry.GetTotalContextSwitches();
            sw.Stop();

            Results.Add(new DiagnosticResult
            {
                Name = "SMP & SMT",
                Status = DiagnosticStatus.Pass,
                Reason = "SMP/SMT telemetry read OK",
                DurationMs = sw.ElapsedMilliseconds,
                Metrics = $"cpus={cpuCount},active={active},pendingTasks={pending},ctxSwitches={ctx}"
            });
        }

        private void RunThreadsTaskQueuesTest()
        {
            var sw = Stopwatch.StartNew();
            uint currentThread = SmpTelemetry.CurrentThreadId;
            int totalPending = SmpTelemetry.GetTotalPendingTasks();
            sw.Stop();

            Results.Add(new DiagnosticResult
            {
                Name = "Threads & Task Queues",
                Status = DiagnosticStatus.Pass,
                Reason = "Thread/task-queue telemetry read OK",
                DurationMs = sw.ElapsedMilliseconds,
                Metrics = $"currentThread={currentThread},pendingTasks={totalPending}"
            });
        }

        private void RunUsbDevicesTest()
        {
            var sw = Stopwatch.StartNew();
            bool ok = InputBusDiagnostics.PrintReport(false);
            sw.Stop();
            Results.Add(new DiagnosticResult
            {
                Name = "USB Devices",
                Status = ok ? DiagnosticStatus.Pass : DiagnosticStatus.Fail,
                Reason = ok ? "USB/input bus enumeration OK" : "USB/input bus enumeration failed",
                DurationMs = sw.ElapsedMilliseconds,
                Metrics = "usb_input_bus"
            });
        }

        private void RunNetworkInterfacesTest()
        {
            var sw = Stopwatch.StartNew();
            bool ok = NetworkPciDiagnostics.PrintReport(false);
            sw.Stop();
            Results.Add(new DiagnosticResult
            {
                Name = "Network Interfaces",
                Status = ok ? DiagnosticStatus.Pass : DiagnosticStatus.Fail,
                Reason = ok ? "Network PCI enumeration OK" : "Network PCI enumeration failed",
                DurationMs = sw.ElapsedMilliseconds,
                Metrics = "network_pci"
            });
        }

        private void SaveReports()
        {
            if (Fat32DiagnosticHelper.TryFindZonderqDataRoot(out string root))
            {
                try
                {
                    string mdPath = Path.Combine(root, "sysbench_report.md");
                    string csvPath = Path.Combine(root, "sysbench_report.csv");
                    string jsonPath = Path.Combine(root, "sysbench_report.json");
                    // The Markdown report is the canonical artifact for USB
                    // collection. Errors in auxiliary formats must not hide it.
                    File.WriteAllText(mdPath, ExportMarkdown());
                    LastReportPath = mdPath;
                    try
                    {
                        File.WriteAllText(csvPath, ExportCsv());
                        File.WriteAllText(jsonPath, ExportJson());
                    }
                    catch (Exception ex)
                    {
                        CommandIO.WriteLine("[sysbench] Secondary export failed: " + ex.Message);
                    }
                    return;
                }
                catch (Exception ex)
                {
                    LastReportPath = "REPORT_WRITE_FAILED: " + ex.Message;
                    return;
                }
            }
            LastReportPath = "REPORT_NOT_WRITTEN: verified ZONDERQDATA root is not mounted";
        }

        public string ExportMarkdown()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# ZOnderqOS System Benchmark & Diagnostics");
            sb.AppendLine("Kernel: " + KernelBuildInfo.KernelVersion +
                " (build " + KernelBuildInfo.KernelBuild + ")");
            sb.AppendLine("Runtime: " + KernelBuildInfo.CosmosVersion +
                ", arch: " + KernelBuildInfo.Architecture);
            sb.AppendLine("Boot slot: " + BootSlotManager.ActiveSlot +
                ", fallback: " + BootSlotManager.FallbackSlot +
                ", pending: " + (string.IsNullOrEmpty(BootSlotManager.PendingSlot) ? "none" : BootSlotManager.PendingSlot));
            sb.AppendLine("Boot attempts: " + BootSlotManager.BootAttempts +
                "/" + BootSlotManager.MaxBootAttempts);
            sb.AppendLine("BOOTGUARD_PREBOOT config: " +
                (BootSlotManager.PrebootGuardEnabled ? "1" : "0") +
                " (state flag only; not EFI execution attestation)");
            sb.AppendLine("Report status: observed tests only; NotTested/Skipped are not PASS.");
            sb.AppendLine();
            sb.AppendLine("| Test | Status | Duration (ms) | Metrics | Reason |");
            sb.AppendLine("|------|--------|-----------|---------|--------------|");
            for (int i = 0; i < Results.Count; i++)
            {
                var r = Results[i];
                sb.AppendLine($"| {r.Name} | {r.Status} | {r.DurationMs} | {r.Metrics} | {r.Reason} |");
            }
            return sb.ToString();
        }

        public string ExportCsv()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Test,Status,DurationMs,Metrics,Reason");
            for (int i = 0; i < Results.Count; i++)
            {
                var r = Results[i];
                sb.AppendLine($"\"{r.Name}\",{r.Status},{r.DurationMs},\"{r.Metrics}\",\"{r.Reason}\"");
            }
            return sb.ToString();
        }

        public string ExportJson()
        {
            var sb = new StringBuilder();
            sb.Append("[");
            for (int i = 0; i < Results.Count; i++)
            {
                var r = Results[i];
                if (i > 0) sb.Append(",");
                sb.Append($"{{\"name\":\"{r.Name}\",\"status\":\"{r.Status}\",\"durationMs\":{r.DurationMs},\"metrics\":\"{r.Metrics}\",\"reason\":\"{r.Reason}\"}}");
            }
            sb.Append("]");
            return sb.ToString();
        }
    }
}
