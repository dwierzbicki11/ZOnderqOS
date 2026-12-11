using System;
using System.IO;
using ZonderqOS.SystemCore;

namespace ZonderqOS.Commands
{
    public sealed class CmdSysReport : ICommand
    {
        public CmdSysReport(string name = "sysreport") => Name = name;

        public string Name { get; }
        public string Description => "Create a privacy-conscious system diagnostic report";

        public void Execute(string[] args, ref string currentPath)
        {
            if (!SecurityContext.IsAuthenticated)
            {
                WriteMessage.WriteError("Authentication required.", "SEC");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            if (args.Length == 3 && args[1] == "--debug")
            {
                CommandIO.LastCommandSuccess = false;
                if (SecurityContext.CurrentUid != 0 || (args[2] != "on" && args[2] != "off"))
                {
                    CommandIO.WriteLine("Root usage: diagnostics --debug on|off");
                    return;
                }
                SystemLogger.DebugEnabled = args[2] == "on";
                CommandIO.WriteLine("Debug events: " + args[2]);
                CommandIO.LastCommandSuccess = true;
                return;
            }

#if ZONDERQ_DIAGNOSTICS_TEST
            if (args.Length == 2 && args[1] == "--self-test" && SecurityContext.CurrentUid == 0)
            {
                DiagnosticsSelfTest.Run();
                return;
            }
#endif

            if (args.Length > 2 || (args.Length == 2 && args[1].StartsWith("--", StringComparison.Ordinal)))
            {
                CommandIO.WriteLine("Usage: diagnostics [path] or diagnostics --debug on|off");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            string path = args.Length > 1
                ? PathResolver.GetAbsolutePath(currentPath, args[1])
                : PathResolver.GetAbsolutePath(currentPath, "zonderq-diagnostic.txt");

            if (VirtualFs.IsVirtualPath(path) || Storage.FileStoragePolicy.IsReadOnlyMountPath(path))
            {
                WriteMessage.WriteError("sysreport: target is a read-only virtual filesystem.", "FS");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            bool existed = File.Exists(path);
            if (!PermissionManager.CanCreate(path, SecurityContext.CurrentUser))
            {
                WriteMessage.WriteError("Permission denied: cannot write " + path, "SEC");
                CommandIO.LastCommandSuccess = false;
                return;
            }

            try
            {
                string report = DiagnosticReportBuilder.Build();
                File.WriteAllText(path, report);

                if (!existed)
                    PermissionManager.SetPermission(path, SecurityContext.CurrentUser, 600);

                SystemLogger.Log(
                    SystemLogLevel.Info,
                    "DIAG",
                    "Diagnostic report exported.");

                WriteMessage.WriteOK("Diagnostic report written: " + path, "DIAG");
                CommandIO.LastCommandSuccess = true;
            }
            catch (Exception ex)
            {
                CommandIO.WriteLine("Diagnostic report failed: " + ex.Message);
                SystemLogger.Log(SystemLogLevel.Error, "DIAG", "Diagnostic report export failed.");
                CommandIO.LastCommandSuccess = false;
            }
        }
    }
}
