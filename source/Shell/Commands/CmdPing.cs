using System;

namespace ZonderqOS.Commands
{
    public sealed class CmdPing : ICommand
    {
        private const int DefaultCount = 4;
        private const int DefaultTimeoutMs = 3000;
        private const int MaxCount = 10;
        private const int MinTimeoutMs = 250;
        private const int MaxTimeoutMs = 10000;

        public string Name => "ping";
        public string Description => "ICMP echo utility: ping [-c count] [-w timeout_ms] <host> [count] [timeout_ms]";

        public void Execute(string[] args, ref string currentPath)
        {
            if (args == null || args.Length < 2)
            {
                PrintUsage();
                CommandIO.LastCommandSuccess = false;
                return;
            }

            string host = null;
            int count = DefaultCount;
            int timeoutMs = DefaultTimeoutMs;
            int positionalIndex = 0;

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

                if (tok == "-c" || tok == "-n")
                {
                    if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out count) || count < 1 || count > MaxCount)
                    {
                        CommandIO.WriteLine("ping: count must be between 1 and " + MaxCount);
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                    i++;
                    continue;
                }

                if (tok == "-w" || tok == "-W")
                {
                    if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out timeoutMs) ||
                        timeoutMs < MinTimeoutMs || timeoutMs > MaxTimeoutMs)
                    {
                        CommandIO.WriteLine("ping: timeout must be between " + MinTimeoutMs + " and " + MaxTimeoutMs + " ms");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                    i++;
                    continue;
                }

                if (tok.StartsWith("-"))
                {
                    CommandIO.WriteLine("ping: unknown option '" + tok + "'");
                    PrintUsage();
                    CommandIO.LastCommandSuccess = false;
                    return;
                }

                if (positionalIndex == 0)
                {
                    host = tok;
                }
                else if (positionalIndex == 1)
                {
                    if (!int.TryParse(tok, out count) || count < 1 || count > MaxCount)
                    {
                        CommandIO.WriteLine("ping: count must be between 1 and " + MaxCount);
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                }
                else if (positionalIndex == 2)
                {
                    if (!int.TryParse(tok, out timeoutMs) || timeoutMs < MinTimeoutMs || timeoutMs > MaxTimeoutMs)
                    {
                        CommandIO.WriteLine("ping: timeout must be between " + MinTimeoutMs + " and " + MaxTimeoutMs + " ms");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                }
                else
                {
                    CommandIO.WriteLine("ping: too many arguments");
                    PrintUsage();
                    CommandIO.LastCommandSuccess = false;
                    return;
                }
                positionalIndex++;
            }

            if (string.IsNullOrWhiteSpace(host))
            {
                PrintUsage();
                CommandIO.LastCommandSuccess = false;
                return;
            }

            if (!Network.IsReady || Network.ActiveDevice == null)
            {
                CommandIO.WriteLine("ping: network is offline or no supported interface is configured");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            CommandIO.LastCommandSuccess = Network.PingHost(host, count, timeoutMs);
        }

        private static void PrintUsage()
        {
            CommandIO.WriteLine("Usage: ping [-c count] [-w timeout_ms] <host> [count] [timeout_ms]");
        }
    }
}
