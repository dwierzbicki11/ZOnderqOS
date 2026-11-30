using System;
using ZonderqOS.Security;

namespace ZonderqOS.Commands
{
    public sealed class CmdDhcp : ICommand
    {
        public string Name => "dhcp";
        public string Description => "DHCPv4 client control: dhcp [renew | release | status | acquire]";

        public void Execute(string[] args, ref string currentPath)
        {
            if (args == null || args.Length < 2)
            {
                Network.ShowDhcpStatus();
                CommandIO.WriteLine("Usage: dhcp [renew | release | status | acquire]");
                CommandIO.LastCommandSuccess = true;
                return;
            }

            string sub = (args[1] ?? string.Empty).Trim().ToLowerInvariant();
            switch (sub)
            {
                case "renew":
                    if (!RequireRoot("dhcp renew"))
                        return;
                    CommandIO.LastCommandSuccess = Network.RenewDhcp();
                    return;

                case "release":
                    if (!RequireRoot("dhcp release"))
                        return;
                    CommandIO.LastCommandSuccess = Network.ReleaseDhcp();
                    return;

                case "acquire":
                case "discover":
                case "start":
                    if (!RequireRoot("dhcp acquire"))
                        return;
                    CommandIO.LastCommandSuccess = Network.ConfigureDhcp();
                    return;

                case "status":
                case "info":
                    Network.ShowDhcpStatus();
                    CommandIO.LastCommandSuccess = true;
                    return;

                case "-h":
                case "--help":
                    CommandIO.WriteLine("Usage: dhcp [renew | release | status | acquire]");
                    CommandIO.LastCommandSuccess = true;
                    return;

                default:
                    CommandIO.WriteLine("dhcp: unknown subcommand '" + args[1] + "'");
                    CommandIO.WriteLine("Usage: dhcp [renew | release | status | acquire]");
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
    }
}
