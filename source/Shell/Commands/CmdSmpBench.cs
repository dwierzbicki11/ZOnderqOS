using System;
using ZonderqOS.SystemCore;

namespace ZonderqOS.Commands
{
    public sealed class CmdSmpBench : ICommand
    {
        public string Name => "smpbench";
        public string Description => "Run SMP/SMT multi-core parallel execution, GC STW, and scaling benchmarks";

        public void Execute(string[] args, ref string currentPath)
        {
            SmpBenchmarkSuite.Run(toConsole: true);
        }
    }
}
