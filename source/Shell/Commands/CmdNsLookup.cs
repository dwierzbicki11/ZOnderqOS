using System;

namespace ZonderqOS.Commands
{
    public sealed class CmdNsLookup : ICommand
    {
        public string Name => "nslookup";
        public string Description => "Query DNS servers for a domain name: nslookup <domain> [dns_server] [--timeout ms] [--nocache]";

        public void Execute(string[] args, ref string currentPath)
        {
            if (args == null || args.Length < 2)
            {
                PrintUsage();
                CommandIO.LastCommandSuccess = false;
                return;
            }

            string domain = null;
            string customServer = null;
            int timeoutMs = 3500;
            bool bypassCache = false;

            for (int i = 1; i < args.Length; i++)
            {
                string tok = (args[i] ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(tok))
                    continue;

                if (tok == "-h" || tok == "--help")
                {
                    PrintUsage();
                    CommandIO.LastCommandSuccess = true;
                    return;
                }
                if (tok.Equals("--nocache", StringComparison.OrdinalIgnoreCase))
                {
                    bypassCache = true;
                    continue;
                }
                if (tok.Equals("--timeout", StringComparison.OrdinalIgnoreCase) || tok.Equals("-t", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out timeoutMs) || timeoutMs < 500 || timeoutMs > 15000)
                    {
                        CommandIO.WriteLine("nslookup: timeout must be between 500 and 15000 ms");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                    i++;
                    continue;
                }
                if (tok.StartsWith("-timeout=", StringComparison.OrdinalIgnoreCase))
                {
                    string v = tok.Substring(9);
                    if (!int.TryParse(v, out timeoutMs) || timeoutMs < 500 || timeoutMs > 15000)
                    {
                        CommandIO.WriteLine("nslookup: timeout must be between 500 and 15000 ms");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                    continue;
                }
                if (tok.StartsWith("-"))
                {
                    CommandIO.WriteLine("nslookup: unknown option '" + tok + "'");
                    PrintUsage();
                    CommandIO.LastCommandSuccess = false;
                    return;
                }

                if (domain == null)
                    domain = tok;
                else if (customServer == null)
                    customServer = tok;
                else
                {
                    CommandIO.WriteLine("nslookup: too many arguments");
                    PrintUsage();
                    CommandIO.LastCommandSuccess = false;
                    return;
                }
            }

            if (string.IsNullOrWhiteSpace(domain))
            {
                PrintUsage();
                CommandIO.LastCommandSuccess = false;
                return;
            }

            bool ok = Network.TryNslookup(domain, customServer, timeoutMs, bypassCache,
                out string resolvedIp, out string usedServer, out bool fromCache, out int elapsedMs, out string err);

            CommandIO.WriteLine("Server:  " + usedServer);
            CommandIO.WriteLine("Address: " + usedServer + "#53");
            CommandIO.WriteLine("");

            if (!ok)
            {
                CommandIO.WriteLine("** nslookup failed for '" + domain + "': " + err);
                CommandIO.LastCommandSuccess = false;
                return;
            }

            CommandIO.WriteLine(fromCache ? "Cached answer:" : "Non-authoritative answer:");
            CommandIO.WriteLine("Name:    " + domain);
            CommandIO.WriteLine("Address: " + resolvedIp);
            CommandIO.WriteLine("Time:    " + elapsedMs + " ms (" + (fromCache ? "cache hit" : "live UDP/53") + ")");
            CommandIO.LastCommandSuccess = true;
        }

        private static void PrintUsage()
        {
            CommandIO.WriteLine("Usage: nslookup <domain> [dns_server] [--timeout <ms>] [--nocache]");
        }
    }
}
