using System;
using ZonderqOS.Security;

namespace ZonderqOS.Commands
{
    public sealed class CmdRoute : ICommand
    {
        public string Name => "route";
        public string Description => "Inspect or update IPv4 routing table: route [print|show|-n|get <ip>|set-gw <gateway>]";

        public void Execute(string[] args, ref string currentPath)
        {
            if (args == null || args.Length <= 1)
            {
                Network.ShowRouteTable();
                CommandIO.LastCommandSuccess = true;
                return;
            }

            string sub = (args[1] ?? string.Empty).Trim().ToLowerInvariant();
            switch (sub)
            {
                case "print":
                case "show":
                case "-n":
                    Network.ShowRouteTable();
                    CommandIO.LastCommandSuccess = true;
                    return;

                case "get":
                    if (args.Length < 3 || string.IsNullOrWhiteSpace(args[2]))
                    {
                        CommandIO.WriteLine("Usage: route get <destination_ipv4>");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                    bool ok = Network.TryLookupRoute(args[2], out string summary);
                    CommandIO.WriteLine(summary);
                    CommandIO.LastCommandSuccess = ok;
                    return;

                case "set-gw":
                case "default":
                    if (!SecurityContext.IsAuthenticated || SecurityContext.CurrentUid != 0)
                    {
                        WriteMessage.WriteError("Root privileges are required for 'route " + sub + "'.", "NET");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                    if (args.Length < 3 || string.IsNullOrWhiteSpace(args[2]))
                    {
                        CommandIO.WriteLine("Usage: route set-gw <gateway_ipv4>");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                    if (Network.SetDefaultGateway(args[2], out string gwErr))
                    {
                        CommandIO.LastCommandSuccess = true;
                    }
                    else
                    {
                        WriteMessage.WriteError("route set-gw failed: " + gwErr, "NET");
                        CommandIO.LastCommandSuccess = false;
                    }
                    return;

                case "-h":
                case "--help":
                    PrintUsage();
                    CommandIO.LastCommandSuccess = true;
                    return;

                default:
                    CommandIO.WriteLine("route: unknown subcommand '" + args[1] + "'");
                    PrintUsage();
                    CommandIO.LastCommandSuccess = false;
                    return;
            }
        }

        private static void PrintUsage()
        {
            CommandIO.WriteLine("Usage: route [print | show | -n | get <ipv4> | set-gw <gateway_ipv4>]");
        }
    }
}
