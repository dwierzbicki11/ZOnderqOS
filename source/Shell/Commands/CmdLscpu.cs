using ZonderqOS.SystemCore;

namespace ZonderqOS.Commands
{
    public sealed class CmdLscpu : ICommand
    {
        public string Name => "lscpu";
        public string Description => "Show CPU architecture, topology, cache and scheduler information";

        public void Execute(string[] args, ref string currentPath)
        {
            if (args.Length != 1)
            {
                CommandIO.WriteLine("Usage: lscpu");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            HardwareSnapshot h = HardwareSnapshot.Capture();
            CommandIO.WriteLine("Architecture:             " + h.Architecture);
            CommandIO.WriteLine("Vendor ID:                " + h.CpuVendor);
            CommandIO.WriteLine("Model name:               " + h.CpuBrand);
            CommandIO.WriteLine("CPU(s):                   " + h.OnlineCpuCount);
            CommandIO.WriteLine("Core(s):                  " + h.PhysicalCores);
            CommandIO.WriteLine("Thread(s) per core:       " + h.ThreadsPerCore);
            CommandIO.WriteLine("Topology source:          " + h.TopologySource);
            CommandIO.WriteLine("MADT CPU entries:         " + h.MadtCpuCount);
            CommandIO.WriteLine("Enabled CPU entries:      " + h.EnabledCpuCount);
            CommandIO.WriteLine("Active CPU(s):            " + h.ActiveCpuCount);
            CommandIO.WriteLine("SMP status:               " + h.SmpStatus);
            CommandIO.WriteLine("Managed SMP ready:        " + (h.ManagedSmpReady ? "yes" : "no"));
            CommandIO.WriteLine("BSP APIC ID:              " + (h.BspApicId >= 0 ? h.BspApicId.ToString() : "N/A"));
            CommandIO.WriteLine("APIC mode:                " + h.ApicMode);
            CommandIO.WriteLine("SMT/HT:                   " + (h.SmtSupported ? "supported" : "not reported"));
            CommandIO.WriteLine("Scheduler:                " + h.SchedulerName);
            CommandIO.WriteLine("Custom SMP/SMT:           disabled (upstream Cosmos " + KernelBuildInfo.CosmosSdkVersion + ")");
            CommandIO.WriteLine("Scheduler thread slots:   " + h.SchedulerThreadSlots);
#if ZONDERQ_ARCH_ARM64
            var armCpu = ZonderqOS.Platform.CpuHardwareInfo.Detect();
            CommandIO.WriteLine("Board:                    " + armCpu.BoardName);
            CommandIO.WriteLine("MIDR_EL1:                 0x" + armCpu.Midr.ToString("X8") + " (" + armCpu.CoreName + " " + armCpu.RevisionTag + ")");
            CommandIO.WriteLine("Physical address bits:    " + armCpu.PhysicalAddressBits + "-bit");
            CommandIO.WriteLine("Cache line size:          " + armCpu.CacheLineBytes + " B");
            CommandIO.WriteLine("Generic Timer clock:      " + ValueOrUnknown(armCpu.BusMHz) + " MHz");
#endif
            CommandIO.WriteLine("Base MHz:                 " + ValueOrUnknown(h.BaseMHz));
            CommandIO.WriteLine("Max MHz:                  " + ValueOrUnknown(h.MaxMHz));
            CommandIO.WriteLine("L1 cache:                 " + FormatBytes(h.L1Bytes));
            CommandIO.WriteLine("L2 cache:                 " + FormatBytes(h.L2Bytes));
            CommandIO.WriteLine("L3 cache:                 " + FormatBytes(h.L3Bytes));
            CommandIO.WriteLine("Virtualization:           " + (h.VirtualizationSupported ? "supported" : "not reported"));
            CommandIO.WriteLine("Hypervisor:               " + (h.HypervisorPresent ? "present" : "not detected"));
            CommandIO.WriteLine("Flags:                    " + h.CpuFeatures);
            CommandIO.LastCommandSuccess = true;
        }

        private static string ValueOrUnknown(int value) => value > 0 ? value.ToString() : "N/A";

        private static string FormatBytes(ulong bytes)
        {
            if (bytes == 0) return "N/A";
            if (bytes >= 1024UL * 1024UL) return (bytes / (1024UL * 1024UL)) + " MiB";
            if (bytes >= 1024UL) return (bytes / 1024UL) + " KiB";
            return bytes + " B";
        }
    }
}
