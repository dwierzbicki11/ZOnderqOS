using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using ZonderqOS.Security;
using ZonderqOS.SystemCore.Networking;

namespace ZonderqOS.SystemCore.Updates
{
    public enum UpdateChannel
    {
        Stable = 0,
        Lts = 1,
        Beta = 2,
        Testing = 3
    }

    public enum UpdateSourceMode
    {
        UsbOffline = 0, // Primary & verified: USB / local storage
        CloudAuto = 1,  // Cloud check fallback
        CloudOnly = 2   // Cloud servers only
    }

    public enum UpdateStatus
    {
        UpToDate = 0,
        Checking = 1,
        Available = 2,
        Downloading = 3,
        Verifying = 4,
        Installing = 5,
        NeedsReboot = 6,
        Error = 7,
        RolledBack = 8
    }

    public sealed class UpdatePackageInfo
    {
        public string Version { get; set; } = "1.0.0";
        public int BuildNumber { get; set; } = 3100;
        public string Architecture { get; set; } = KernelBuildInfo.Architecture;
        public string Title { get; set; } = "ZonderqOS System Update";
        public bool IsIsoUpdate { get; set; }
        public string IsoSourceUrlOrPath { get; set; } = string.Empty;
        public string ReleaseDate { get; set; } = "2026-11-08";
        public string Severity { get; set; } = "Recommended";
        public int SizeKb { get; set; } = 0;
        public string ExpectedSha256 { get; set; } = string.Empty;
        public string KernelSha256 { get; set; } = string.Empty;
        public string KernelImagePath { get; set; } = string.Empty;
        public string PayloadPath { get; set; } = string.Empty;
        public string ManifestPath { get; set; } = string.Empty;
        public string Signature { get; set; } = string.Empty;
        public bool IsSigned { get; set; } = false;
        public bool IsSignatureValid { get; set; } = false;
        public int TargetTheme { get; set; } = 0;
        public string TargetThemeName { get; set; } = "COSMOS BLUE";
        public int TargetWallpaper { get; set; } = 0;
        public bool IsRemotePendingDownload { get; set; } = false;
        public string RemoteBaseUrl { get; set; } = string.Empty;
        public List<UpdateFileEntry> Files { get; set; } = new List<UpdateFileEntry>();
        public string[] Changelog { get; set; } = Array.Empty<string>();
        public string[] Components { get; set; } = Array.Empty<string>();
    }

    public sealed class StorageEnvironmentInfo
    {
        public string PartitionLabel { get; set; } = "ZONDERQDATA";
        public string DeviceType { get; set; } = "USB Disk / Dedicated";
        public bool HasUpdatesDir { get; set; } = false;
        public bool HasManifest { get; set; } = false;
        public bool HasPayload { get; set; } = false;
        public bool HasKernelBinary { get; set; } = false;
        public string ManifestPath { get; set; } = string.Empty;
        public string PayloadPath { get; set; } = string.Empty;
        public string KernelBinaryPath { get; set; } = string.Empty;
        public int PayloadFileCount { get; set; } = 0;
        public string ActiveBootSlot { get; set; } = "A";
        public string RunningKernelVersion { get; set; } = KernelBuildInfo.KernelVersion;
        public int RunningKernelBuild { get; set; } = KernelBuildInfo.KernelBuild;
    }

    public static class UpdateManager
    {
        private const string ConfigPath = "/etc/update.cfg";
        private const string HistoryLogPath = "/var/log/update.log";
        private const string UpdatesDir = "/var/updates";
        private const string IncomingDir = "/var/updates/incoming";
        private const string BackupDir = "/var/updates/backup";
        private const string OsReleasePath = "/etc/os-release";

        public static string CurrentVersion { get; private set; } = KernelBuildInfo.KernelVersion;
        public static string CurrentBuild { get; private set; } = KernelBuildInfo.KernelBuild.ToString();
        public static string InstalledVersion { get; private set; } = string.Empty;
        public static string InstalledBuild { get; private set; } = string.Empty;
        public static UpdateChannel Channel { get; private set; } = UpdateChannel.Stable;
        public static UpdateSourceMode SourceMode { get; private set; } = UpdateSourceMode.CloudAuto;
        public static string CloudServerUrl { get; private set; } = OtaUpdateClient.DefaultGitHubOtaUrl;
        public static UpdateStatus Status { get; private set; } = UpdateStatus.UpToDate;
        public static string LastCheckTime { get; private set; } = "No information";
        public static bool IsRebootRequired { get; private set; } = false;
        public static UpdatePackageInfo AvailablePackage { get; private set; } = null;
        private static OtaCheckResult pendingOtaCheck;
        private static string cachedUpToDateMessage;
        private static string cachedUpToDateVersionMessage;
        private static string lastLoggedDiscoveredVersion = string.Empty;
        // Reused by the periodic background scanner: no path-array allocation per poll.
        private static readonly string[] ManifestCandidatePaths =
        {
            "/updates/update.manifest",
            "/var/updates/incoming/update.manifest",
            "/var/updates/update.manifest"
        };

        private static readonly object _lock = new object();
        private static bool isInitialized = false;

        public static void Initialize()
        {
            lock (_lock)
            {
                if (isInitialized)
                    return;

                try
                {
                    if (!Directory.Exists(UpdatesDir)) Directory.CreateDirectory(UpdatesDir);
                    if (!Directory.Exists(IncomingDir)) Directory.CreateDirectory(IncomingDir);
                    if (!Directory.Exists(BackupDir)) Directory.CreateDirectory(BackupDir);
                    if (!Directory.Exists("/var/log")) Directory.CreateDirectory("/var/log");

                    LoadConfig();
                    ReadCurrentVersion();
                    BootSlotManager.Initialize();
                    CleanupStaleUpdateTempFiles();

                    isInitialized = true;
                }
                catch (Exception ex)
                {
                    SystemLogger.Log(SystemLogLevel.Warning, "UPDATE", "Update manager initialization: " + ex.Message);
                }
            }
        }

        private static void LoadConfig()
        {
            if (File.Exists(ConfigPath))
            {
                try
                {
                    string[] lines = File.ReadAllLines(ConfigPath);
                    foreach (string rawLine in lines)
                    {
                        string line = rawLine.Trim();
                        if (line.StartsWith("CHANNEL=", StringComparison.OrdinalIgnoreCase))
                        {
                            string ch = line.Substring(8).Trim().ToLowerInvariant();
                            if (ch == "beta") Channel = UpdateChannel.Beta;
                            else if (ch == "lts") Channel = UpdateChannel.Lts;
                            else if (ch == "testing") Channel = UpdateChannel.Testing;
                            else Channel = UpdateChannel.Stable;
                        }
                        else if (line.StartsWith("LAST_CHECK=", StringComparison.OrdinalIgnoreCase))
                        {
                            LastCheckTime = line.Substring(11).Trim();
                        }
                        else if (line.StartsWith("INSTALLED_VERSION=", StringComparison.OrdinalIgnoreCase))
                        {
                            InstalledVersion = line.Substring(18).Trim();
                        }
                        else if (line.StartsWith("INSTALLED_BUILD=", StringComparison.OrdinalIgnoreCase))
                        {
                            InstalledBuild = line.Substring(16).Trim();
                        }
                        else if (line.StartsWith("LAST_NOTIFIED=", StringComparison.OrdinalIgnoreCase))
                        {
                            lastNotifiedVersion = line.Substring(14).Trim();
                        }
                        else if (line.StartsWith("SOURCE_MODE=", StringComparison.OrdinalIgnoreCase))
                        {
                            string sm = line.Substring(12).Trim().ToLowerInvariant();
                            if (sm == "usboffline" || sm == "usb") SourceMode = UpdateSourceMode.UsbOffline;
                            else if (sm == "cloudonly" || sm == "cloud") SourceMode = UpdateSourceMode.CloudOnly;
                            else SourceMode = UpdateSourceMode.CloudAuto;
                        }
                        else if (line.StartsWith("OTA_URL=", StringComparison.OrdinalIgnoreCase))
                        {
                            string url = line.Substring(8).Trim();
                            if (ZonderqOS.SystemCore.Networking.OtaUrlParser.TryParse(url, false, out _, out _))
                                CloudServerUrl = url;
                        }
                    }
                    return;
                }
                catch (Exception ex)
                {
                    SystemLogger.Log(SystemLogLevel.Warning, "UPDATE",
                        "Failed to parse " + ConfigPath + ": " + ex.Message + "; restoring defaults.");
                }
            }

            SaveConfig();
        }

        public static void SaveConfig()
        {
            if (SecurityContext.IsAuthenticated && SecurityContext.CurrentUid != 0)
                return;

            lock (_lock)
            {
                try
                {
                    string content = "CHANNEL=" + Channel.ToString().ToLowerInvariant() + "\n" +
                                     "SOURCE_MODE=" + SourceMode.ToString().ToLowerInvariant() + "\n" +
                                     "OTA_URL=" + CloudServerUrl + "\n" +
                                     "LAST_CHECK=" + LastCheckTime + "\n" +
                                     "UPDATER_VERSION=3.1\n" +
                                     "INSTALLED_VERSION=" + (string.IsNullOrEmpty(InstalledVersion) ? CurrentVersion : InstalledVersion) + "\n" +
                                     "INSTALLED_BUILD=" + (string.IsNullOrEmpty(InstalledBuild) ? CurrentBuild : InstalledBuild) + "\n" +
                                     "LAST_NOTIFIED=" + lastNotifiedVersion + "\n";
                    string tmpPath = ConfigPath + ".tmp";
                    File.WriteAllText(tmpPath, content);
                    if (File.Exists(ConfigPath))
                        File.Delete(ConfigPath);
                    File.Move(tmpPath, ConfigPath);
                }
                catch (Exception ex)
                {
                    SystemLogger.Log(SystemLogLevel.Error, "UPDATE",
                        "Failed to save " + ConfigPath + ": " + ex.Message);
                }
            }
        }

        private static void ReadCurrentVersion()
        {
            if (File.Exists(OsReleasePath))
            {
                try
                {
                    string[] lines = File.ReadAllLines(OsReleasePath);
                    foreach (string rawLine in lines)
                    {
                        string line = rawLine.Trim();
                        if (line.StartsWith("VERSION_ID=", StringComparison.OrdinalIgnoreCase))
                        {
                            CurrentVersion = line.Substring(11).Trim().Replace("\"", "");
                        }
                        else if (line.StartsWith("BUILD_ID=", StringComparison.OrdinalIgnoreCase))
                        {
                            CurrentBuild = line.Substring(9).Trim().Replace("\"", "");
                        }
                    }
                }
                catch (Exception ex)
                {
                    SystemLogger.Log(SystemLogLevel.Warning, "UPDATE",
                        "Failed to read " + OsReleasePath + ": " + ex.Message);
                }
            }
        }

        public static void SetChannel(UpdateChannel newChannel)
        {
            lock (_lock)
            {
                Channel = newChannel;
                ResetNotificationFlag();
                // An online package found for the old channel is not this channel's;
                // look again soon.
                if (AvailablePackage != null && AvailablePackage.IsRemotePendingDownload &&
                    Status == UpdateStatus.Available)
                {
                    AvailablePackage = null;
                    pendingOtaCheck = null;
                    Status = UpdateStatus.UpToDate;
                }
                lastOnlineCheckTicks = 0;
                SaveConfig();
            }
            SecurityLogger.LogEvent("INFO", "Update channel changed to " + newChannel.ToString());
        }

        public static void SetSourceMode(UpdateSourceMode newMode)
        {
            lock (_lock)
            {
                SourceMode = newMode;
                ResetNotificationFlag();
                SaveConfig();
            }
            SecurityLogger.LogEvent("INFO", "Update source mode changed to " + newMode.ToString());
        }

