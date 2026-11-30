using System;
using ZonderqOS.Security;

namespace ZonderqOS.Commands
{
    public class CmdNetwork : ICommand
    {
        public string Name { get; } = "net";
        public string Description { get; } = "Network management & diagnostics: net [status | interfaces | dhcp | ping | dns | stats | renew | release | tcp | udp | selftest | device]";

        public void Execute(string[] args, ref string currentPath)
        {
            if (args.Length < 2)
            {
                CommandIO.WriteLine("Usage:");
                CommandIO.WriteLine("  net status                       - Show network stack, IPv4, routes, DHCP & traffic status");
                CommandIO.WriteLine("  net interfaces [down|up|reconnect] - List runtime NICs + PCI inventory, or disconnect/reconnect");
                CommandIO.WriteLine("  net info                         - Show active interface details and traffic counters");
                CommandIO.WriteLine("  net dhcp [renew|release|status]  - Acquire, renew, release, or inspect DHCPv4 lease");
                CommandIO.WriteLine("  net renew                        - Renew active DHCPv4 lease (RFC 2131 RENEWING)");
                CommandIO.WriteLine("  net release                      - Release active DHCPv4 lease (RFC 2131 DHCPRELEASE)");
                CommandIO.WriteLine("  net ping <host> [count] [ms]     - Send ICMP echo probes and print RTT/loss stats");
                CommandIO.WriteLine("  net dns <domain|--cache|--flush> [ms] [--nocache] - Resolve DNS with TTL cache or manage cache");
                CommandIO.WriteLine("  net stats [--reset]              - Show detailed L2/DHCP/ICMP/UDP/DNS/TCP statistics");
                CommandIO.WriteLine("  net tcp <host> <port>            - Test TCP connection and clean teardown");
                CommandIO.WriteLine("  net udp <ip> <port> <message>    - Send a UDP packet");
                CommandIO.WriteLine("  net selftest [https_url]         - Run 9-stage network, HTTPS TLS & RAM stability suite");
                CommandIO.WriteLine("  net asus                         - Run ASUS X540LA PCI/USB Tethering readiness & network suite");
                CommandIO.WriteLine("  net device <id>                  - Switch active network adapter");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            string subCommand = args[1].ToLower();
            switch (subCommand)
            {
                case "status":
                    Network.ShowStatus();
                    CommandIO.LastCommandSuccess = true;
                    return;

                case "interfaces":
                case "if":
                case "ifaces":
                    if (args.Length >= 3)
                    {
                        string ifaceAction = args[2].ToLower();
                        if (ifaceAction == "down" || ifaceAction == "disconnect")
                        {
                            if (!RequireRoot("disconnect")) return;
                            CommandIO.LastCommandSuccess = Network.DisconnectActiveInterface();
                            return;
                        }
                        if (ifaceAction == "up" || ifaceAction == "reconnect")
                        {
                            if (!RequireRoot("reconnect")) return;
                            CommandIO.LastCommandSuccess = Network.ReconnectActiveInterface();
                            return;
                        }
                    }
                    Network.ShowInterfacesDetailed();
                    CommandIO.LastCommandSuccess = true;
                    return;

                case "disconnect":
                    if (!RequireRoot("disconnect"))
                        return;
                    CommandIO.LastCommandSuccess = Network.DisconnectActiveInterface();
                    return;

                case "reconnect":
                    if (!RequireRoot("reconnect"))
                        return;
                    CommandIO.LastCommandSuccess = Network.ReconnectActiveInterface();
                    return;

                case "info":
                case "diag":
                    Network.ShowInterfaceInfo();
                    CommandIO.LastCommandSuccess = Network.ActiveDevice != null;
                    return;

                case "dhcp":
                    if (args.Length >= 3)
                    {
                        string dhcpAction = args[2].ToLower();
                        if (dhcpAction == "status" || dhcpAction == "info")
                        {
                            Network.ShowDhcpStatus();
                            CommandIO.LastCommandSuccess = true;
                            return;
                        }
                        if (dhcpAction == "renew")
                        {
                            if (!RequireRoot("renew")) return;
                            CommandIO.LastCommandSuccess = Network.RenewDhcp();
                            return;
                        }
                        if (dhcpAction == "release")
                        {
                            if (!RequireRoot("release")) return;
                            CommandIO.LastCommandSuccess = Network.ReleaseDhcp();
                            return;
                        }
                    }
                    if (!RequireRoot("dhcp"))
                        return;
                    CommandIO.LastCommandSuccess = Network.ConfigureDhcp();
                    return;

                case "renew":
                    if (!RequireRoot("renew"))
                        return;
                    CommandIO.LastCommandSuccess = Network.RenewDhcp();
                    return;

                case "release":
                    if (!RequireRoot("release"))
                        return;
                    CommandIO.LastCommandSuccess = Network.ReleaseDhcp();
                    return;

                case "ping":
                    if (args.Length < 3 || string.IsNullOrWhiteSpace(args[2]))
                    {
                        CommandIO.WriteLine("Usage: net ping <host> [count] [timeout_ms]");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                    int pingCount = 4;
                    int pingTimeout = 3000;
                    if (args.Length >= 4 && (!int.TryParse(args[3], out pingCount) || pingCount < 1 || pingCount > 10))
                    {
                        CommandIO.WriteLine("net ping: count must be between 1 and 10");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                    if (args.Length >= 5 && (!int.TryParse(args[4], out pingTimeout) || pingTimeout < 250 || pingTimeout > 10000))
                    {
                        CommandIO.WriteLine("net ping: timeout must be between 250 and 10000 ms");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                    CommandIO.LastCommandSuccess = Network.PingHost(args[2], pingCount, pingTimeout);
                    return;

                case "dns":
                    if (args.Length < 3)
                    {
                        CommandIO.WriteLine("Usage: net dns <domain|--cache|--flush> [timeout_ms] [--nocache]");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }

                    string dnsArg = args[2].Trim();
                    if (dnsArg.Equals("--cache", StringComparison.OrdinalIgnoreCase) ||
                        dnsArg.Equals("cache", StringComparison.OrdinalIgnoreCase) ||
                        dnsArg.Equals("status", StringComparison.OrdinalIgnoreCase))
                    {
                        Network.ShowDnsCacheAndStatus();
                        CommandIO.LastCommandSuccess = true;
                        return;
                    }
                    if (dnsArg.Equals("--flush", StringComparison.OrdinalIgnoreCase) ||
                        dnsArg.Equals("flush", StringComparison.OrdinalIgnoreCase))
                    {
                        Network.FlushDnsCache();
                        WriteMessage.WriteOK("DNS cache flushed.", "NET");
                        CommandIO.LastCommandSuccess = true;
                        return;
                    }

                    int dnsTimeout = 3500;
                    bool bypassCache = false;
                    for (int i = 3; i < args.Length; i++)
                    {
                        if (args[i].Equals("--nocache", StringComparison.OrdinalIgnoreCase))
                            bypassCache = true;
                        else if (int.TryParse(args[i], out int parsedMs) && parsedMs >= 500 && parsedMs <= 15000)
                            dnsTimeout = parsedMs;
                    }

                    CommandIO.WriteLine("[NET] DNS lookup for: " + dnsArg + (bypassCache ? " (bypass cache)" : "") + "...");
                    string ip = Network.ResolveDns(dnsArg, dnsTimeout, bypassCache, out bool fromCache);
                    if (string.IsNullOrEmpty(ip))
                    {
                        CommandIO.WriteLine("[DNS] Failed to resolve host name (timeout/invalid/offline).");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }

                    CommandIO.WriteLine("[DNS] IP address for " + dnsArg + ": " + ip + (fromCache ? " (cached)" : " (live)"));
                    CommandIO.LastCommandSuccess = true;
                    return;

                case "stats":
                    if (args.Length >= 3 && args[2].Equals("--reset", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!RequireRoot("stats --reset"))
                            return;
                        Network.ResetStats();
                        WriteMessage.WriteOK("Network statistics reset.", "NET");
                    }
                    Network.ShowStats();
                    CommandIO.LastCommandSuccess = true;
                    return;

                case "udp":
                    if (args.Length < 5)
                    {
                        CommandIO.WriteLine("Usage: net udp <ip> <port> <message>");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }

                    if (!int.TryParse(args[3], out int port) || port < 1 || port > 65535)
                    {
                        CommandIO.WriteLine("[ERROR] Invalid port number.");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }

                    Network.SendUdpTest(args[2], port, args[4]);
                    CommandIO.LastCommandSuccess = true;
                    return;

                case "tcp":
                    if (args.Length < 4 || !int.TryParse(args[3], out int tcpPort) || tcpPort < 1 || tcpPort > 65535)
                    {
                        CommandIO.WriteLine("Usage: net tcp <host> <port>");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                    if (Network.TestTcpConnection(args[2], tcpPort, 5000, out int tcpMs, out string tcpErr))
                    {
                        WriteMessage.WriteOK("TCP connected to " + args[2] + ":" + tcpPort + " in " + tcpMs + " ms and closed cleanly.", "NET");
                        CommandIO.LastCommandSuccess = true;
                    }
                    else
                    {
                        WriteMessage.WriteError("TCP connect failed: " + tcpErr, "NET");
                        CommandIO.LastCommandSuccess = false;
                    }
                    return;

                case "selftest":
                case "asus":
                    string urlArg = args.Length >= 3 ? args[2] : null;
                    CommandIO.LastCommandSuccess = Network.RunSelfTest(urlArg);
                    return;

                case "device":
                    if (!RequireRoot("device"))
                        return;
                    if (args.Length < 3 || !int.TryParse(args[2], out int devIndex))
                    {
                        CommandIO.WriteLine("Usage: net device <adapter_index>");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }

                    CommandIO.LastCommandSuccess = Network.SetActiveDevice(devIndex);
                    return;

                default:
                    CommandIO.WriteLine("Unknown subcommand: " + subCommand);
                    CommandIO.LastCommandSuccess = false;
                    return;
            }
        }

        private static bool RequireRoot(string action)
        {
            if (SecurityContext.IsAuthenticated && SecurityContext.CurrentUid == 0)
                return true;

            WriteMessage.WriteError("Root privileges are required for 'net " + action + "'.", "NET");
            SecurityLogger.LogEvent("WARN",
                "Unauthorized 'net " + action + "' attempt by " +
                (SecurityContext.CurrentUser ?? "?") + " (uid=" + SecurityContext.CurrentUid + ")");
            CommandIO.LastCommandSuccess = false;
            return false;
        }
    }
}
