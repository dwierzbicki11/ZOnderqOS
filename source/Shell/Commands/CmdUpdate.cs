using System;
using System.Collections.Generic;
using System.IO;
using ZonderqOS.Security;
using ZonderqOS.SystemCore;
using ZonderqOS.SystemCore.Updates;

namespace ZonderqOS.Commands
{
    public sealed class CmdUpdate : ICommand
    {
        public string Name => "zupdate";
        public string Description => "System update manager: check, verify, install and rollback OS & kernel updates";

        public void Execute(string[] args, ref string currentPath)
        {
            UpdateManager.Initialize();
            BootSlotManager.Initialize();

            if (args.Length < 2)
            {
                PrintStatusOverview();
                CommandIO.LastCommandSuccess = true;
                return;
            }

            string subcmd = args[1].ToLowerInvariant();

            if (subcmd == "status")
            {
                PrintStatusOverview();
                CommandIO.LastCommandSuccess = true;
                return;
            }

            if (subcmd == "slots" || subcmd == "bootslots")
            {
                PrintSlotsDiagnostics();
                CommandIO.LastCommandSuccess = true;
                return;
            }

            if (subcmd == "check")
            {
                bool force = args.Length > 2 && args[2].ToLowerInvariant() == "--force";
                CommandIO.WriteLine(UpdateManager.SourceMode == UpdateSourceMode.UsbOffline
                    ? "Scanning USB devices and /updates..."
                    : UpdateManager.SourceMode == UpdateSourceMode.CloudOnly
                        ? "Checking " + UpdateManager.OtaSourceDescription + " ..."
                        : "Scanning USB devices and /updates, then " + UpdateManager.OtaSourceDescription + " ...");

                UpdatePackageInfo pkg;
                string msg;
                bool found = UpdateManager.CheckForUpdates(force, out pkg, out msg);

                if (found && pkg != null)
                {
                    bool remote = pkg.IsRemotePendingDownload;
                    WriteMessage.WriteOK(remote ? "Verified online update found!" : "Verified USB update found!", "UPDATE");
                    CommandIO.WriteLine("");
                    CommandIO.WriteLine("  Title:         " + pkg.Title);
                    CommandIO.WriteLine("  Target version: " + pkg.Version + " (Build " + pkg.BuildNumber + ")");
                    CommandIO.WriteLine("  Architecture:  " + pkg.Architecture);
                    CommandIO.WriteLine("  Severity:      " + pkg.Severity);
                    CommandIO.WriteLine("  Release date:  " + pkg.ReleaseDate);
                    CommandIO.WriteLine("  Digital signature: " + (pkg.IsSigned ? (pkg.IsSignatureValid ? "TRUSTED (SHA-256 / Ed25519)" : "INVALID!") : "MISSING"));
                    CommandIO.WriteLine("  Kernel checksum: " + (string.IsNullOrEmpty(pkg.KernelSha256) ? "Not specified" : pkg.KernelSha256));
                    if (remote)
                    {
                        CommandIO.WriteLine("  Source:        " + (string.IsNullOrEmpty(pkg.RemoteBaseUrl) ? UpdateManager.CloudServerUrl : pkg.RemoteBaseUrl));
                    }
                    else
                    {
                        CommandIO.WriteLine("  Kernel file:   " + (string.IsNullOrEmpty(pkg.KernelImagePath) ? "Missing from package" : pkg.KernelImagePath));
                        CommandIO.WriteLine("  File count:    " + (pkg.Files != null ? pkg.Files.Count.ToString() : "0"));
                    }
                    CommandIO.WriteLine("");
                    CommandIO.WriteLine("Changelog:");
                    for (int i = 0; i < pkg.Changelog.Length; i++)
                    {
                        CommandIO.WriteLine("  * " + pkg.Changelog[i]);
                    }
                    CommandIO.WriteLine("");
                    CommandIO.WriteLine(remote
                        ? "Run 'zupdate download' to fetch and verify it, then 'zupdate install'."
                        : "Run 'zupdate verify' to check SHA-256 or 'zupdate install' to install.");
                }
                else
                {
                    WriteMessage.WriteInfo(msg, "UPDATE");
                }
                CommandIO.LastCommandSuccess = true;
                return;
            }

            if (subcmd == "verify")
            {
                UpdatePackageInfo pkg;
                if (!UpdateManager.TryLoadDiskManifest(out pkg) || pkg == null)
                {
                    pkg = UpdateManager.AvailablePackage;
                }

                if (pkg == null)
                {
                    WriteMessage.WriteError("No package to verify. Insert a USB drive containing /updates/update.manifest.", "UPDATE");
                    CommandIO.LastCommandSuccess = false;
                    return;
                }

                CommandIO.WriteLine("Verifying package signature " + pkg.Version + "...");
                string error;
                bool ok = UpdateManager.VerifyPackageIntegrity(pkg, (pct, status) =>
                {
                    CommandIO.WriteLine(string.Format("  [{0,3}%] {1}", pct, status));
                }, out error);

                if (ok)
                {
                    WriteMessage.WriteOK("Package integrity and authenticity verified [PASS]", "UPDATE");
                    CommandIO.WriteLine("  Kernel SHA-256: " + pkg.ExpectedSha256);
                    CommandIO.WriteLine("  Digital signature: " + (pkg.IsSigned ? "TRUSTED (SHA-256 / Ed25519)" : "Missing (local package)"));
                    CommandIO.LastCommandSuccess = true;
                }
                else
                {
                    WriteMessage.WriteError("Verification failed: " + error, "UPDATE");
                    CommandIO.LastCommandSuccess = false;
                }
                return;
            }

            if (subcmd == "iso")
            {
                if (!RequireRootPrivilege(subcmd, "Root permissions are required to install an ISO update."))
                    return;

                string arg = args.Length > 2 ? args[2] : string.Empty;
                string inactiveSlot = BootSlotManager.GetInactiveSlot();
                bool ok;
                string isoErr;

                if (!string.IsNullOrEmpty(arg) &&
                    (arg.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                     arg.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                {
                    CommandIO.WriteLine("Downloading & installing ISO over network: " + arg + " -> Slot " + inactiveSlot + "...");
                    ok = UpdateManager.DownloadAndInstallIsoFromUrl(arg, (pct, status) =>
                    {
                        CommandIO.WriteLine(string.Format("  [{0,3}%] {1}", pct, status));
                    }, out isoErr);
                }
                else if (string.Equals(arg, "--github", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(arg, "--online", StringComparison.OrdinalIgnoreCase))
                {
                    CommandIO.WriteLine("Fetching latest GitHub Release ISO over HTTPS -> Slot " + inactiveSlot + "...");
                    ok = UpdateManager.DownloadAndInstallIsoFromUrl(null, (pct, status) =>
                    {
                        CommandIO.WriteLine(string.Format("  [{0,3}%] {1}", pct, status));
                    }, out isoErr);
                }
                else
                {
                    string isoPath = !string.IsNullOrEmpty(arg) ? arg : UpdateManager.FindIsoUpdateCandidate();
                    if (!string.IsNullOrEmpty(isoPath))
                    {
                        CommandIO.WriteLine("Installing update from local ISO: " + isoPath + " -> Slot " + inactiveSlot + "...");
                        ok = UpdateManager.InstallFromIso(isoPath, (pct, status) =>
                        {
                            CommandIO.WriteLine(string.Format("  [{0,3}%] {1}", pct, status));
                        }, out isoErr);
                    }
                    else
                    {
                        CommandIO.WriteLine("No local .iso found; fetching latest GitHub Release ISO over HTTPS -> Slot " + inactiveSlot + "...");
                        ok = UpdateManager.DownloadAndInstallIsoFromUrl(null, (pct, status) =>
                        {
                            CommandIO.WriteLine(string.Format("  [{0,3}%] {1}", pct, status));
                        }, out isoErr);
                    }
                }

                if (ok)
                {
                    WriteMessage.WriteOK("ISO update installed in slot " + inactiveSlot + "! Run 'reboot' to boot the new kernel.", "UPDATE");
                    CommandIO.LastCommandSuccess = true;
                }
                else
                {
                    WriteMessage.WriteError("ISO update failed: " + isoErr, "UPDATE");
                    CommandIO.LastCommandSuccess = false;
                }
                return;
            }

            if (subcmd == "apply" || subcmd == "install")
            {
                if (!RequireRootPrivilege(subcmd, "Root permissions are required to install updates."))
                    return;

                UpdatePackageInfo pkg = UpdateManager.AvailablePackage;
                if (pkg == null)
                {
                    string chkMsg;
                    UpdateManager.CheckForUpdates(false, out pkg, out chkMsg);
                }

                if (pkg == null)
                {
                    WriteMessage.WriteInfo("No pending USB or OTA updates. Run 'zupdate check --force'.", "UPDATE");
                    CommandIO.LastCommandSuccess = false;
                    return;
                }

                if (pkg.IsRemotePendingDownload)
                {
                    CommandIO.WriteLine("Downloading verified OTA update " + pkg.Version + " over HTTPS...");
                    if (!UpdateManager.DownloadOnlinePackage(pkg, (pct, status) =>
                    {
                        CommandIO.WriteLine(string.Format("  [{0,3}%] {1}", pct, status));
                    }, out string dlError))
                    {
                        WriteMessage.WriteError("OTA download failed: " + dlError, "UPDATE");
                        CommandIO.LastCommandSuccess = false;
                        return;
                    }
                    pkg = UpdateManager.AvailablePackage;
                }

                string inactiveSlot = BootSlotManager.GetInactiveSlot();
                CommandIO.WriteLine($"Installing version {pkg.Version} to separate boot slot {inactiveSlot}...");

                string error;
                bool ok = UpdateManager.ApplyUpdate(pkg, (pct, status) =>
                {
                    CommandIO.WriteLine(string.Format("  [{0,3}%] {1}", pct, status));
                }, out error);

                if (ok)
                {
                    WriteMessage.WriteOK($"Update installed in slot {inactiveSlot}! The new kernel will boot after restart.", "UPDATE");
                    CommandIO.WriteLine("Run 'reboot' to start the updated system.");
                    CommandIO.LastCommandSuccess = true;
                }
                else
                {
                    WriteMessage.WriteError("Update failed: " + error, "UPDATE");
                    CommandIO.LastCommandSuccess = false;
                }
                return;
            }

            if (subcmd == "rollback")
            {
                if (!RequireRootPrivilege(subcmd, "Root permissions are required for rollback."))
                    return;

                if (!UpdateManager.HasRollbackSnapshot())
                {
                    WriteMessage.WriteError("No recovery snapshot available.", "UPDATE");
                    CommandIO.LastCommandSuccess = false;
                    return;
                }

                CommandIO.WriteLine("Rolling back to the previous A/B slot...");
                string error;
                bool ok = UpdateManager.Rollback((pct, status) =>
                {
                    CommandIO.WriteLine(string.Format("  [{0,3}%] {1}", pct, status));
                }, out error);

                if (ok)
                {
                    WriteMessage.WriteOK("Previous system state and boot slot restored (" + BootSlotManager.ActiveSlot + "). Restart required.", "UPDATE");
                    CommandIO.WriteLine("Run 'reboot' to start the previous version.");
                    CommandIO.LastCommandSuccess = true;
                }
                else
                {
                    WriteMessage.WriteError("Rollback failed: " + error, "UPDATE");
                    CommandIO.LastCommandSuccess = false;
                }
                return;
            }

            if (subcmd == "history")
            {
                List<string> hist = UpdateManager.GetHistory();
                CommandIO.WriteLine("=== ZOnderqOS Update History ===");
                if (hist.Count == 0)
                {
                    CommandIO.WriteLine("  No entries in /var/log/update.log");
                }
                else
                {
                    for (int i = 0; i < hist.Count; i++)
                    {
                        CommandIO.WriteLine("  " + hist[i]);
                    }
                }
                CommandIO.LastCommandSuccess = true;
                return;
            }

            if (subcmd == "drives" || subcmd == "storage")
            {
                StorageEnvironmentInfo env = UpdateManager.GetStorageEnvironmentInfo();
                CommandIO.WriteLine("=== ZOnderqOS Update Environment and Storage ===");
                CommandIO.WriteLine("  System partition:      " + env.PartitionLabel + " (mounted at '/')");
                CommandIO.WriteLine("  Device type:           " + env.DeviceType);
                CommandIO.WriteLine("  Active boot slot:     Slot " + env.ActiveBootSlot);
                CommandIO.WriteLine("  Running kernel:        " + env.RunningKernelVersion + " (Build " + env.RunningKernelBuild + ")");
                CommandIO.WriteLine("  /updates directory:    " + (env.HasUpdatesDir ? "AVAILABLE" : "MISSING"));
                CommandIO.WriteLine("  Manifest file:         " + (env.HasManifest ? "DETECTED (" + env.ManifestPath + ")" : "MISSING"));
                CommandIO.WriteLine("  Payload directory:     " + (env.HasPayload ? "DETECTED (" + env.PayloadPath + ", files: " + env.PayloadFileCount + ")" : "MISSING"));
                CommandIO.WriteLine("  Kernel image:          " + (env.HasKernelBinary ? "DETECTED (" + env.KernelBinaryPath + ")" : "MISSING"));
                CommandIO.LastCommandSuccess = true;
                return;
            }

            if (subcmd == "source")
            {
                if (!RequireRootPrivilege(subcmd, "Root permissions are required to change update source mode."))
                    return;
                if (args.Length < 3)
                {
                    CommandIO.WriteLine("Current source: " + UpdateManager.SourceMode + " (usage: zupdate source <usb|auto|cloud>)");
                    CommandIO.LastCommandSuccess = true;
                    return;
                }
                string modeArg = args[2].Trim().ToLowerInvariant();
                if (modeArg == "usb") UpdateManager.SetSourceMode(UpdateSourceMode.UsbOffline);
                else if (modeArg == "auto") UpdateManager.SetSourceMode(UpdateSourceMode.CloudAuto);
                else if (modeArg == "cloud" || modeArg == "ota") UpdateManager.SetSourceMode(UpdateSourceMode.CloudOnly);
                else
                {
                    WriteMessage.WriteError("Invalid source mode. Use: usb | auto | cloud", "UPDATE");
                    CommandIO.LastCommandSuccess = false;
                    return;
                }
                WriteMessage.WriteOK("Update source set to: " + UpdateManager.SourceMode, "UPDATE");
                CommandIO.LastCommandSuccess = true;
                return;
            }

            if (subcmd == "channel")
            {
                if (args.Length < 3)
                {
                    CommandIO.WriteLine("Update channel: " + UpdateManager.Channel.ToString().ToLowerInvariant());
                    CommandIO.WriteLine("Usage: zupdate channel <stable|lts|beta|testing>  (beta and testing include pre-releases)");
                    CommandIO.LastCommandSuccess = true;
                    return;
                }
                if (!RequireRootPrivilege(subcmd, "Root permissions are required to change the update channel."))
                    return;
                string ch = args[2].Trim().ToLowerInvariant();
                UpdateChannel next;
                if (ch == "stable") next = UpdateChannel.Stable;
                else if (ch == "lts") next = UpdateChannel.Lts;
                else if (ch == "beta") next = UpdateChannel.Beta;
                else if (ch == "testing") next = UpdateChannel.Testing;
                else
                {
                    WriteMessage.WriteError("Unknown channel '" + args[2] + "'. Use stable, lts, beta or testing.", "UPDATE");
                    CommandIO.LastCommandSuccess = false;
                    return;
                }
                UpdateManager.SetChannel(next);
                WriteMessage.WriteOK("Update channel set to: " + ch, "UPDATE");
                CommandIO.LastCommandSuccess = true;
                return;
            }

            if (subcmd == "auto")
            {
                // Runs the same background check the desktop starts by itself, and waits for it.
                UpdateManager.MaybeStartOnlineCheck(true);
                long freq = System.Diagnostics.Stopwatch.Frequency > 0 ? System.Diagnostics.Stopwatch.Frequency : 1000000;
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                while (UpdateManager.IsOnlineCheckRunning &&
                       System.Diagnostics.Stopwatch.GetTimestamp() - start < 300 * freq)
                    System.Threading.Thread.Sleep(200);
                CommandIO.WriteLine("Automatic online check: " + UpdateManager.LastOnlineCheckResult);
                UpdatePackageInfo found = UpdateManager.AvailablePackage;
                if (UpdateManager.Status == UpdateStatus.Available && found != null)
                {
                    CommandIO.WriteLine("Update available: " + found.Version + " (build " + found.BuildNumber + ") from " +
                                        (found.IsRemotePendingDownload ? found.RemoteBaseUrl : "USB"));
                    CommandIO.LastCommandSuccess = true;
                }
                else
                {
                    CommandIO.WriteLine("No update offered (status " + UpdateManager.Status + ").");
                    CommandIO.LastCommandSuccess = false;
                }
                return;
            }

            if (subcmd == "set-url")
            {
                if (!RequireRootPrivilege(subcmd, "Root permissions are required to change OTA server URL."))
                    return;
                if (args.Length < 3)
                {
                    CommandIO.WriteLine("Current OTA URL: " + UpdateManager.CloudServerUrl);
                    CommandIO.WriteLine("Usage: zupdate set-url <https://...>");
                    CommandIO.LastCommandSuccess = false;
                    return;
                }
                if (!UpdateManager.SetOtaServerUrl(args[2], out string urlErr))
                {
                    WriteMessage.WriteError("Invalid OTA URL: " + urlErr, "UPDATE");
                    CommandIO.LastCommandSuccess = false;
                    return;
                }
                WriteMessage.WriteOK("OTA server URL updated: " + UpdateManager.CloudServerUrl, "UPDATE");
                CommandIO.LastCommandSuccess = true;
                return;
            }

            if (subcmd == "ota-download" || subcmd == "download")
            {
                if (!RequireRootPrivilege(subcmd, "Root permissions are required to download OTA updates."))
                    return;
                UpdatePackageInfo dlPkg = UpdateManager.AvailablePackage;
                CommandIO.WriteLine("Downloading verified OTA update from " +
                    (dlPkg != null && dlPkg.IsRemotePendingDownload && !string.IsNullOrEmpty(dlPkg.RemoteBaseUrl)
                        ? dlPkg.RemoteBaseUrl : UpdateManager.OtaSourceDescription) + "...");
                if (!UpdateManager.DownloadOnlinePackage(UpdateManager.AvailablePackage, (pct, status) =>
                {
                    CommandIO.WriteLine(string.Format("  [{0,3}%] {1}", pct, status));
                }, out string dlError))
                {
                    WriteMessage.WriteError("OTA download failed: " + dlError, "UPDATE");
                    CommandIO.LastCommandSuccess = false;
                    return;
                }
                WriteMessage.WriteOK("OTA package downloaded and verified in /var/updates/incoming/. Run 'zupdate install'.", "UPDATE");
                CommandIO.LastCommandSuccess = true;
                return;
            }

            if (subcmd == "stage" || subcmd == "confirm" || subcmd == "clean")
            {
                if (!RequireRootPrivilege(subcmd, "Root permissions are required for update operations."))
                    return;

                PrintHelp();
                CommandIO.LastCommandSuccess = false;
                return;
            }

            PrintHelp();
            CommandIO.LastCommandSuccess = false;
        }

        private static bool HasRootPrivilege() => SecurityContext.IsAuthenticated && SecurityContext.CurrentUid == 0;

        private static bool RequireRootPrivilege(string subcmd, string deniedMessage)
        {
            if (HasRootPrivilege())
                return true;

            WriteMessage.WriteError(deniedMessage, "UPDATE");
            SecurityLogger.LogEvent("WARN", $"Unauthorized zupdate '{subcmd}' attempt by {SecurityContext.CurrentUser ?? "?"} (uid={SecurityContext.CurrentUid}, auth={SecurityContext.IsAuthenticated})");
            CommandIO.LastCommandSuccess = false;
            return false;
        }

        private void PrintStatusOverview()
        {
            CommandIO.WriteLine("=== ZonderqOS System Updater & Boot Diagnostics ===");
            CommandIO.WriteLine("  Running kernel:        " + KernelBuildInfo.KernelVersion + " (Build " + KernelBuildInfo.KernelBuild + ")");
            CommandIO.WriteLine("  Architecture:          " + KernelBuildInfo.Architecture + " (" + KernelBuildInfo.CosmosVersion + ")");
            CommandIO.WriteLine("  Release:               " + KernelBuildInfo.DisplayVersion);
            CommandIO.WriteLine("  Build date:            " + KernelBuildInfo.CompileTimestamp);
            CommandIO.WriteLine("  Source commit:         " + KernelBuildInfo.GitCommit);
            string releaseKeyId = ReleaseSignatureVerifier.GetProductionKeyId();
            CommandIO.WriteLine("  Release key:           " + (releaseKeyId ?? "NOT PROVISIONED (all update packages are refused)"));
            CommandIO.WriteLine("  Active slot:           Slot " + BootSlotManager.ActiveSlot + " (" + KernelBuildInfo.RunningSlotPath + ")");
            string bootedPath = BootSlotManager.BootedKernelPath;
            CommandIO.WriteLine("  Booted kernel file:    " + (string.IsNullOrEmpty(bootedPath) ? "unknown" : bootedPath) +
                (string.IsNullOrEmpty(BootSlotManager.BootedSlot) ? " (not an A/B slot)" : " (slot " + BootSlotManager.BootedSlot + ")"));
            CommandIO.WriteLine("  Current slot status:   " + (KernelBuildInfo.IsHealthyAndConfirmed ? "CONFIRMED (HEALTHY)" : "PENDING CONFIRMATION"));
            CommandIO.WriteLine("  Version in /etc:       " + UpdateManager.CurrentVersion + " (Build " + UpdateManager.CurrentBuild + ")");

            // Detection of mismatch between booted kernel and disk version
            if (!string.Equals(KernelBuildInfo.KernelVersion, UpdateManager.CurrentVersion, StringComparison.OrdinalIgnoreCase))
            {
                CommandIO.WriteLine("");
                WriteMessage.WriteInfo("[WARNING] VERSION MISMATCH: Running kernel (" + KernelBuildInfo.KernelVersion +
                    ") differs from the version on disk (" + UpdateManager.CurrentVersion + ").", "UPDATE");
                CommandIO.WriteLine("  Restart ('reboot') is required to boot the updated slot.");
            }

            if (!string.IsNullOrEmpty(BootSlotManager.PendingSlot))
            {
                WriteMessage.WriteInfo("[WARNING] Pending boot slot: Slot " + BootSlotManager.PendingSlot +
                    " (Boot attempts: " + BootSlotManager.BootAttempts + "/" + BootSlotManager.MaxBootAttempts + ")", "BOOT");
            }

            CommandIO.WriteLine("");
            CommandIO.WriteLine("  Last check:            " + UpdateManager.LastCheckTime);
            CommandIO.WriteLine("  Update source:         " + UpdateManager.SourceMode.ToString().ToUpperInvariant());
            CommandIO.WriteLine("  OTA HTTPS URL:         " + UpdateManager.OtaSourceDescription);
            CommandIO.WriteLine("  Network status:        " + (OtaUpdateClient.IsNetworkReady() ? "ONLINE" : "OFFLINE"));
            CommandIO.WriteLine("  Restart required:      " + (UpdateManager.IsRebootRequired ? "YES (new kernel pending in slot " + BootSlotManager.ActiveSlot + ")" : "No"));
            CommandIO.WriteLine("  Restore point:         " + (UpdateManager.HasRollbackSnapshot() ? "Available (A/B snapshot)" : "None"));
            CommandIO.WriteLine("");
            PrintHelp();
        }

        private void PrintSlotsDiagnostics()
        {
            CommandIO.WriteLine("=== A/B Boot Slot Diagnostics (Limine) ===");
            CommandIO.WriteLine("  Active slot:    Slot " + BootSlotManager.ActiveSlot);
            CommandIO.WriteLine("  Fallback slot:  Slot " + BootSlotManager.FallbackSlot);
            CommandIO.WriteLine("  Pending slot:   " + (string.IsNullOrEmpty(BootSlotManager.PendingSlot) ? "None (stable)" : "Slot " + BootSlotManager.PendingSlot));
            CommandIO.WriteLine("  Attempt count:  " + BootSlotManager.BootAttempts + " / " + BootSlotManager.MaxBootAttempts);
            CommandIO.WriteLine("");
            CommandIO.WriteLine("SLOT A:");
            CommandIO.WriteLine("  Path:           " + BootSlotManager.SlotAPath);
            CommandIO.WriteLine("  File present:   " + (File.Exists(BootSlotManager.SlotAPath) ? "YES" : "MISSING"));
            CommandIO.WriteLine("  Health status:  " + BootSlotManager.SlotAStatus);
            CommandIO.WriteLine("  Kernel version: " + BootSlotManager.SlotAVersion + " (Build " + BootSlotManager.SlotABuild + ")");
            CommandIO.WriteLine("");
            CommandIO.WriteLine("SLOT B:");
            CommandIO.WriteLine("  Path:           " + BootSlotManager.SlotBPath);
            CommandIO.WriteLine("  File present:   " + (File.Exists(BootSlotManager.SlotBPath) ? "YES" : "MISSING"));
            CommandIO.WriteLine("  Health status:  " + BootSlotManager.SlotBStatus);
            CommandIO.WriteLine("  Kernel version: " + (string.IsNullOrEmpty(BootSlotManager.SlotBVersion) ? "Empty" : BootSlotManager.SlotBVersion + " (Build " + BootSlotManager.SlotBBuild + ")"));
            CommandIO.WriteLine("");
            CommandIO.WriteLine("Limine configuration:");
            CommandIO.WriteLine("  File in /boot:  " + (File.Exists(BootSlotManager.LimineBootConfig) ? "SYNCHRONIZED" : "None"));
            CommandIO.WriteLine("  File in /:     " + (File.Exists(BootSlotManager.LimineRootConfig) ? "SYNCHRONIZED" : "None"));
        }

        private void PrintHelp()
        {
            CommandIO.WriteLine("Available zupdate commands:");
            CommandIO.WriteLine("  zupdate status                 - Show kernel, active slot and version");
            CommandIO.WriteLine("  zupdate slots                  - Diagnose A/B boot slots");
            CommandIO.WriteLine("  zupdate check [--force]        - Check USB / HTTPS OTA update packages");
            CommandIO.WriteLine("  zupdate ota-download           - Download & verify signed HTTPS OTA package");
            CommandIO.WriteLine("  zupdate source <usb|auto|cloud>- Set update source mode (root)");
            CommandIO.WriteLine("  zupdate channel <name>         - stable|lts|beta|testing; beta/testing get pre-releases (root)");
            CommandIO.WriteLine("  zupdate auto                   - Run the automatic online check now and wait for it");
            CommandIO.WriteLine("  zupdate set-url <https://...>  - Set HTTPS OTA release base URL (root)");
            CommandIO.WriteLine("  zupdate verify                 - Verify SHA-256 and package signature");
            CommandIO.WriteLine("  zupdate install                - Install to inactive slot safely");
            CommandIO.WriteLine("  zupdate iso [url|path|--github]- Download/extract kernel from .iso and install to A/B slot");
            CommandIO.WriteLine("  zupdate rollback               - Roll back to the previous slot");
            CommandIO.WriteLine("  zupdate history                - Show installed update history");
            CommandIO.WriteLine("  zupdate drives                 - Inspect partitions and update directories");
        }
    }
}