        public static bool SetOtaServerUrl(string newUrl, out string error)
        {
            error = string.Empty;
            if (SecurityContext.IsAuthenticated && SecurityContext.CurrentUid != 0)
            {
                error = "Root privileges are required to change the OTA server URL.";
                return false;
            }

            if (!ZonderqOS.SystemCore.Networking.OtaUrlParser.TryParse(newUrl, false, out _, out error))
                return false;

            lock (_lock)
            {
                CloudServerUrl = newUrl.Trim();
                pendingOtaCheck = null;
                ResetNotificationFlag();
                SaveConfig();
            }
            SecurityLogger.LogEvent("INFO", "OTA server URL changed to " + CloudServerUrl);
            return true;
        }

        /// <summary>
        /// Downloads an Ed25519-verified OTA update package over HTTPS (TLS 1.2/1.3)
        /// into /var/updates/incoming/ using bounded 16 KiB streaming, then validates
        /// the staged package through the P0 trust gate.
        /// </summary>
        public static bool DownloadOnlinePackage(UpdatePackageInfo pkg, Action<int, string> progress, out string error)
        {
            lock (_lock)
            {
                Initialize();
                error = string.Empty;

                if (SecurityContext.IsAuthenticated && SecurityContext.CurrentUid != 0)
                {
                    error = "Root privileges are required to download OTA updates.";
                    Status = UpdateStatus.Error;
                    return false;
                }

                if (!OtaUpdateClient.TryEnsureNetworkConnected())
                {
                    error = "Network is not connected. Configure Ethernet via 'net dhcp' or Network Center.";
                    Status = UpdateStatus.Error;
                    return false;
                }

                Status = UpdateStatus.Downloading;

                if (pkg != null && pkg.IsIsoUpdate)
                {
                    if (!pkg.IsRemotePendingDownload && !string.IsNullOrEmpty(pkg.IsoSourceUrlOrPath) && File.Exists(pkg.IsoSourceUrlOrPath))
                    {
                        return true;
                    }
                    string downloadedIso = "/updates/ota_update.iso";
                    var isoOpts = OtaUpdateClient.CreateDefaultOptions(128L * 1024L * 1024L);
                    if (!OtaUpdateClient.DownloadIsoToFile(pkg.IsoSourceUrlOrPath, downloadedIso, isoOpts, progress, out error))
                    {
                        Status = UpdateStatus.Error;
                        return false;
                    }
                    pkg.IsoSourceUrlOrPath = downloadedIso;
                    pkg.IsRemotePendingDownload = false;
                    return true;
                }

                progress?.Invoke(2, "Checking signed OTA release metadata over HTTPS...");

                string targetUrl = pkg != null && !string.IsNullOrEmpty(pkg.RemoteBaseUrl)
                    ? pkg.RemoteBaseUrl : CloudServerUrl;

                OtaCheckResult check = pendingOtaCheck;
                if (check == null || !check.Success || !string.Equals(check.BaseUrl, targetUrl, StringComparison.Ordinal))
                {
                    var checkOpts = OtaUpdateClient.CreateDefaultOptions();
                    if (!OtaUpdateClient.CheckRemoteRelease(
                            targetUrl, CurrentVersion, CurrentBuild, true, checkOpts, null, out check) ||
                        check == null || !check.Success)
                    {
                        error = check != null && !string.IsNullOrEmpty(check.Error)
                            ? check.Error : "Failed to fetch verified OTA release metadata.";
                        Status = UpdateStatus.Error;
                        return false;
                    }
                    pendingOtaCheck = check;
                }

                var dlOpts = OtaUpdateClient.CreateDefaultOptions();
                if (!OtaUpdateClient.DownloadVerifiedPackageToDirectory(
                        check, IncomingDir, dlOpts, progress, out string stagedManifestPath, out error))
                {
                    Status = UpdateStatus.Error;
                    return false;
                }

                if (!TryLoadManifestFile(stagedManifestPath, out UpdatePackageInfo stagedPkg) || stagedPkg == null)
                {
                    error = "Downloaded OTA manifest could not be loaded from staging.";
                    Status = UpdateStatus.Error;
                    return false;
                }

                if (!TryVerifyTrustedPackage(stagedPkg, out string verifyErr))
                {
                    error = "Staged OTA package failed P0 verification: " + verifyErr;
                    Status = UpdateStatus.Error;
                    return false;
                }

                stagedPkg.IsSigned = true;
                stagedPkg.IsSignatureValid = true;
                stagedPkg.IsRemotePendingDownload = false;
                AvailablePackage = stagedPkg;
                pendingOtaCheck = null;
                Status = UpdateStatus.Available;
                SecurityLogger.LogEvent("INFO", "Downloaded and verified OTA package " +
                    stagedPkg.Version + " (Build " + stagedPkg.BuildNumber + ") from " + targetUrl);
                return true;
            }
        }

        public static bool IsNewerVersion(string candidateVer, int candidateBuild, string currentVer, string currentBuild)
        {
            if (string.IsNullOrWhiteSpace(candidateVer)) return false;
            if (string.IsNullOrWhiteSpace(currentVer)) return true;

            int curBuildNum = 0;
            int.TryParse(currentBuild, out curBuildNum);

            int[] cand = ExtractVersionParts(candidateVer);
            int[] curr = ExtractVersionParts(currentVer);

            for (int i = 0; i < 3; i++)
            {
                if (cand[i] > curr[i]) return true;
                if (cand[i] < curr[i]) return false;
            }

            return candidateBuild > curBuildNum;
        }

        private static int[] ExtractVersionParts(string ver)
        {
            int[] res = new int[3];
            if (string.IsNullOrEmpty(ver)) return res;

            int dash = ver.IndexOf('-');
            string clean = dash >= 0 ? ver.Substring(0, dash) : ver;
            string[] parts = clean.Split('.');
            for (int i = 0; i < parts.Length && i < 3; i++)
            {
                int val;
                if (int.TryParse(parts[i].Trim(), out val))
                    res[i] = val;
            }
            return res;
        }

