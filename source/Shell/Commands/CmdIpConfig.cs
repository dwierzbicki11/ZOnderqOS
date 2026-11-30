using System;
using ZonderqOS.Security;

namespace ZonderqOS.Commands
{
    public sealed class CmdIpConfig : ICommand
    {
        public string Name => "ipconfig";
        public string Description => "Display or manage IPv4 interface configuration: ipconfig [/all|/renew|/release|/flushdns|/displaydns]";

        public void Execute(string[] args, ref string currentPath)
        {
            if (args == null || args.Length <= 1)
            {
                Network.ShowIpConfig(showAll: false);
                CommandIO.LastCommandSuccess = true;
                return;
            }

            string opt = (args[1] ?? string.Empty).Trim().ToLowerInvariant();
            switch (opt)
            {
                case "/all":
                case "-a":
                case "--all":
                    Network.ShowIpConfig(showAll: true);
                    CommandIO.LastCommandSuccess = true;
                    return;

                case "/renew":
                case "--renew":
                case "renew":
                    if (!RequireRoot("ipconfig /renew"))
                        return;
                    CommandIO.LastCommandSuccess = Network.RenewDhcp();
                    return;

                case "/release":
                case "--release":
                case "release":
                    if (!RequireRoot("ipconfig /release"))
                        return;
                    CommandIO.LastCommandSuccess = Network.ReleaseDhcp();
                    return;

                case "/flushdns":
                case "--flushdns":
                case "flushdns":
                    Network.FlushDnsCache();
                    WriteMessage.WriteOK("Successfully flushed the DNS Resolver Cache.", "NET");
                    CommandIO.LastCommandSuccess = true;
                    return;

                case "/displaydns":
                case "--displaydns":
                case "displaydns":
                    Network.ShowDnsCacheAndStatus();
                    CommandIO.LastCommandSuccess = true;
                    return;

                case "/?":
                case "-h":
                case "--help":
                    PrintUsage();
                    CommandIO.LastCommandSuccess = true;
                    return;

                default:
                    CommandIO.WriteLine("ipconfig: unrecognized option '" + args[1] + "'");
                    PrintUsage();
                    CommandIO.LastCommandSuccess = false;
                    return;
            }
        }

        private static bool RequireRoot(string action)
        {
            if (SecurityContext.IsAuthenticated && SecurityContext.CurrentUid == 0)
                return true;
            WriteMessage.WriteError("Root privileges are required for '" + action + "'.", "NET");
            CommandIO.LastCommandSuccess = false;
            return false;
        }

        private static void PrintUsage()
        {
            CommandIO.WriteLine("Usage: ipconfig [/all | /renew | /release | /flushdns | /displaydns]");
        }
    }
}
