namespace ZonderqOS.Commands
{
    public class CmdDns : ICommand
    {
        public string Name => "dns";
        public string Description => "Resolve a DNS name or manage cache: dns <host|--cache|--flush> [--nocache]";

        public void Execute(string[] args, ref string currentPath)
        {
            if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
            {
                CommandIO.WriteLine("Usage: dns <host|--cache|--flush> [--nocache]");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            string host = args[1].Trim();
            if (host.Equals("--cache", System.StringComparison.OrdinalIgnoreCase))
            {
                Network.ShowDnsCacheAndStatus();
                CommandIO.LastCommandSuccess = true;
                return;
            }
            if (host.Equals("--flush", System.StringComparison.OrdinalIgnoreCase))
            {
                Network.FlushDnsCache();
                CommandIO.WriteLine("dns: cache flushed");
                CommandIO.LastCommandSuccess = true;
                return;
            }

            if (!Network.IsReady)
            {
                CommandIO.WriteLine("dns: network is not configured");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            bool bypassCache = args.Length >= 3 && args[2].Equals("--nocache", System.StringComparison.OrdinalIgnoreCase);
            string address = Network.ResolveDns(host, 3500, bypassCache, out bool fromCache);
            if (string.IsNullOrEmpty(address))
            {
                CommandIO.WriteLine("dns: could not resolve " + host);
                CommandIO.LastCommandSuccess = false;
                return;
            }

            CommandIO.WriteLine(host + " -> " + address + (fromCache ? " (cached)" : " (live)"));
            CommandIO.LastCommandSuccess = true;
        }
    }
}
