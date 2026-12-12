using ZonderqOS.SystemCore;

namespace ZonderqOS.Commands
{
    // Preserve the shell name, but only report a runtime-proven SMP state.
    public sealed class CmdSmtCheck : ICommand
    {
        public string Name => "smtcheck";
        public string Description => "Report real managed SMP/SMT readiness";

        public void Execute(string[] args, ref string currentPath)
        {
            HardwareSnapshot h = HardwareSnapshot.Capture();
            CommandIO.WriteLine("[SMTCHECK] detected=" + h.LogicalProcessors +
                               " active=" + h.ActiveCpuCount +
                               " physical=" + h.PhysicalCores +
                               " threads_per_core=" + h.ThreadsPerCore);
            CommandIO.WriteLine("[SMTCHECK] status=" + h.SmpStatus);
            if (h.ManagedSmpReady)
            {
                CommandIO.WriteLine("[SMTCHECK] PASS: scheduler reports active managed CPUs");
                CommandIO.LastCommandSuccess = true;
            }
            else
            {
                CommandIO.WriteLine("[SMTCHECK] FAIL: no certified AP or managed multicore execution");
                CommandIO.LastCommandSuccess = false;
            }
        }
    }
}
