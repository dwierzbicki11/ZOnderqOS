using System;

namespace ZonderqOS.Commands
{
    public sealed class CmdNetstat : ICommand
    {
        public string Name => "netstat";
        public string Description => "Display network connections, interface table, routing table, and protocol statistics: netstat [-i|-s|-r|-a|-n]";

        public void Execute(string[] args, ref string currentPath)
        {
            bool showInterfaces = false;
            bool showStats = false;
            bool showRoutes = false;

            if (args != null)
            {
                for (int i = 1; i < args.Length; i++)
                {
                    string tok = (args[i] ?? string.Empty).Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(tok))
                        continue;

                    switch (tok)
                    {
                        case "-h":
                        case "--help":
                            PrintUsage();
                            CommandIO.LastCommandSuccess = true;
                            return;
                        case "-i":
                        case "--interfaces":
                            showInterfaces = true;
                            break;
                        case "-s":
                        case "--statistics":
                            showStats = true;
                            break;
                        case "-r":
                        case "--route":
                            showRoutes = true;
                            break;
                        case "-a":
                        case "-n":
                        case "-an":
                        case "-na":
                            break;
                        default:
                            CommandIO.WriteLine("netstat: invalid option '" + args[i] + "'");
                            PrintUsage();
                            CommandIO.LastCommandSuccess = false;
                            return;
                    }
                }
            }

            Network.ShowNetstat(showInterfaces, showStats, showRoutes);
            CommandIO.LastCommandSuccess = true;
        }

        private static void PrintUsage()
        {
            CommandIO.WriteLine("Usage: netstat [-a] [-n] [-i | --interfaces] [-s | --statistics] [-r | --route]");
        }
    }
}