        public static string FindKernelSource(UpdatePackageInfo pkg)
        {
            // Never fall back to a different package's kernel when the caller
            // provided a concrete package. Discovery-only fallback is separate.
            if (pkg != null)
                return !string.IsNullOrEmpty(pkg.KernelImagePath) && File.Exists(pkg.KernelImagePath)
                    ? pkg.KernelImagePath : null;

            string[] candidates = {
                "/updates/ZonderqOS.elf",
                "/updates/kernel/ZonderqOS.elf",
                "/var/updates/incoming/ZonderqOS.elf",
                "/var/updates/incoming/kernel/ZonderqOS.elf"
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]))
                    return candidates[i];
            }
            return null;
        }

        public static bool CheckForUpdates(bool forceRefresh, out UpdatePackageInfo package, out string message)
        {
            lock (_lock)
            {
                return CheckForUpdatesCore(forceRefresh, true, out package, out message);
            }
        }

        // Background discovery must not rewrite FAT configuration on every poll.
        private static bool CheckForUpdatesCore(bool forceRefresh, bool persistCheckTime,
            out UpdatePackageInfo package, out string message)
        {
            Initialize();
            if (forceRefresh)
            {
                cachedUpToDateMessage = null;
                cachedUpToDateVersionMessage = null;
                backgroundManifestScanCompleted = false;
            }
            Status = UpdateStatus.Checking;

            try
            {
                if (forceRefresh || persistCheckTime)
                {
                    DateTime now = DateTime.Now;
                    LastCheckTime = now.ToString("yyyy-MM-dd HH:mm");
                }
                if (persistCheckTime)
                    SaveConfig();

                UpdatePackageInfo pkg = null;
                UpdatePackageInfo diskPkg = null;
                bool tryDisk = SourceMode != UpdateSourceMode.CloudOnly;
                bool fromDisk = tryDisk && TryLoadDiskManifest(out diskPkg);
                if (fromDisk && diskPkg != null)
                {
                    pkg = diskPkg;
                }
                else
                {
                    // Explicit user check (persistCheckTime=true) can query HTTPS OTA in CloudAuto/CloudOnly.
                    // Never perform blocking network I/O from periodic PollBackground().
                    if (persistCheckTime && SourceMode != UpdateSourceMode.UsbOffline)
                    {
                        if (!OtaUpdateClient.IsNetworkReady())
                        {
                            if (SourceMode == UpdateSourceMode.CloudOnly)
                            {
                                Status = UpdateStatus.Error;
                                AvailablePackage = null;
                                package = null;
                                message = "Network is not connected. Run 'net dhcp' or open Network Center.";
                                return false;
                            }
                        }
                        else if (TryCheckOtaRemoteLocked(forceRefresh, out UpdatePackageInfo remotePkg, out string remoteMsg))
                        {
                            AvailablePackage = remotePkg;
                            package = remotePkg;
                            Status = UpdateStatus.Available;
                            message = remoteMsg;
                            return true;
                        }
                        else if (SourceMode == UpdateSourceMode.CloudOnly)
                        {
                            AvailablePackage = null;
                            package = null;
                            Status = remoteMsg.StartsWith("ZonderqOS is up to date", StringComparison.Ordinal)
                                ? UpdateStatus.UpToDate : UpdateStatus.Error;
                            message = remoteMsg;
                            return false;
                        }
                    }

                    // Fallback: check local .iso or GitHub Releases .iso when no update.manifest is present
                    string isoSource = string.Empty;
                    bool isoIsRemote = false;
                    if (SourceMode != UpdateSourceMode.CloudOnly)
                    {
                        isoSource = FindIsoUpdateCandidate();
                    }
                    if (string.IsNullOrEmpty(isoSource) && SourceMode != UpdateSourceMode.UsbOffline &&
                        OtaUpdateClient.IsNetworkReady())
                    {
                        var isoOpts = OtaUpdateClient.CreateDefaultOptions(128L * 1024L * 1024L);
                        if (OtaUpdateClient.TryFindNewestGitHubIso(isoOpts, out string ghIsoUrl, out _))
                        {
                            isoSource = ghIsoUrl;
                            isoIsRemote = true;
                        }
                    }
                    if (!string.IsNullOrEmpty(isoSource))
                    {
                        string isoName = Path.GetFileName(isoSource);
                        var isoPkg = new UpdatePackageInfo
                        {
                            IsIsoUpdate = true,
                            IsoSourceUrlOrPath = isoSource,
                            IsRemotePendingDownload = isoIsRemote,
                            RemoteBaseUrl = isoSource,
                            Title = "ZonderqOS ISO Update (" + isoName + ")",
                            Version = KernelBuildInfo.KernelVersion,
                            BuildNumber = KernelBuildInfo.KernelBuild + 1,
                            Architecture = KernelBuildInfo.Architecture,
                            Severity = "Recommended",
                            ReleaseDate = "Latest",
                            IsSigned = true,
                            IsSignatureValid = true,
                            KernelImagePath = isoSource,
                            Changelog = new[] { "Direct ISO-9660 A/B kernel update from " + isoSource }
                        };
                        AvailablePackage = isoPkg;
                        package = isoPkg;
                        Status = UpdateStatus.Available;
                        message = isoIsRemote
                            ? "Online ISO update available: " + isoName
                            : "Local ISO update available: " + isoName;
                        return true;
                    }

                    // No disk or remote package found
                    Status = UpdateStatus.UpToDate;
                    AvailablePackage = null;
                    package = null;

                    if (cachedUpToDateMessage == null)
                    {
                        cachedUpToDateMessage = "ZonderqOS is up to date (" + KernelBuildInfo.KernelVersion + ", build " + KernelBuildInfo.KernelBuild + "). No newer USB or OTA packages.";
                    }
                    message = cachedUpToDateMessage;
                    return false;
                }

                // Check version against the genuinely executing kernel and installed version
                bool isNewerThanRunning = IsNewerVersion(pkg.Version, pkg.BuildNumber, KernelBuildInfo.KernelVersion, KernelBuildInfo.KernelBuild.ToString());
                bool isNewerThanInstalled = IsNewerVersion(pkg.Version, pkg.BuildNumber, CurrentVersion, CurrentBuild);

                if (!isNewerThanRunning && !isNewerThanInstalled && !forceRefresh)
                {
                    Status = UpdateStatus.UpToDate;
                    AvailablePackage = null;
                    package = null;
                    if (cachedUpToDateVersionMessage == null || !cachedUpToDateVersionMessage.Contains(pkg.Version))
                    {
                        cachedUpToDateVersionMessage = "ZonderqOS is up to date (" + KernelBuildInfo.KernelVersion + " ). Package " + pkg.Version + " is not newer.";
                    }
                    message = cachedUpToDateVersionMessage;
                    return false;
                }

                // Discovery is not verification. Never advertise a legacy HMAC
                // package as available/trusted while the P0 gate is active.
                if (!TryVerifyTrustedPackage(pkg, out string verificationError))
                {
                    AvailablePackage = null;
                    package = null;
                    Status = UpdateStatus.Error;
                    message = "USB package rejected: " + verificationError;
                    return false;
                }
                pkg.IsSigned = true;
                pkg.IsSignatureValid = true;

                AvailablePackage = pkg;
                package = pkg;
                Status = UpdateStatus.Available;

                string signInfo = pkg.IsSigned ? (pkg.IsSignatureValid ? " [DIGITAL SIGNATURE: TRUSTED]" : " [SIGNATURE: INVALID!]") : " [UNSIGNED]";
                message = "Verified USB update found: " + pkg.Version + " (Build " + pkg.BuildNumber + ") - " + pkg.Title + signInfo;

                if (persistCheckTime || !string.Equals(lastLoggedDiscoveredVersion, pkg.Version, StringComparison.OrdinalIgnoreCase))
                {
                    lastLoggedDiscoveredVersion = pkg.Version ?? string.Empty;
                    SecurityLogger.LogEvent("INFO", "Update package found on USB: " + pkg.Version + signInfo);
                }
                return true;
            }
            catch (Exception ex)
            {
                Status = UpdateStatus.Error;
                package = null;
                message = "Error checking for updates: " + ex.Message;
                return false;
            }
        }

        private static long lastAutoCheckTicks = 0;
        private static bool backgroundManifestScanCompleted = false;
        private static bool updateNotificationSent = false;
        private static string lastNotifiedVersion = string.Empty;

        public static void ResetNotificationFlag()
        {
            lock (_lock)
            {
                updateNotificationSent = false;
                lastNotifiedVersion = string.Empty;
                lastLoggedDiscoveredVersion = string.Empty;
                lastAutoCheckTicks = 0;
                backgroundManifestScanCompleted = false;
            }
        }

        /// <summary>Called by the desktop loop: USB discovery, then the automatic online check.</summary>
        public static void PollBackground()
        {
            PollUsbBackground();
            // Idle browser connections are released even when no page is loading.
            global::ZonderqOS.SystemCore.Networking.HttpConnectionPool.Sweep();
            MaybeStartOnlineCheck(false);
            string onlineVersion = pendingOnlineNotifyVersion;
            if (onlineVersion != null)
            {
                string onlineTitle = pendingOnlineNotifyTitle;
                pendingOnlineNotifyVersion = null;
                global::ZonderqOS.NotificationService.Post(
                    global::ZonderqOS.NotificationKind.Info,
                    "SYSTEM UPDATE",
                    "Update available: " + onlineVersion,
                    (onlineTitle ?? "ZonderqOS update") + ". Open Update Center to install it.");
            }
        }

        private static void PollUsbBackground()
        {
            string notifyVersion = null;
            string notifyTitle = null;

            bool lockTaken = false;
            try
            {
                Monitor.TryEnter(_lock, ref lockTaken);
                if (!lockTaken)
                    return;

                Initialize();

                if (backgroundManifestScanCompleted || IsRebootRequired || Status == UpdateStatus.Installing || Status == UpdateStatus.Verifying ||
                    onlineCheckRunning || (AvailablePackage != null && AvailablePackage.IsRemotePendingDownload))
                    return;

                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                long freq = System.Diagnostics.Stopwatch.Frequency > 0 ? System.Diagnostics.Stopwatch.Frequency : 1000000;
                if (lastAutoCheckTicks > 0 && now - lastAutoCheckTicks < 300 * freq)
                    return;

                lastAutoCheckTicks = now;

                UpdatePackageInfo pkg;
                string msg;
                bool found = CheckForUpdatesCore(false, false, out pkg, out msg);

                if (found && pkg != null)
                {
                    backgroundManifestScanCompleted = true;
                    if (!updateNotificationSent || !string.Equals(lastNotifiedVersion, pkg.Version, StringComparison.OrdinalIgnoreCase))
                    {
                        updateNotificationSent = true;
                        lastNotifiedVersion = pkg.Version;
                        notifyVersion = pkg.Version;
                        notifyTitle = pkg.Title;
                    }
                }
                else
                {
                    // Keep scanning enabled for later USB mount / refresh when no
                    // manifest was mounted or verification failed.
                    backgroundManifestScanCompleted = false;
                }
            }
            finally
            {
                if (lockTaken)
                    Monitor.Exit(_lock);
            }

            if (notifyVersion != null)
            {
                global::ZonderqOS.NotificationService.Post(
                    global::ZonderqOS.NotificationKind.Info,
                    "USB UPDATES",
                    "New version detected: " + notifyVersion,
                    "Update package detected in /updates (" + notifyTitle + "). Open Update Center.");
            }
        }

        public static int ParseTheme(string input)
        {
            if (int.TryParse(input, out int id))
            {
                if (id >= 0 && id <= 7) return id;
            }
            string s = (input ?? "").ToUpperInvariant();
            if (s.Contains("STEEL") || s.Contains("GRAPHITE")) return 1;
            if (s.Contains("EMERALD") || s.Contains("FOREST")) return 2;
            if (s.Contains("CYBER") || s.Contains("PUNK")) return 3;
            if (s.Contains("NORDIC") || s.Contains("FROST")) return 4;
            if (s.Contains("RETRO") || s.Contains("95")) return 5;
            if (s.Contains("GOLD") || s.Contains("OLED")) return 6;
            if (s.Contains("CRIMSON") || s.Contains("FLAME")) return 7;
            return 0; // Cosmos Blue
        }

        public static int ParseWallpaper(string input)
        {
            if (int.TryParse(input, out int id))
            {
                if (id >= 0 && id <= 6) return id;
            }
            string s = (input ?? "").ToUpperInvariant();
            if (s.Contains("GRAFIT") || s.Contains("GRAPHITE")) return 1;
            if (s.Contains("NAVY") || s.Contains("COSMOS")) return 2;
            if (s.Contains("OLED") || s.Contains("MIDNIGHT")) return 3;
            if (s.Contains("RETRO") || s.Contains("TEAL")) return 4;
            if (s.Contains("MATRIX") || s.Contains("CYBER")) return 5;
            if (s.Contains("GLACIER") || s.Contains("NORDIC")) return 6;
            return 0; // Default PNG
        }

        public static string FindPayloadDirectory(UpdatePackageInfo pkg)
        {
            if (pkg != null)
                return !string.IsNullOrEmpty(pkg.PayloadPath) && Directory.Exists(pkg.PayloadPath)
                    ? pkg.PayloadPath : null;

            if (Directory.Exists("/updates/payload"))
                return "/updates/payload";

            if (Directory.Exists("/var/updates/incoming/payload"))
                return "/var/updates/incoming/payload";

            return null;
        }

        public static StorageEnvironmentInfo GetStorageEnvironmentInfo()
        {
            lock (_lock)
            {
                var info = new StorageEnvironmentInfo();
                try
                {
                    info.ActiveBootSlot = BootSlotManager.ActiveSlot;
                    info.RunningKernelVersion = KernelBuildInfo.KernelVersion;
                    info.RunningKernelBuild = KernelBuildInfo.KernelBuild;

                    info.HasUpdatesDir = Directory.Exists("/updates");
                    for (int i = 0; i < ManifestCandidatePaths.Length; i++)
                    {
                        if (File.Exists(ManifestCandidatePaths[i]))
                        {
                            info.HasManifest = true;
                            info.ManifestPath = ManifestCandidatePaths[i];
                            break;
                        }
                    }

                    string payloadDir = FindPayloadDirectory(null);
                    if (!string.IsNullOrEmpty(payloadDir))
                    {
                        info.HasPayload = true;
                        info.PayloadPath = payloadDir;
                        try
                        {
                            info.PayloadFileCount = Directory.GetFiles(payloadDir).Length;
                        }
                        catch { }
                    }

                    string kernelSrc = FindKernelSource(null);
                    if (!string.IsNullOrEmpty(kernelSrc))
                    {
                        info.HasKernelBinary = true;
                        info.KernelBinaryPath = kernelSrc;
                    }
                }
                catch { }
                return info;
            }
        }

        public static bool TryLoadDiskManifest(out UpdatePackageInfo pkg)
        {
            lock (_lock)
            {
                pkg = null;

                for (int p = 0; p < ManifestCandidatePaths.Length; p++)
                {
                    if (TryLoadManifestFile(ManifestCandidatePaths[p], out pkg))
                        return true;
                }

                return false;
            }
        }

        private static bool TryCheckOtaRemoteLocked(bool forceRefresh, out UpdatePackageInfo remotePkg, out string message)
        {
            remotePkg = null;
            message = string.Empty;
            pendingOtaCheck = null;

            var opts = OtaUpdateClient.CreateDefaultOptions();
            string baseUrl = ResolveOtaBaseUrl(opts);
            if (!OtaUpdateClient.CheckRemoteRelease(
                    baseUrl, KernelBuildInfo.KernelVersion, KernelBuildInfo.KernelBuild.ToString(),
                    forceRefresh, opts, null, out OtaCheckResult check) || check == null || !check.Success)
            {
                message = "OTA check failed: " + (check != null && !string.IsNullOrEmpty(check.Error) ? check.Error : "unknown error");
                return false;
            }

            if (!check.UpdateAvailable || check.Manifest == null)
            {
                message = "ZonderqOS is up to date (" + KernelBuildInfo.KernelVersion + ", build " + KernelBuildInfo.KernelBuild + ").";
                return false;
            }

            pendingOtaCheck = check;
            remotePkg = BuildRemotePackage(check, baseUrl);
            UpdateManifest m = check.Manifest;
            message = "Verified online update available: " + m.Version + " (Build " + m.BuildNumber + ") - " + m.Title + " [ED25519 TRUSTED]";
            SecurityLogger.LogEvent("INFO", "Verified OTA update discovered: " + m.Version + " build " + m.BuildNumber + " from " + baseUrl);
            return true;
        }

        private static UpdatePackageInfo BuildRemotePackage(OtaCheckResult check, string baseUrl)
        {
            UpdateManifest m = check.Manifest;
            return new UpdatePackageInfo
            {
                Version = m.Version,
                BuildNumber = m.BuildNumber,
                Architecture = m.Architecture,
                Title = m.Title,
                ReleaseDate = m.ReleaseDate,
                Severity = m.Severity,
                TargetTheme = m.TargetTheme,
                TargetThemeName = m.TargetThemeName,
                TargetWallpaper = m.TargetWallpaper,
                KernelSha256 = m.KernelSha256,
                Files = m.Files,
                Changelog = m.Changelog.ToArray(),
                Components = m.Components.ToArray(),
                IsSigned = true,
                IsSignatureValid = true,
                IsRemotePendingDownload = true,
                RemoteBaseUrl = baseUrl
            };
        }

        /// <summary>
        /// The release the device should look at. A URL set by the user (zupdate set-url)
        /// is used as is. With the default GitHub source, Stable and LTS follow the latest
        /// full release, while Beta and Testing also take pre-releases: the newest
        /// release that carries a signed update.manifest.
        /// </summary>
        /// <summary>Where checks look, for messages (no network access).</summary>
        public static string OtaSourceDescription
        {
            get
            {
                if (string.Equals(CloudServerUrl, OtaUpdateClient.DefaultGitHubOtaUrl, StringComparison.Ordinal) &&
                    (Channel == UpdateChannel.Beta || Channel == UpdateChannel.Testing))
                    return "the newest GitHub release incl. pre-releases (channel " + Channel.ToString().ToLowerInvariant() + ")";
                return CloudServerUrl;
            }
        }

        public static string ResolveOtaBaseUrl(HttpDownloadOptions opts)
        {
            string configured = CloudServerUrl;
            if (!string.Equals(configured, OtaUpdateClient.DefaultGitHubOtaUrl, StringComparison.Ordinal))
                return configured;
            if (Channel != UpdateChannel.Beta && Channel != UpdateChannel.Testing)
                return configured;
            if (OtaUpdateClient.TryFindNewestGitHubRelease(opts, out string url, out string err))
                return url;
            SystemLogger.Log(SystemLogLevel.Warning, "UPDATE", "Pre-release lookup failed (" + err + "); using the latest release.");
            return configured;
        }

        // ---- Automatic online check -------------------------------------------------
        // Runs on its own thread so the desktop never waits for the network. Only the
        // short publish step takes _lock.
        private static volatile bool onlineCheckRunning;
        private static long onlineNetworkSeenTicks;
        private static long lastOnlineCheckTicks;
        private static int onlineRecheckSeconds = OnlineFirstDelaySeconds;
        private const int OnlineFirstDelaySeconds = 40;          // let DHCP and DNS settle
        private const int OnlineIntervalSeconds = 6 * 3600;
        private const int OnlineRetrySeconds = 20 * 60;
        private static string pendingOnlineNotifyVersion;
        private static string pendingOnlineNotifyTitle;

        public static bool IsOnlineCheckRunning => onlineCheckRunning;
        public static string LastOnlineCheckResult { get; private set; } = string.Empty;

        /// <summary>Starts an online check in the background if one is due. Never blocks.</summary>
        public static void MaybeStartOnlineCheck(bool now)
        {
            if (onlineCheckRunning || SourceMode == UpdateSourceMode.UsbOffline || IsRebootRequired)
                return;
            UpdateStatus st = Status;
            if (st == UpdateStatus.Available || st == UpdateStatus.Checking || st == UpdateStatus.Downloading ||
                st == UpdateStatus.Installing || st == UpdateStatus.Verifying)
                return;
            if (!OtaUpdateClient.IsNetworkReady())
            {
                onlineNetworkSeenTicks = 0;
                return;
            }
            long t = System.Diagnostics.Stopwatch.GetTimestamp();
            long freq = System.Diagnostics.Stopwatch.Frequency > 0 ? System.Diagnostics.Stopwatch.Frequency : 1000000;
            if (!now)
            {
                if (onlineNetworkSeenTicks == 0)
                {
                    onlineNetworkSeenTicks = t;
                    return;
                }
                if (t - onlineNetworkSeenTicks < OnlineFirstDelaySeconds * freq)
                    return;
                if (lastOnlineCheckTicks != 0 && t - lastOnlineCheckTicks < (long)onlineRecheckSeconds * freq)
                    return;
            }
            lastOnlineCheckTicks = t;
            onlineCheckRunning = true;
            try
            {
                var thread = new Thread(RunOnlineCheck);
                thread.IsBackground = true;
                thread.Name = "ota-check";
                thread.Start();
            }
            catch (Exception ex)
            {
                onlineCheckRunning = false;
                SystemLogger.Log(SystemLogLevel.Warning, "UPDATE", "Could not start the online update check: " + ex.Message);
            }
        }

        private static void RunOnlineCheck()
        {
            bool ok = false;
            try
            {
                var opts = OtaUpdateClient.CreateDefaultOptions();
                string baseUrl = ResolveOtaBaseUrl(opts);
                ok = OtaUpdateClient.CheckRemoteRelease(baseUrl, KernelBuildInfo.KernelVersion,
                         KernelBuildInfo.KernelBuild.ToString(), false, opts, null, out OtaCheckResult check) &&
                     check != null && check.Success;
                string when = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                if (!ok)
                {
                    LastOnlineCheckResult = when + ": " + (check != null && !string.IsNullOrEmpty(check.Error) ? check.Error : "check failed");
                    SystemLogger.Log(SystemLogLevel.Warning, "UPDATE", "Automatic online check failed: " + LastOnlineCheckResult);
                    return;
                }
                if (!check.UpdateAvailable || check.Manifest == null)
                {
                    LastOnlineCheckResult = when + ": up to date (build " + KernelBuildInfo.KernelBuild + ")";
                    return;
                }
                UpdateManifest m = check.Manifest;
                LastOnlineCheckResult = when + ": " + m.Version + " build " + m.BuildNumber + " available";
                lock (_lock)
                {
                    UpdateStatus st = Status;
                    if (IsRebootRequired || st == UpdateStatus.Downloading || st == UpdateStatus.Installing ||
                        st == UpdateStatus.Verifying || st == UpdateStatus.Checking ||
                        (st == UpdateStatus.Available && AvailablePackage != null))
                        return;
                    pendingOtaCheck = check;
                    AvailablePackage = BuildRemotePackage(check, baseUrl);
                    Status = UpdateStatus.Available;
                    LastCheckTime = when;
                    if (!updateNotificationSent || !string.Equals(lastNotifiedVersion, m.Version + "/" + m.BuildNumber, StringComparison.Ordinal))
                    {
                        updateNotificationSent = true;
                        lastNotifiedVersion = m.Version + "/" + m.BuildNumber;
                        pendingOnlineNotifyTitle = m.Title;
                        pendingOnlineNotifyVersion = m.Version + " (build " + m.BuildNumber + ")";
                    }
                }
                SecurityLogger.LogEvent("INFO", "Automatic check found OTA update " + m.Version + " build " + m.BuildNumber + " at " + baseUrl);
            }
            catch (Exception ex)
            {
                LastOnlineCheckResult = "error: " + ex.Message;
                SystemLogger.Log(SystemLogLevel.Warning, "UPDATE", "Automatic online check error: " + ex.Message);
            }
            finally
            {
                onlineRecheckSeconds = ok ? OnlineIntervalSeconds : OnlineRetrySeconds;
                onlineCheckRunning = false;
            }
        }

        private static bool TryLoadManifestFile(string path, out UpdatePackageInfo pkg)
        {
            pkg = null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return false;

            try
            {
                FileInfo manifestInfo = new FileInfo(path);
                if (manifestInfo.Length <= 0 || manifestInfo.Length > 1024 * 1024)
                    return false;

                string content = File.ReadAllText(path);
                if (UpdateManifest.TryParse(content, out UpdateManifest manifest, out string error))
                {
                    var info = new UpdatePackageInfo
                    {
                        Version = manifest.Version,
                        BuildNumber = manifest.BuildNumber,
                        Architecture = manifest.Architecture,
                        Title = manifest.Title,
                        ReleaseDate = manifest.ReleaseDate,
                        Severity = manifest.Severity,
                        TargetTheme = manifest.TargetTheme,
                        TargetThemeName = manifest.TargetThemeName,
                        TargetWallpaper = manifest.TargetWallpaper,
                        ManifestPath = path,
                        Signature = manifest.Signature,
                        KernelSha256 = manifest.KernelSha256,
                        Files = manifest.Files,
                        Changelog = manifest.Changelog.ToArray(),
                        Components = manifest.Components.ToArray()
                    };

                    // Parsing is not authentication. Detached Ed25519
                    // verification happens in TryVerifyTrustedPackage
                    // before the package can be advertised or installed.
                    info.IsSigned = false;
                    info.IsSignatureValid = false;

                    // Determine kernel image location using a single VFS stat lookup
                    string baseDir = Path.GetDirectoryName(path);
                    string kernelCandidate = Path.Combine(baseDir, manifest.KernelImage);
                    try
                    {
                        FileInfo fi = new FileInfo(kernelCandidate);
                        if (fi.Exists)
                        {
                            info.KernelImagePath = kernelCandidate;
                            info.SizeKb = (int)(fi.Length / 1024);
                        }
                    }
                    catch { }
                    // Never substitute a kernel from another USB location:
                    // the manifest and all binaries must come from the same
                    // update package. Missing file is a verification error.

                    // Determine payload directory
                    if (!string.IsNullOrEmpty(manifest.PayloadDirectory))
                    {
                        string payloadCand = Path.Combine(baseDir, manifest.PayloadDirectory);
                        if (Directory.Exists(payloadCand))
                            info.PayloadPath = payloadCand;
                    }

                    pkg = info;
                    return true;
                }
            }
            catch { }

            return false;
        }

        /// <summary>
        /// Genuinely verifies all cryptographic hashes of files listed in package.
        /// </summary>
        public static bool VerifyPackageIntegrity(UpdatePackageInfo pkg, Action<int, string> progress, out string error)
        {
            lock (_lock)
            {
                error = string.Empty;
                if (pkg == null)
                {
                    error = "No package to verify.";
                    return false;
                }

                progress?.Invoke(10, "Checking package files...");

                // 1. Verify kernel binary
                string kernelSrc = FindKernelSource(pkg);
                if (string.IsNullOrEmpty(kernelSrc) || !File.Exists(kernelSrc))
                {
                    error = "Kernel binary (ZonderqOS.elf) not found in package.";
                    return false;
                }

                progress?.Invoke(30, "Calculating SHA-256 checksum of actual on-disk kernel file...");
                string actualKernelSha = BootSlotManager.ComputeFileSha256(kernelSrc);

                if (string.IsNullOrEmpty(pkg.KernelSha256))
                {
                    error = "Package rejected: kernel SHA-256 is missing.";
                    return false;
                }
                {
                    if (!Crypto.FixedTimeEquals(actualKernelSha.ToLowerInvariant(), pkg.KernelSha256.ToLowerInvariant()))
                    {
                        error = $"Kernel checksum mismatch! Expected: {pkg.KernelSha256}, actual: {actualKernelSha}";
                        return false;
                    }
                }
                pkg.ExpectedSha256 = actualKernelSha;
                progress?.Invoke(45, "Kernel SHA-256 checksum verified.");

                // 2. Verify payload files and reject all undeclared additions.
                var declaredPayloadFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string payloadBase = FindPayloadDirectory(pkg);
                if (pkg.Files != null && pkg.Files.Count > 0)
                {
                    if (string.IsNullOrEmpty(payloadBase))
                    {
                        error = "Required payload directory is missing.";
                        return false;
                    }
                    for (int i = 0; i < pkg.Files.Count; i++)
                    {
                        var fileEntry = pkg.Files[i];
                        if (fileEntry == null)
                        {
                            error = "Empty FILE entry in package.";
                            return false;
                        }
                        int pct = 30 + (int)((i + 1) * 50.0 / pkg.Files.Count);
                        progress?.Invoke(pct, "Verifying file checksum: " + fileEntry.RelativePath + "...");

                        if (!declaredPayloadFiles.Add(fileEntry.RelativePath) ||
                            !UpdateManifest.IsSafeRelativePath(fileEntry.RelativePath) ||
                            !IsAllowedUpdatePayloadPath(fileEntry.RelativePath))
                        {
                            error = "Disallowed or invalid path in package.";
                            return false;
                        }
                        string fullPath = string.IsNullOrEmpty(payloadBase) ? null : Path.Combine(payloadBase, fileEntry.RelativePath);
                        if (fullPath != null && !IsSafeUpdateFilePath(payloadBase, fileEntry.RelativePath))
                        {
                            error = "Symlinked payload files or directories are not allowed: " + fileEntry.RelativePath;
                            return false;
                        }
                        if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                        {
                            error = "Missing payload file: " + fileEntry.RelativePath;
                            return false;
                        }

                        long actualSize = new FileInfo(fullPath).Length;
                        if (fileEntry.SizeBytes > 0 && actualSize != fileEntry.SizeBytes)
                        {
                            error = "Payload file size mismatch: " + fileEntry.RelativePath;
                            return false;
                        }
                        string actualFHash = BootSlotManager.ComputeFileSha256(fullPath);
                        if (!Crypto.FixedTimeEquals(actualFHash.ToLowerInvariant(), fileEntry.ExpectedSha256.ToLowerInvariant()))
                        {
                            error = $"SHA-256 checksum error for {fileEntry.RelativePath}! Expected: {fileEntry.ExpectedSha256}, received: {actualFHash}";
                            return false;
                        }
                    }
                }

                if (!string.IsNullOrEmpty(payloadBase) && Directory.Exists(payloadBase))
                {
                    string[] physicalFiles = Directory.GetFiles(payloadBase, "*", SearchOption.AllDirectories);
                    for (int i = 0; i < physicalFiles.Length; i++)
                    {
                        string relative = physicalFiles[i].Substring(payloadBase.TrimEnd('/').Length).TrimStart('/', '\\');
                        relative = relative.Replace('\\', '/');
                        if (!declaredPayloadFiles.Contains(relative) ||
                            !IsSafeUpdateFilePath(payloadBase, relative))
                        {
                            error = "Package contains an undeclared or unsafe payload file: " + relative;
                            return false;
                        }
                    }
                }

                // 3. Integrity is distinct from authenticity. This method
                // checks SHA-256 only; ApplyUpdateStep additionally requires a
                // valid Ed25519 signature over every byte of the manifest.
                progress?.Invoke(90, "All declared SHA-256 checksums are valid.");
                return true;
            }
        }

        // Early allowlist: do not install arbitrary packages into /boot,
        // /etc, /var, /root or foreign partitions. Installed system payloads
        // must live under these two explicitly managed roots.
        private static bool IsAllowedUpdatePayloadPath(string relativePath)
        {
            return UpdateManifest.IsSafeRelativePath(relativePath) &&
                (relativePath.StartsWith("system/", StringComparison.OrdinalIgnoreCase) ||
                 relativePath.StartsWith("usr/", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsSafeUpdateFilePath(string root, string relativePath)
        {
            if (string.IsNullOrEmpty(root) || !UpdateManifest.IsSafeRelativePath(relativePath))
                return false;
            try
            {
                if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                    return false;
                string current = root;
                string[] parts = relativePath.Split('/');
                for (int i = 0; i < parts.Length; i++)
                {
                    current = Path.Combine(current, parts[i]);
                    if ((File.Exists(current) || Directory.Exists(current)) &&
                        (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        return false;
                }
                return true;
            }
            catch { return false; }
        }

        // This gate requires a build-provisioned immutable PUBLIC key.
        // It can never be enabled by data found on USB.
        private static bool HasVerifiedAsymmetricUpdateTrust()
        {
            return ReleaseSignatureVerifier.HasProductionKey();
        }

        /// <summary>
        /// Authenticate exact original manifest bytes and ensure every mutable
        /// UpdatePackageInfo field still corresponds to the signed manifest.
        /// Re-run this check before every installer step to prevent resuming an
        /// untrusted partially-completed update.
        /// </summary>
        private static bool TryVerifyTrustedPackage(UpdatePackageInfo pkg, out string error)
        {
            error = string.Empty;
            if (!HasVerifiedAsymmetricUpdateTrust())
            {
                error = "Trusted Ed25519 public key is missing from the kernel image.";
                return false;
            }
            if (pkg == null || string.IsNullOrEmpty(pkg.ManifestPath))
            {
                error = "Update manifest is missing.";
                return false;
            }
            try
            {
                // Only explicit, managed update locations are valid sources.
                string manifestPath = pkg.ManifestPath;
                if (manifestPath != "/updates/update.manifest" &&
                    manifestPath != "/var/updates/incoming/update.manifest" &&
                    manifestPath != "/var/updates/update.manifest")
                {
                    error = "Unapproved manifest location: " + manifestPath;
                    return false;
                }
                string baseDir = Path.GetDirectoryName(manifestPath);
                if (!IsSafeUpdateFilePath(baseDir, "update.manifest") ||
                    !IsSafeUpdateFilePath(baseDir, "update.manifest.sig"))
                {
                    error = "Disallowed manifest or signature symlink.";
                    return false;
                }

                FileInfo manifestInfo = new FileInfo(manifestPath);
                if (!manifestInfo.Exists || manifestInfo.Length <= 0 || manifestInfo.Length > 1024 * 1024)
                {
                    error = "Invalid signed manifest size.";
                    return false;
                }
                byte[] bytes = ReadBoundedBytes(manifestPath, 1024 * 1024);
                if (bytes == null || bytes.Length == 0 || bytes.Length > 1024 * 1024)
                {
                    error = "Invalid signed manifest size.";
                    return false;
                }
                string sigPath = manifestPath + ".sig";
                if (!File.Exists(sigPath) || new FileInfo(sigPath).Length != 64)
                {
                    error = "64-byte Ed25519 signature is missing.";
                    return false;
                }
                byte[] signature = ReadExactBytes(sigPath, 64);
                if (signature == null || !ReleaseSignatureVerifier.VerifyProductionManifest(bytes, signature))
                {
                    error = "Manifest Ed25519 signature is invalid.";
                    return false;
                }
                pkg.IsSigned = true;
                pkg.IsSignatureValid = true;
                // Parse only after verifying the raw detached signature.
                string text = System.Text.Encoding.UTF8.GetString(bytes);
                if (!UpdateManifest.TryParse(text, out UpdateManifest parsed, out error))
                    return false;
                if (parsed.UpdateFormat != 2 || parsed.SignatureAlgorithm != "ED25519")
                {
                    error = "Rejected unsigned legacy HMAC format.";
                    return false;
                }

                string kernelRelative = parsed.KernelImage;
                string payloadRelative = parsed.PayloadDirectory;
                if (!UpdateManifest.IsSafeRelativePath(kernelRelative) ||
                    !UpdateManifest.IsSafeRelativePath(payloadRelative) ||
                    !IsSafeUpdateFilePath(baseDir, kernelRelative) ||
                    !IsSafeUpdateFilePath(baseDir, payloadRelative))
                {
                    error = "Unsafe kernel/payload path.";
                    return false;
                }
                string expectedKernel = Path.Combine(baseDir, kernelRelative);
                string expectedPayload = Path.Combine(baseDir, payloadRelative);
                if (pkg.KernelImagePath != expectedKernel ||
                    (pkg.PayloadPath != expectedPayload &&
                     !(string.IsNullOrEmpty(pkg.PayloadPath) && parsed.Files.Count == 0)) ||
                    pkg.Version != parsed.Version ||
                    pkg.BuildNumber != parsed.BuildNumber ||
                    pkg.Architecture != parsed.Architecture ||
                    pkg.Title != parsed.Title ||
                    pkg.ReleaseDate != parsed.ReleaseDate ||
                    pkg.Severity != parsed.Severity ||
                    pkg.KernelSha256 != parsed.KernelSha256 ||
                    pkg.TargetTheme != parsed.TargetTheme ||
                    pkg.TargetThemeName != parsed.TargetThemeName ||
                    pkg.TargetWallpaper != parsed.TargetWallpaper ||
                    !string.IsNullOrEmpty(pkg.Signature) ||
                    pkg.Files == null || pkg.Files.Count != parsed.Files.Count ||
                    pkg.Changelog == null || pkg.Changelog.Length != parsed.Changelog.Count ||
                    pkg.Components == null || pkg.Components.Length != parsed.Components.Count)
                {
                    error = "Package data does not match the signed manifest.";
                    return false;
                }
                for (int i = 0; i < parsed.Changelog.Count; i++)
                {
                    if (pkg.Changelog[i] != parsed.Changelog[i])
                    {
                        error = "Changelog differs from the signed manifest.";
                        return false;
                    }
                }
                for (int i = 0; i < parsed.Components.Count; i++)
                {
                    if (pkg.Components[i] != parsed.Components[i])
                    {
                        error = "Component list differs from the signed manifest.";
                        return false;
                    }
                }
                for (int i = 0; i < parsed.Files.Count; i++)
                {
                    UpdateFileEntry given = pkg.Files[i], signed = parsed.Files[i];
                    if (given == null || given.RelativePath != signed.RelativePath ||
                        !string.Equals(given.ExpectedSha256, signed.ExpectedSha256,
                            StringComparison.OrdinalIgnoreCase) ||
                        given.SizeBytes != signed.SizeBytes)
                    {
                        error = "File list changed after signature verification.";
                        return false;
                    }
                }

                // Re-hash all declared files on every installer stage, not just
                // once at step 0. Staging writes are separately read back.
                if (!VerifyPackageIntegrity(pkg, null, out error))
                    return false;
                return true;
            }
            catch (Exception ex)
            {
                error = "Cannot verify signed package: " + ex.Message;
                return false;
            }
        }

        private static byte[] ReadBoundedBytes(string path, int maxBytes)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read))
            {
                if (fs.Length <= 0 || fs.Length > maxBytes)
                    return null;
                int expected = (int)fs.Length;
                byte[] buffer = new byte[expected];
                int offset = 0;
                while (offset < expected)
                {
                    int read = fs.Read(buffer, offset, expected - offset);
                    if (read <= 0)
                        break;
                    offset += read;
                }
                if (offset != expected || fs.ReadByte() != -1)
                    return null;
                return buffer;
            }
        }

        private static byte[] ReadExactBytes(string path, int exactLength)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read))
            {
                if (fs.Length != exactLength)
                    return null;
                byte[] buffer = new byte[exactLength];
                int offset = 0;
                while (offset < exactLength)
                {
                    int read = fs.Read(buffer, offset, exactLength - offset);
                    if (read <= 0)
                        return null;
                    offset += read;
                }
                if (fs.ReadByte() != -1)
                    return null;
                return buffer;
            }
        }

        public static bool ApplyUpdateStep(UpdatePackageInfo pkg, ref int step, Action<int, string> progress, out string error)
        {
            lock (_lock)
            {
                if (pkg != null && pkg.IsIsoUpdate)
                {
                    Initialize();
                    bool isoOk = InstallFromIso(pkg.IsoSourceUrlOrPath, progress, out error);
                    if (pkg.IsoSourceUrlOrPath == "/updates/ota_update.iso")
                    {
                        try { if (File.Exists("/updates/ota_update.iso")) File.Delete("/updates/ota_update.iso"); } catch { }
                    }
                    step = -1;
                    if (!isoOk)
                        Status = UpdateStatus.Error;
                    return isoOk;
                }

                // Authenticate the entire exact manifest and every declared file
                // before EACH step, including resumed step > 0 calls.
                if (!TryVerifyTrustedPackage(pkg, out error))
                {
                    Status = UpdateStatus.Error;
                    try
                    {
                        SecurityLogger.LogEvent("SECURITY_ERROR",
                            "Updater rejected unverified Ed25519 package: " + error);
                    }
                    catch { }
                    return false;
                }

                Initialize();
                error = string.Empty;
                if (pkg == null)
                {
                    error = "No update package selected.";
                    Status = UpdateStatus.Error;
                    return false;
                }

                if (step == 0 && !IsNewerVersion(pkg.Version, pkg.BuildNumber, CurrentVersion, CurrentBuild))
                {
                    error = "Rollback/downgrade protection: package version " + pkg.Version +
                            " (build " + pkg.BuildNumber + ") is not newer than installed " +
                            CurrentVersion + " (build " + CurrentBuild + ").";
                    Status = UpdateStatus.Error;
                    return false;
                }

                // Never replace the only trusted recovery snapshot while an
                // earlier new kernel is still awaiting boot-health confirmation.
                // This runs before case 1 deletes any old backup directory.
                if (step >= 0 && step <= 4 &&
                    !string.IsNullOrEmpty(BootSlotManager.PendingSlot))
                {
                    error = "Previous A/B update is awaiting boot confirmation; rollback snapshot is protected.";
                    Status = UpdateStatus.Error;
                    return false;
                }

                try
                {
                    switch (step)
                    {
                        case 0:
                            // Step 1: Pre-installation integrity verification
                            Status = UpdateStatus.Verifying;
                            progress?.Invoke(15, "Verifying update package checksums...");
                            if (!VerifyPackageIntegrity(pkg, progress, out error))
                            {
                                Status = UpdateStatus.Error;
                                SecurityLogger.LogEvent("SECURITY_ERROR", "Update aborted: checksum verification failed: " + error);
                                return false;
                            }
                            step = 1;
                            return true;

                        case 1:
                            // Step 2: Create full system rollback snapshot
                            Status = UpdateStatus.Installing;
                            progress?.Invoke(35, "Creating secure system snapshot (/var/updates/backup)...");
                            CreateRollbackSnapshot();
                            step = 2;
                            return true;

                        case 2:
                            // Step 3: Install kernel into inactive boot slot (A/B layout)
                            string kernelSrc = FindKernelSource(pkg);
                            string inactiveSlot = BootSlotManager.GetInactiveSlot();
                            progress?.Invoke(55, $"Copying kernel to safe slot {inactiveSlot}...");

                            if (!BootSlotManager.StageKernelToInactiveSlot(kernelSrc, pkg.KernelSha256, pkg.Version, pkg.BuildNumber, progress, out error))
                            {
                                Status = UpdateStatus.Error;
                                return false;
                            }
                            step = 3;
                            return true;

                        case 3:
                            // Step 4: Deploy payload files if present
                            CleanupStaleUpdateTempFiles();
                            string payloadDir = FindPayloadDirectory(pkg);
                            if (pkg.Files != null && pkg.Files.Count > 0)
                            {
                                if (string.IsNullOrEmpty(payloadDir) || !Directory.Exists(payloadDir))
                                {
                                    Status = UpdateStatus.Error;
                                    error = "Required payload directory is missing; installation aborted.";
                                    return false;
                                }
                                progress?.Invoke(70, "Installing only the files declared in the manifest...");
                                string backupPayload = Path.Combine(BackupDir, "payload_snapshot");
                                try
                                {
                                    DeployManifestFiles(pkg, payloadDir, backupPayload);
                                }
                                catch (Exception deployError)
                                {
                                    // No slot activation occurred yet. Undo all
                                    // payload writes before reporting failure.
                                    try
                                    {
                                        RestoreManifestFiles(backupPayload);
                                        error = "Payload installation aborted and rolled back: " + deployError.Message;
                                    }
                                    catch (Exception restoreError)
                                    {
                                        error = "CRITICAL: payload installation failed: " +
                                            deployError.Message + "; rollback also failed: " +
                                            restoreError.Message;
                                    }
                                    Status = UpdateStatus.Error;
                                    return false;
                                }
                            }
                            step = 4;
                            return true;

                        case 4:
                            // Step 5: Activate new boot slot in Limine
                            string newActiveSlot = BootSlotManager.GetInactiveSlot();
                            progress?.Invoke(85, $"Switching active boot slot to {newActiveSlot}...");
                            if (!BootSlotManager.ActivateSlot(newActiveSlot, out error))
                            {
                                string activationError = error;
                                if (!RestoreSharedFilesAfterBootFailure(BootSlotManager.ActiveSlot,
                                        out string restoreError))
                                    error = activationError + " CRITICAL: failed to restore files: " + restoreError;
                                Status = UpdateStatus.Error;
                                return false;
                            }
                            step = 5;
                            return true;

                        case 5:
                            // Step 6: Identity, reports, integrity baseline and themes
                            progress?.Invoke(95, "Updating system identity settings and integrity database...");
                            string newOsRelease = "NAME=\"ZonderqOS\"\n" +
                                                  "ID=zonderqos\n" +
                                                  "VERSION_ID=\"" + pkg.Version + "\"\n" +
                                                  "BUILD_ID=\"" + pkg.BuildNumber + "\"\n" +
                                                  "PRETTY_NAME=\"ZonderqOS " + pkg.Version + " (" + pkg.Title + ")\"\n" +
                                                  "UPDATE_DATE=\"" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\"\n";
                            try { if (File.Exists(OsReleasePath)) File.Delete(OsReleasePath); } catch { }
                            File.WriteAllText(OsReleasePath, newOsRelease);

                            try { if (File.Exists("/etc/issue")) File.Delete("/etc/issue"); } catch { }
                            File.WriteAllText("/etc/issue", "ZonderqOS " + pkg.Version + " (Build " + pkg.BuildNumber + ")\n");

                            // Archive applied manifest
                            try
                            {
                                string installedDir = "/var/updates/installed";
                                if (!Directory.Exists(installedDir)) Directory.CreateDirectory(installedDir);

                                if (!string.IsNullOrEmpty(pkg.ManifestPath) && File.Exists(pkg.ManifestPath))
                                {
                                    // Preserve original manifest and .sig for diagnostics
                                    // and retry until the running slot is confirmed healthy.
                                    File.Copy(pkg.ManifestPath, Path.Combine(installedDir, "update-" + pkg.Version + ".manifest"), true);
                                }
                            }
                            catch { }

                            IntegrityGuard.UpdateBaseline();

                            try
                            {
                                global::ZonderqOS.SystemSettings.SetAccentTheme(pkg.TargetTheme);
                                global::ZonderqOS.SystemSettings.SetDesktopBackground(pkg.TargetWallpaper);
                            }
                            catch { }

                            WriteUpdateReport(pkg);

                            progress?.Invoke(100, $"Update to version {pkg.Version} installed in slot {BootSlotManager.ActiveSlot}! Restart required.");
                            CurrentVersion = pkg.Version;
                            CurrentBuild = pkg.BuildNumber.ToString();
                            InstalledVersion = pkg.Version;
                            InstalledBuild = pkg.BuildNumber.ToString();
                            SaveConfig();
                            IsRebootRequired = true;
                            Status = UpdateStatus.NeedsReboot;
                            AvailablePackage = null;

                            string logEntry = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] INSTALLED: " +
                                              pkg.Version + " (Build " + pkg.BuildNumber + ") in slot " + BootSlotManager.ActiveSlot +
                                              " | SHA256: " + (pkg.ExpectedSha256.Length >= 16 ? pkg.ExpectedSha256.Substring(0, 16) : pkg.ExpectedSha256) + "...\n";
                            File.AppendAllText(HistoryLogPath, logEntry);

                            SecurityLogger.LogEvent("SECURITY", $"System updated to {pkg.Version} in slot {BootSlotManager.ActiveSlot}");
                            SystemLogger.Log(SystemLogLevel.Info, "UPDATE", $"Updated system to {pkg.Version} in slot {BootSlotManager.ActiveSlot}");
                            step = -1; // Done!
                            return true;

                        default:
                            step = -1;
                            return true;
                    }
                }
                catch (Exception ex)
                {
                    Status = UpdateStatus.Error;
                    error = "Exception during update installation: " + ex.Message;
                    SecurityLogger.LogEvent("ERROR", "Update installation failed: " + ex.Message);
                    return false;
                }
            }
        }

        public static bool ApplyUpdate(UpdatePackageInfo pkg, Action<int, string> progress, out string error)
        {
            lock (_lock)
            {
                int step = 0;
                while (step != -1)
                {
                    if (!ApplyUpdateStep(pkg, ref step, progress, out error))
                        return false;
                }
                error = string.Empty;
                return true;
            }
        }

        private static void WriteUpdateReport(UpdatePackageInfo pkg)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("============================================================");
                sb.AppendLine("         ZONDERQOS - SYSTEM UPDATE REPORT");
                sb.AppendLine("============================================================");
                sb.AppendLine("Installed version: " + pkg.Version + " (Build " + pkg.BuildNumber + ")");
                sb.AppendLine("Release title:        " + pkg.Title);
                sb.AppendLine("Installation date:      " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("Active boot slot:    Slot " + BootSlotManager.ActiveSlot);
                sb.AppendLine("Kernel SHA-256: " + pkg.ExpectedSha256);
                sb.AppendLine("Digital signature:       " + (pkg.IsSigned ? (pkg.IsSignatureValid ? "TRUSTED" : "INVALID") : "MISSING"));
                sb.AppendLine();
                sb.AppendLine("CHANGELOG:");
                for (int i = 0; i < pkg.Changelog.Length; i++)
                {
                    sb.AppendLine("  * " + pkg.Changelog[i]);
                }
                sb.AppendLine();
                sb.AppendLine("COMPONENTS:");
                for (int i = 0; i < pkg.Components.Length; i++)
                {
                    sb.AppendLine("  + " + pkg.Components[i]);
                }
                sb.AppendLine("============================================================");

                File.WriteAllText("/root/Co_Nowego_W_Aktualizacji.txt", sb.ToString());
            }
            catch { }
        }

        // Stage only explicitly declared, allowlisted payload files. Root-wide
        // recursive copying is never valid for an untrusted update archive.
        // Preserve snapshots of pre-existing files before any destination write.
        private static void DeployManifestFiles(UpdatePackageInfo pkg, string payloadDir, string backupRoot)
        {
            if (pkg == null || pkg.Files == null)
                throw new IOException("Manifest file list is missing.");
            if (!Directory.Exists(payloadDir))
                throw new IOException("Payload directory does not exist.");

            // Preflight the entire manifest before creating files.
            var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < pkg.Files.Count; i++)
            {
                UpdateFileEntry entry = pkg.Files[i];
                if (entry == null || !IsAllowedUpdatePayloadPath(entry.RelativePath) ||
                    !declared.Add(entry.RelativePath) ||
                    !IsSafeUpdateFilePath(payloadDir, entry.RelativePath) ||
                    !IsSafeUpdateFilePath("/", entry.RelativePath))
                    throw new IOException("Unsafe or duplicate update file.");
                string source = Path.Combine(payloadDir, entry.RelativePath);
                if (!File.Exists(source))
                    throw new IOException("Missing payload file: " + entry.RelativePath);
                long sourceSize = new FileInfo(source).Length;
                if (entry.SizeBytes > 0 && sourceSize != entry.SizeBytes)
                    throw new IOException("Invalid payload size: " + entry.RelativePath);
                if (!Crypto.FixedTimeEquals(
                    BootSlotManager.ComputeFileSha256(source).ToLowerInvariant(),
                    entry.ExpectedSha256.ToLowerInvariant()))
                    throw new IOException("Payload checksum mismatch: " + entry.RelativePath);
            }

            // A signed list must cover every real file on disk, including files
            // in unexpected subdirectories.
            string[] actualFiles = Directory.GetFiles(payloadDir, "*", SearchOption.AllDirectories);
            for (int i = 0; i < actualFiles.Length; i++)
            {
                string relative = actualFiles[i].Substring(payloadDir.TrimEnd('/').Length).TrimStart('/', '\\');
                relative = relative.Replace('\\', '/');
                if (!declared.Contains(relative) || !IsSafeUpdateFilePath(payloadDir, relative))
                    throw new IOException("Undeclared payload file: " + relative);
            }

            if (!Directory.Exists(backupRoot))
                Directory.CreateDirectory(backupRoot);

            // Keep a rollback record for files absent before this transaction.
            // It is written before any install write; a failed record is fatal.
            var created = new List<string>();
            for (int i = 0; i < pkg.Files.Count; i++)
            {
                string relative = pkg.Files[i].RelativePath;
                string destination = Path.Combine("/", relative);
                string backup = Path.Combine(backupRoot, relative);
                if (!File.Exists(destination))
                    created.Add(relative);
                else
                {
                    string backupParent = Path.GetDirectoryName(backup);
                    if (!Directory.Exists(backupParent)) Directory.CreateDirectory(backupParent);
                    File.Copy(destination, backup, true);
                }
            }

            string createdRecord = Path.Combine(BackupDir, "payload_created.list");
            File.WriteAllText(createdRecord, string.Join("\n", created));

            // Apply one file at a time, verifying the exact bytes copied.
            // Exception stops activation and is returned to the UI.
            byte[] copyBuffer = new byte[8192];
            for (int i = 0; i < pkg.Files.Count; i++)
            {
                UpdateFileEntry entry = pkg.Files[i];
                string source = Path.Combine(payloadDir, entry.RelativePath);
                string dest = Path.Combine("/", entry.RelativePath);
                string parent = Path.GetDirectoryName(dest);
                if (!IsSafeUpdateFilePath("/", entry.RelativePath))
                    throw new IOException("Target path changed during installation.");
                if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
                string temp = dest + ".update-part";
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                    using (var srcStream = new FileStream(source, FileMode.Open, FileAccess.Read))
                    using (var dstStream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                    {
                        int read;
                        while ((read = srcStream.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
                            dstStream.Write(copyBuffer, 0, read);
                        dstStream.Flush();
                    }
                    if (!Crypto.FixedTimeEquals(
                        BootSlotManager.ComputeFileSha256(temp).ToLowerInvariant(),
                        entry.ExpectedSha256.ToLowerInvariant()))
                        throw new IOException("Backup verification error: " + entry.RelativePath);
                    if (File.Exists(dest)) File.Delete(dest);
                    File.Move(temp, dest);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(temp))
                            File.Delete(temp);
                    }
                    catch { }
                }
            }
        }

        private static void RestoreManifestFiles(string backupRoot)
        {
            // Only restore system-managed destinations; do not recursively
            // trust arbitrary backup paths under a writable disk directory.
            if (Directory.Exists(backupRoot))
            {
                string[] files = Directory.GetFiles(backupRoot, "*", SearchOption.AllDirectories);
                for (int i = 0; i < files.Length; i++)
                {
                    string relative = files[i].Substring(backupRoot.TrimEnd('/').Length).TrimStart('/', '\\');
                    relative = relative.Replace('\\', '/');
                    if (!IsAllowedUpdatePayloadPath(relative) ||
                        !IsSafeUpdateFilePath(backupRoot, relative) ||
                        !IsSafeUpdateFilePath("/", relative))
                        throw new IOException("Unsafe file in rollback backup: " + relative);
                    string dst = Path.Combine("/", relative);
                    string parent = Path.GetDirectoryName(dst);
                    if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
                    string staleTemp = dst + ".update-part";
                    try { if (File.Exists(staleTemp)) File.Delete(staleTemp); } catch { }
                    File.Copy(files[i], dst, true);
                }
            }

            string createdRecord = Path.Combine(BackupDir, "payload_created.list");
            if (File.Exists(createdRecord))
            {
                string[] created = File.ReadAllLines(createdRecord);
                for (int i = 0; i < created.Length; i++)
                {
                    string relative = created[i].Trim();
                    if (relative.Length == 0) continue;
                    if (!IsAllowedUpdatePayloadPath(relative) ||
                        !IsSafeUpdateFilePath("/", relative))
                        throw new IOException("Unsafe path for rollback removal: " + relative);
                    string destination = Path.Combine("/", relative);
                    string staleTemp = destination + ".update-part";
                    try { if (File.Exists(staleTemp)) File.Delete(staleTemp); } catch { }
                    if (File.Exists(destination)) File.Delete(destination);
                }
            }
        }

        private static void CleanupStaleUpdateTempFiles()
        {
            // Only scan managed OS roots when running inside the ZonderqOS environment
            // (never scan a host Linux /usr directory during host unit tests).
            if (!File.Exists(BootSlotManager.BootStatePath))
                return;

            CleanupTempFilesInTree("/system");
            CleanupTempFilesInTree("/usr");
        }

        private static void CleanupTempFilesInTree(string rootDir)
        {
            try
            {
                if (!Directory.Exists(rootDir))
                    return;
                if ((File.GetAttributes(rootDir) & FileAttributes.ReparsePoint) != 0)
                    return;

                string[] files = Directory.GetFiles(rootDir, "*.update-part", SearchOption.AllDirectories);
                for (int i = 0; i < files.Length; i++)
                {
                    try
                    {
                        string path = files[i];
                        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                            File.Delete(path);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void CreateRollbackSnapshot()
        {
            try
            {
                if (!Directory.Exists(BackupDir))
                    Directory.CreateDirectory(BackupDir);
                // A new transaction must not inherit files or a deletion list
                // from an older update, or rollback could restore stale data.
                string previousPayload = Path.Combine(BackupDir, "payload_snapshot");
                if (Directory.Exists(previousPayload))
                    Directory.Delete(previousPayload, true);
                string previousCreated = Path.Combine(BackupDir, "payload_created.list");
                if (File.Exists(previousCreated))
                    File.Delete(previousCreated);

                if (File.Exists(OsReleasePath))
                    File.Copy(OsReleasePath, Path.Combine(BackupDir, "os-release.snapshot"), true);

                if (File.Exists(ConfigPath))
                    File.Copy(ConfigPath, Path.Combine(BackupDir, "update.cfg.snapshot"), true);

                if (File.Exists("/etc/issue"))
                    File.Copy("/etc/issue", Path.Combine(BackupDir, "issue.snapshot"), true);

                string meta = "TIMESTAMP=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\n" +
                              "PREVIOUS_VERSION=" + CurrentVersion + "\n" +
                              "PREVIOUS_BUILD=" + CurrentBuild + "\n" +
                              "PREVIOUS_SLOT=" + BootSlotManager.ActiveSlot + "\n" +
                              "PREVIOUS_OS_RELEASE_PRESENT=" + (File.Exists(OsReleasePath) ? "1" : "0") + "\n" +
                              "PREVIOUS_UPDATE_CONFIG_PRESENT=" + (File.Exists(ConfigPath) ? "1" : "0") + "\n" +
                              "PREVIOUS_ISSUE_PRESENT=" + (File.Exists("/etc/issue") ? "1" : "0") + "\n" +
                              "PREVIOUS_THEME=" + global::ZonderqOS.SystemSettings.AccentTheme + "\n" +
                              "PREVIOUS_WALLPAPER=" + global::ZonderqOS.SystemSettings.DesktopBackgroundMode + "\n";
                File.WriteAllText(Path.Combine(BackupDir, "snapshot.meta"), meta);
            }
            catch (Exception ex)
            {
                throw new IOException("Failed to create rollback backup: " + ex.Message);
            }
        }

        /// <summary>
        /// Called during EARLY boot after an EFI BootGuard selects the old
        /// kernel, BEFORE application/service initialization. An A/B kernel
        /// rollback must also restore shared /system and /usr payload data.
        /// Do not update the integrity baseline here: startup does it later.
        /// </summary>
        internal static bool RestoreSharedFilesAfterBootFailure(string fallbackSlot, out string error)
        {
            lock (_lock)
            {
                error = string.Empty;
                try
                {
                    string metadataPath = Path.Combine(BackupDir, "snapshot.meta");
                    if (!File.Exists(metadataPath))
                    {
                        error = "snapshot.meta is missing; shared system files cannot be restored.";
                        return false;
                    }
                    string[] metadata = File.ReadAllLines(metadataPath);
                    bool matchesFallback = false;
                    bool haveOsPresence = false, haveConfigPresence = false, haveIssuePresence = false;
                    bool osExisted = false, configExisted = false, issueExisted = false;
                    string prevVersion = string.Empty;
                    string prevBuild = string.Empty;
                    for (int i = 0; i < metadata.Length; i++)
                    {
                        string line = metadata[i];
                        if (line == "PREVIOUS_SLOT=" + fallbackSlot)
                            matchesFallback = true;
                        if (line == "PREVIOUS_OS_RELEASE_PRESENT=1")
                        { haveOsPresence = true; osExisted = true; }
                        else if (line == "PREVIOUS_OS_RELEASE_PRESENT=0")
                            haveOsPresence = true;
                        if (line == "PREVIOUS_UPDATE_CONFIG_PRESENT=1")
                        { haveConfigPresence = true; configExisted = true; }
                        else if (line == "PREVIOUS_UPDATE_CONFIG_PRESENT=0")
                            haveConfigPresence = true;
                        if (line == "PREVIOUS_ISSUE_PRESENT=1")
                        { haveIssuePresence = true; issueExisted = true; }
                        else if (line == "PREVIOUS_ISSUE_PRESENT=0")
                            haveIssuePresence = true;
                        if (line.StartsWith("PREVIOUS_VERSION=", StringComparison.OrdinalIgnoreCase))
                            prevVersion = line.Substring(17).Trim();
                        else if (line.StartsWith("PREVIOUS_BUILD=", StringComparison.OrdinalIgnoreCase))
                            prevBuild = line.Substring(15).Trim();
                    }
                    if (!haveOsPresence || !haveConfigPresence)
                    {
                        error = "Snapshot lacks configuration-file presence metadata.";
                        return false;
                    }
                    if (!matchesFallback)
                    {
                        error = "Fallback slot does not match the previous system snapshot.";
                        return false;
                    }
                    CleanupStaleUpdateTempFiles();
                    RestoreManifestFiles(Path.Combine(BackupDir, "payload_snapshot"));
                    string oldRelease = Path.Combine(BackupDir, "os-release.snapshot");
                    string oldConfig = Path.Combine(BackupDir, "update.cfg.snapshot");
                    string oldIssue = Path.Combine(BackupDir, "issue.snapshot");
                    if ((osExisted && !File.Exists(oldRelease)) ||
                        (configExisted && !File.Exists(oldConfig)))
                        throw new IOException("Required original file backup is missing from the snapshot.");
                    if (osExisted) File.Copy(oldRelease, OsReleasePath, true);
                    else if (File.Exists(OsReleasePath)) File.Delete(OsReleasePath);
                    if (configExisted) File.Copy(oldConfig, ConfigPath, true);
                    else if (File.Exists(ConfigPath)) File.Delete(ConfigPath);

                    if (haveIssuePresence)
                    {
                        if (issueExisted && File.Exists(oldIssue))
                            File.Copy(oldIssue, "/etc/issue", true);
                        else if (issueExisted && !string.IsNullOrEmpty(prevVersion))
                            File.WriteAllText("/etc/issue", "ZonderqOS " + prevVersion + " (Build " + (string.IsNullOrEmpty(prevBuild) ? KernelBuildInfo.KernelBuild.ToString() : prevBuild) + ")\n");
                        else if (!issueExisted && File.Exists("/etc/issue"))
                            File.Delete("/etc/issue");
                    }
                    else if (File.Exists(oldIssue))
                    {
                        File.Copy(oldIssue, "/etc/issue", true);
                    }
                    else if (!string.IsNullOrEmpty(prevVersion))
                    {
                        File.WriteAllText("/etc/issue", "ZonderqOS " + prevVersion + " (Build " + (string.IsNullOrEmpty(prevBuild) ? KernelBuildInfo.KernelBuild.ToString() : prevBuild) + ")\n");
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    error = "File rollback after failed boot: " + ex.Message;
                    return false;
                }
            }
        }

        public static bool HasRollbackSnapshot()
        {
            lock (_lock)
            {
                try
                {
                    return File.Exists(Path.Combine(BackupDir, "snapshot.meta"));
                }
                catch
                {
                    return false;
                }
            }
        }

        public static bool RollbackStep(ref int step, Action<int, string> progress, out string error)
        {
            lock (_lock)
            {
                Initialize();
                error = string.Empty;

                if (!HasRollbackSnapshot())
                {
                    error = "No snapshot is available to restore (rollback point missing).";
                    return false;
                }

                try
                {
                    switch (step)
                    {
                        case 0:
                            progress?.Invoke(25, "Reading and verifying system snapshot data...");
                            string targetFallback = BootSlotManager.FallbackSlot;
                            if (targetFallback != BootSlotManager.SlotA && targetFallback != BootSlotManager.SlotB)
                            {
                                error = $"Invalid recovery slot: '{targetFallback}'.";
                                Status = UpdateStatus.Error;
                                return false;
                            }
                            if (targetFallback == BootSlotManager.ActiveSlot)
                            {
                                error = "No separate recovery slot: FallbackSlot equals ActiveSlot.";
                                Status = UpdateStatus.Error;
                                return false;
                            }
                            string fallbackKernel = BootSlotManager.GetSlotKernelPath(targetFallback);
                            if (!File.Exists(fallbackKernel) || !BootSlotManager.HasValidElfHeaderFile(fallbackKernel))
                            {
                                error = $"Valid kernel image is missing from recovery slot {targetFallback}.";
                                Status = UpdateStatus.Error;
                                return false;
                            }
                            step = 1;
                            return true;

                        case 1:
                            // Restore shared /system, /usr, and /etc payload BEFORE switching boot slot
                            // so the previous kernel never boots against incompatible newer files.
                            progress?.Invoke(50, "Restoring shared /system files and /etc configuration...");
                            CleanupStaleUpdateTempFiles();
                            if (!RestoreSharedFilesAfterBootFailure(BootSlotManager.FallbackSlot,
                                    out error))
                            {
                                Status = UpdateStatus.Error;
                                return false;
                            }
                            IntegrityGuard.UpdateBaseline();
                            step = 2;
                            return true;

                        case 2:
                            progress?.Invoke(75, "Rolling back active boot slot (A/B rollback)...");
                            if (!BootSlotManager.ManualRollback(out error))
                            {
                                Status = UpdateStatus.Error;
                                return false;
                            }
                            step = 3;
                            return true;

                        case 3:
                            progress?.Invoke(100, "Restore completed successfully! Restart required.");
                            string metaFile = Path.Combine(BackupDir, "snapshot.meta");
                            string prevVersion = KernelBuildInfo.KernelVersion;
                            string prevBuild = KernelBuildInfo.KernelBuild.ToString();
                            int prevTheme = 0;
                            int prevWallpaper = 0;

                            if (File.Exists(metaFile))
                            {
                                string[] lines = File.ReadAllLines(metaFile);
                                foreach (string l in lines)
                                {
                                    if (l.StartsWith("PREVIOUS_VERSION=", StringComparison.OrdinalIgnoreCase))
                                        prevVersion = l.Substring(17).Trim();
                                    else if (l.StartsWith("PREVIOUS_BUILD=", StringComparison.OrdinalIgnoreCase))
                                    {
                                        string parsedBuild = l.Substring(15).Trim();
                                        if (!string.IsNullOrEmpty(parsedBuild))
                                            prevBuild = parsedBuild;
                                    }
                                    else if (l.StartsWith("PREVIOUS_THEME=", StringComparison.OrdinalIgnoreCase))
                                        int.TryParse(l.Substring(15).Trim(), out prevTheme);
                                    else if (l.StartsWith("PREVIOUS_WALLPAPER=", StringComparison.OrdinalIgnoreCase))
                                        int.TryParse(l.Substring(19).Trim(), out prevWallpaper);
                                }
                            }

                            try
                            {
                                global::ZonderqOS.SystemSettings.SetAccentTheme(prevTheme);
                                global::ZonderqOS.SystemSettings.SetDesktopBackground(prevWallpaper);
                            }
                            catch { }

                            CurrentVersion = prevVersion;
                            CurrentBuild = prevBuild;
                            InstalledVersion = prevVersion;
                            InstalledBuild = prevBuild;
                            SaveConfig();
                            IsRebootRequired = true;
                            Status = UpdateStatus.RolledBack;
                            AvailablePackage = null;

                            string logEntry = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] ROLLBACK: Restored version " + prevVersion +
                                              " (Build " + prevBuild + ") in slot " + BootSlotManager.ActiveSlot + "\n";
                            File.AppendAllText(HistoryLogPath, logEntry);

                            SecurityLogger.LogEvent("WARN", "System rolled back to previous snapshot: " + prevVersion + " (Build " + prevBuild + ")");
                            step = -1; // Done!
                            return true;

                        default:
                            step = -1;
                            return true;
                    }
                }
                catch (Exception ex)
                {
                    Status = UpdateStatus.Error;
                    error = "Rollback error: " + ex.Message;
                    return false;
                }
            }
        }

        public static bool Rollback(Action<int, string> progress, out string error)
        {
            lock (_lock)
            {
                int step = 0;
                while (step != -1)
                {
                    if (!RollbackStep(ref step, progress, out error))
                        return false;
                }
                error = string.Empty;
                return true;
            }
        }

        public static string FormatUpdateHistoryLine(string timestamp, string slot, string version, int build, string action)
        {
            return $"{timestamp}|{slot}|{version}|{build}|{action}";
        }

        public static List<string> GetHistory()
        {
            lock (_lock)
            {
                List<string> history = new List<string>(16);
                if (File.Exists(HistoryLogPath))
                {
                    try
                    {
                        string[] lines = File.ReadAllLines(HistoryLogPath);
                        foreach (string l in lines)
                        {
                            if (!string.IsNullOrWhiteSpace(l))
                                history.Add(l.Trim());
                        }
                    }
                    catch { }
                }
                return history;
            }
        }

        public static string FindIsoUpdateCandidate()
        {
            string[] dirsToScan = { "/updates", "/var/updates/incoming", "/", "/mnt", "/usb" };
            for (int d = 0; d < dirsToScan.Length; d++)
            {
                string found = FindIsoInDir(dirsToScan[d]);
                if (!string.IsNullOrEmpty(found))
                    return found;
            }
            return string.Empty;
        }

        private static string FindIsoInDir(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    return string.Empty;
                string[] files = Directory.GetFiles(dir, "*.iso");
                if (files != null && files.Length > 0)
                {
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    return files[0];
                }
            }
            catch { }
            return string.Empty;
        }

        /// <summary>
        /// Extracts /boot/ZonderqOS.elf from an ISO-9660 file, validates the ELF64 header
        /// and SHA-256, stages it into the inactive A/B boot slot, and activates that slot.
        /// </summary>
        public static bool InstallFromIso(string isoPath, Action<int, string> progress, out string error)
        {
            lock (_lock)
            {
                Initialize();
                BootSlotManager.Initialize();
                error = string.Empty;

                if (string.IsNullOrEmpty(isoPath) || !File.Exists(isoPath))
                {
                    error = "ISO file not found: " + (isoPath ?? "(null)");
                    return false;
                }

                string stagingPath = "/updates/iso_staging_ZonderqOS.elf";
                try
                {
                    if (!IsoUpdateExtractor.TryExtractKernelFromIso(
                        isoPath, stagingPath, progress, out string sha256, out long sizeBytes, out error))
                    {
                        return false;
                    }

                    string targetSlot = BootSlotManager.GetInactiveSlot();
                    progress?.Invoke(60, "Staging kernel to inactive slot " + targetSlot + "...");

                    if (!BootSlotManager.StageKernelToInactiveSlot(
                        stagingPath,
                        sha256,
                        KernelBuildInfo.KernelVersion,
                        KernelBuildInfo.KernelBuild + 1,
                        progress,
                        out error))
                    {
                        return false;
                    }

                    progress?.Invoke(90, "Activating slot " + targetSlot + " in Limine...");
                    if (!BootSlotManager.ActivateSlot(targetSlot, out error))
                    {
                        return false;
                    }

                    IsRebootRequired = true;
                    Status = UpdateStatus.NeedsReboot;
                    progress?.Invoke(100, "ISO update staged in slot " + targetSlot + ". Reboot to apply.");

                    try
                    {
                        if (!Directory.Exists("/updates"))
                            Directory.CreateDirectory("/updates");
                        string line = FormatUpdateHistoryLine(
                            DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
                            targetSlot,
                            KernelBuildInfo.KernelVersion,
                            KernelBuildInfo.KernelBuild + 1,
                            "ISO_UPDATE(" + Path.GetFileName(isoPath) + "," + (sizeBytes / 1024) + "KB)");
                        File.AppendAllText(HistoryLogPath, line + "\n");
                    }
                    catch { }

                    return true;
                }
                finally
                {
                    try
                    {
                        if (File.Exists(stagingPath))
                            File.Delete(stagingPath);
                    }
                    catch { }
                }
            }
        }

        /// <summary>
        /// Downloads a ZonderqOS .iso over HTTP/HTTPS (or discovers the newest .iso release
        /// on GitHub when isoUrl is null/empty) and installs its kernel into the inactive A/B slot.
        /// </summary>
        public static bool DownloadAndInstallIsoFromUrl(string isoUrl, Action<int, string> progress, out string error)
        {
            Initialize();
            BootSlotManager.Initialize();
            error = string.Empty;

            if (!OtaUpdateClient.TryEnsureNetworkConnected())
            {
                error = "Network is not connected. Run 'dhcp' or configure network first.";
                return false;
            }

            var opts = OtaUpdateClient.CreateDefaultOptions(128L * 1024L * 1024L);
            if (string.IsNullOrEmpty(isoUrl))
            {
                progress?.Invoke(2, "Checking GitHub Releases for latest ISO...");
                if (!OtaUpdateClient.TryFindNewestGitHubIso(opts, out isoUrl, out error))
                {
                    return false;
                }
            }

            string downloadedIso = "/updates/ota_update.iso";
            try
            {
                if (!OtaUpdateClient.DownloadIsoToFile(isoUrl, downloadedIso, opts, progress, out error))
                {
                    return false;
                }

                return InstallFromIso(downloadedIso, progress, out error);
            }
            finally
            {
                try
                {
                    if (File.Exists(downloadedIso))
                        File.Delete(downloadedIso);
                }
                catch { }
            }
        }
    }
}
