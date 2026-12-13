using System;
using System.IO;
using System.Text;
using Org.BouncyCastle.X509;
using ZonderqOS.SystemCore.Networking;

namespace ZonderqOS.SystemCore.Updates
{
    public sealed class OtaCheckResult
    {
        public bool Success { get; set; }
        public bool UpdateAvailable { get; set; }
        public UpdateManifest Manifest { get; set; }
        public byte[] RawManifestBytes { get; set; }
        public byte[] RawSignatureBytes { get; set; }
        public string BaseUrl { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
    }

    /// <summary>
    /// Streaming HTTPS Over-The-Air (OTA) update downloader for ZonderqOS.
    /// Verifies Ed25519 manifest signatures BEFORE downloading large kernel images,
    /// streams payloads directly to disk in 16 KiB chunks with incremental SHA-256,
    /// and hands off verified bundles to UpdateManager's P0 trust gate and A/B slots.
    /// </summary>
    public static partial class OtaUpdateClient
    {
        // Test kernels only (-p:ZonderqOtaTestRootCa): an extra CA for a local HTTPS
        // test server. A normal build has no implementation, so this stays null.
        static partial void SupplyTestRootCaDerBase64(ref string derBase64);
        private static X509Certificate testRootCa;
        private static bool testRootCaLoaded;

        private static X509Certificate TestRootCa()
        {
            if (testRootCaLoaded)
                return testRootCa;
            testRootCaLoaded = true;
            string b64 = null;
            SupplyTestRootCaDerBase64(ref b64);
            if (string.IsNullOrEmpty(b64))
                return null;
            try
            {
                testRootCa = new X509CertificateParser().ReadCertificate(Convert.FromBase64String(b64));
                SystemLogger.Log(SystemLogLevel.Warning, "UPDATE",
                    "TEST BUILD: OTA downloads also trust the test CA " + testRootCa.SubjectDN);
            }
            catch
            {
                testRootCa = null;
            }
            return testRootCa;
        }

        public const string DefaultGitHubOtaUrl =
            "https://github.com/dwierzbicki11/ZOnderqOS/releases/latest/download";

        private const long MaxManifestBytes = 1024L * 1024L;
        private const long MaxSignatureBytes = 256L;
        private const long MaxKernelBytes = 64L * 1024L * 1024L;
        private const long MaxIsoBytes = 128L * 1024L * 1024L;
        private const long MaxPayloadFileBytes = 32L * 1024L * 1024L;

        private static Func<bool> isNetworkReadyProvider = () => false;
        private static Func<string, string> dnsResolverProvider = null;
        private static Func<bool> autoConnectProvider = () => false;

        public static void BindNetworkBridge(Func<bool> isReady, Func<string, string> resolveDns,
            Func<bool> autoConnect = null)
        {
            isNetworkReadyProvider = isReady ?? (() => false);
            dnsResolverProvider = resolveDns;
            autoConnectProvider = autoConnect ?? (() => false);
        }

        public static bool IsNetworkReady()
        {
            try { return isNetworkReadyProvider != null && isNetworkReadyProvider(); }
            catch { return false; }
        }

        public static bool TryEnsureNetworkConnected()
        {
            if (IsNetworkReady())
                return true;
            try
            {
                return autoConnectProvider != null && autoConnectProvider() && IsNetworkReady();
            }
            catch
            {
                return false;
            }
        }

        public static HttpDownloadOptions CreateDefaultOptions(long maxBytes = MaxKernelBytes)
        {
            return new HttpDownloadOptions
            {
                TimeoutMs = 15000,
                MaxRedirects = 5,
                MaxBytes = maxBytes,
                AllowInsecureHttp = false,
                DnsResolver = dnsResolverProvider,
                ExtraTrustedRoot = TestRootCa()
            };
        }

        public const string GitHubReleasesApiUrl =
            "https://api.github.com/repos/dwierzbicki11/ZOnderqOS/releases?per_page=10";
        private const string GitHubDownloadPrefix =
            "https://github.com/dwierzbicki11/ZOnderqOS/releases/download/";
        private const long MaxReleaseListBytes = 1024L * 1024L;

        /// <summary>
        /// Finds the newest GitHub release, pre-releases included, that carries an
        /// update.manifest, and returns its download folder. The API lists releases newest
        /// first, so the first manifest link in the answer wins. What the folder holds is
        /// still checked against the release key; this only chooses where to look.
        /// </summary>
        public static bool TryFindNewestGitHubRelease(HttpDownloadOptions baseOptions, out string baseUrl, out string error)
        {
            baseUrl = null;
            error = string.Empty;
            HttpDownloadOptions opts = CloneOptions(baseOptions, MaxReleaseListBytes);
            HttpDownloadResult dl = HttpStreamClient.DownloadBytes(GitHubReleasesApiUrl, opts, out byte[] body);
            if (!dl.Success || body == null || body.Length == 0)
            {
                error = "release list: " + dl.Error;
                return false;
            }
            baseUrl = FindManifestFolder(Encoding.UTF8.GetString(body));
            if (baseUrl == null)
            {
                error = "no release carries update.manifest";
                return false;
            }
            return true;
        }

        /// <summary>The folder of the first "browser_download_url" ending in /update.manifest.</summary>
        public static string FindManifestFolder(string json)
        {
            const string key = "\"browser_download_url\"";
            const string file = "/update.manifest";
            int at = 0;
            while (json != null && (at = json.IndexOf(key, at, StringComparison.Ordinal)) >= 0)
            {
                at += key.Length;
                int q = at;
                while (q < json.Length && (json[q] == ' ' || json[q] == ':' || json[q] == '\t')) q++;
                if (q >= json.Length || json[q] != '"')
                    continue;
                int end = json.IndexOf('"', q + 1);
                if (end < 0)
                    break;
                string url = json.Substring(q + 1, end - q - 1);
                at = end + 1;
                if (url.EndsWith(file, StringComparison.Ordinal) &&
                    url.StartsWith(GitHubDownloadPrefix, StringComparison.Ordinal) &&
                    url.IndexOf('\\') < 0)
                {
                    string folder = url.Substring(0, url.Length - file.Length);
                    if (folder.Length > GitHubDownloadPrefix.Length &&
                        folder.IndexOf('/', GitHubDownloadPrefix.Length) < 0)
                        return folder;
                }
            }
            return null;
        }

        public static bool CheckRemoteRelease(string baseUrl, string currentVersion, string currentBuild,
            bool forceRefresh, HttpDownloadOptions baseOptions,
            Func<byte[], byte[], bool> signatureVerifier, out OtaCheckResult result)
        {
            result = new OtaCheckResult { BaseUrl = baseUrl ?? string.Empty };

            HttpDownloadOptions opts = CloneOptions(baseOptions, MaxManifestBytes);
            if (!OtaUrlParser.TryParse(baseUrl, opts.AllowInsecureHttp, out _, out string urlErr))
            {
                result.Error = "Invalid OTA URL: " + urlErr;
                return false;
            }

            string manifestUrl = OtaUrlParser.CombineBaseAndRelative(baseUrl, "update.manifest");
            string sigUrl = OtaUrlParser.CombineBaseAndRelative(baseUrl, "update.manifest.sig");

            HttpDownloadResult manifestDl = HttpStreamClient.DownloadBytes(manifestUrl, opts, out byte[] manifestBytes);
            if (!manifestDl.Success || manifestBytes == null || manifestBytes.Length == 0)
            {
                result.Error = "Failed to download OTA update.manifest: " + manifestDl.Error;
                return false;
            }

            HttpDownloadOptions sigOpts = CloneOptions(baseOptions, MaxSignatureBytes);
            HttpDownloadResult sigDl = HttpStreamClient.DownloadBytes(sigUrl, sigOpts, out byte[] rawSigBytes);
            if (!sigDl.Success || rawSigBytes == null || rawSigBytes.Length == 0)
            {
                result.Error = "Failed to download OTA update.manifest.sig: " + sigDl.Error;
                return false;
            }

            byte[] signature = DecodeEd25519Signature(rawSigBytes);
            if (signature == null)
            {
                result.Error = "Malformed OTA Ed25519 signature (expected 64 raw bytes or 128 hex chars).";
                return false;
            }

            Func<byte[], byte[], bool> verifier = signatureVerifier ?? ReleaseSignatureVerifier.VerifyProductionManifest;
            if (!verifier(manifestBytes, signature))
            {
                result.Error = "OTA update rejected: invalid or untrusted Ed25519 release signature.";
                return false;
            }

            string manifestText = Encoding.UTF8.GetString(manifestBytes);
            if (!UpdateManifest.TryParse(manifestText, out UpdateManifest parsed, out string parseErr) || parsed == null)
            {
                result.Error = "Invalid signed OTA manifest: " + parseErr;
                return false;
            }

            if (parsed.UpdateFormat != 2 || !string.Equals(parsed.SignatureAlgorithm, "ED25519", StringComparison.OrdinalIgnoreCase))
            {
                result.Error = "OTA manifest must be format 2 with ED25519 signature.";
                return false;
            }

            if (!string.Equals(parsed.Architecture, KernelBuildInfo.Architecture, StringComparison.OrdinalIgnoreCase))
            {
                result.Error = "OTA package architecture '" + parsed.Architecture +
                               "' does not match running kernel '" + KernelBuildInfo.Architecture + "'.";
                return false;
            }

            bool isNewer = UpdateManager.IsNewerVersion(parsed.Version, parsed.BuildNumber, currentVersion, currentBuild);
            result.Success = true;
            result.UpdateAvailable = isNewer || forceRefresh;
            result.Manifest = parsed;
            result.RawManifestBytes = manifestBytes;
            result.RawSignatureBytes = signature;
            return true;
        }

        public static bool DownloadVerifiedPackageToDirectory(OtaCheckResult check, string stagingDir,
            HttpDownloadOptions baseOptions, Action<int, string> progress,
            out string manifestPathOnDisk, out string error)
        {
            manifestPathOnDisk = string.Empty;
            error = string.Empty;

            if (check == null || !check.Success || check.Manifest == null ||
                check.RawManifestBytes == null || check.RawSignatureBytes == null)
            {
                error = "No verified OTA release metadata available.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(stagingDir))
            {
                error = "Staging directory path is empty.";
                return false;
            }

            UpdateManifest manifest = check.Manifest;
            if (!UpdateManifest.IsSafeRelativePath(manifest.KernelImage) ||
                !UpdateManifest.IsSafeRelativePath(manifest.PayloadDirectory))
            {
                error = "Unsafe kernel or payload path in OTA manifest.";
                return false;
            }

            bool completed = false;
            try
            {
                progress?.Invoke(5, "Preparing OTA staging directory...");
                ResetDirectory(stagingDir);

                // Verify staging volume is writable before starting a multi-MiB download.
                string probePath = Path.Combine(stagingDir, ".ota_probe");
                File.WriteAllText(probePath, "ok");
                File.Delete(probePath);

                string kernelRel = manifest.KernelImage;
                string kernelUrl = OtaUrlParser.CombineBaseAndRelative(check.BaseUrl, kernelRel);
                string kernelDest = Path.Combine(stagingDir, kernelRel);

                progress?.Invoke(10, "Downloading verified kernel (" + kernelRel + ")...");
                HttpDownloadOptions kernelOpts = CloneOptions(baseOptions, MaxKernelBytes);
                int lastReportedPct = 10;
                HttpDownloadResult kernelRes = HttpStreamClient.DownloadToFile(
                    kernelUrl, kernelDest, manifest.KernelSha256, kernelOpts,
                    (received, total) =>
                    {
                        if (total > 0)
                        {
                            int pct = 10 + (int)((received * 65L) / total);
                            if (pct > lastReportedPct && pct <= 75)
                            {
                                lastReportedPct = pct;
                                progress?.Invoke(pct, "Downloading kernel... " + (received / 1024) + " / " + (total / 1024) + " KiB");
                            }
                        }
                    });

                if (!kernelRes.Success)
                {
                    ResetDirectory(stagingDir);
                    error = "Kernel download failed: " + kernelRes.Error;
                    return false;
                }

                if (!BootSlotManager.HasValidElfHeaderFile(kernelDest))
                {
                    ResetDirectory(stagingDir);
                    error = "Downloaded kernel binary is not a valid ELF64 image for this architecture.";
                    return false;
                }

                string payloadRoot = Path.Combine(stagingDir, manifest.PayloadDirectory);
                if (!Directory.Exists(payloadRoot))
                    Directory.CreateDirectory(payloadRoot);

                int fileCount = manifest.Files.Count;
                for (int i = 0; i < fileCount; i++)
                {
                    UpdateFileEntry entry = manifest.Files[i];
                    if (entry == null || !UpdateManifest.IsSafeRelativePath(entry.RelativePath))
                    {
                        ResetDirectory(stagingDir);
                        error = "Manifest contains an unsafe payload file entry.";
                        return false;
                    }

                    int pct = 75 + (fileCount > 0 ? ((i * 20) / fileCount) : 20);
                    progress?.Invoke(pct, "Downloading payload (" + (i + 1) + "/" + fileCount + "): " + entry.RelativePath);

                    string destFile = Path.Combine(payloadRoot, entry.RelativePath);
                    string nestedUrl = OtaUrlParser.CombineBaseAndRelative(
                        check.BaseUrl, manifest.PayloadDirectory + "/" + entry.RelativePath);

                    HttpDownloadOptions fileOpts = CloneOptions(baseOptions,
                        entry.SizeBytes > 0 ? Math.Min(entry.SizeBytes, MaxPayloadFileBytes) : MaxPayloadFileBytes);

                    HttpDownloadResult fileRes = HttpStreamClient.DownloadToFile(
                        nestedUrl, destFile, entry.ExpectedSha256, fileOpts);

                    // GitHub Releases stores assets flat (no subdirectories). Support flat fallback on 404.
                    if (!fileRes.Success && fileRes.StatusCode == 404)
                    {
                        string flatAsset = "payload__" + entry.RelativePath.Replace('/', '_');
                        string flatUrl = OtaUrlParser.CombineBaseAndRelative(check.BaseUrl, flatAsset);
                        fileRes = HttpStreamClient.DownloadToFile(flatUrl, destFile, entry.ExpectedSha256, fileOpts);
                    }

                    if (!fileRes.Success)
                    {
                        ResetDirectory(stagingDir);
                        error = "Payload download failed (" + entry.RelativePath + "): " + fileRes.Error;
                        return false;
                    }

                    if (entry.SizeBytes > 0 && fileRes.BytesReceived != entry.SizeBytes)
                    {
                        ResetDirectory(stagingDir);
                        error = "Payload size mismatch for " + entry.RelativePath +
                                " (expected " + entry.SizeBytes + ", got " + fileRes.BytesReceived + ").";
                        return false;
                    }
                }

                progress?.Invoke(96, "Writing verified OTA manifest and signature...");
                string sigPath = Path.Combine(stagingDir, "update.manifest.sig");
                string manPath = Path.Combine(stagingDir, "update.manifest");
                File.WriteAllBytes(sigPath, check.RawSignatureBytes);
                File.WriteAllBytes(manPath, check.RawManifestBytes);

                manifestPathOnDisk = manPath;
                completed = true;
                progress?.Invoke(100, "OTA update package downloaded and verified.");
                return true;
            }
            catch (Exception ex)
            {
                error = "OTA staging failed: " + ex.Message;
                return false;
            }
            finally
            {
                if (!completed)
                {
                    try { ResetDirectory(stagingDir); } catch { }
                }
            }
        }

        public static bool TryFindNewestGitHubIso(HttpDownloadOptions baseOptions, out string isoUrl, out string error)
        {
            isoUrl = string.Empty;
            error = string.Empty;
            HttpDownloadOptions opts = CloneOptions(baseOptions, MaxReleaseListBytes);
            HttpDownloadResult dl = HttpStreamClient.DownloadBytes(GitHubReleasesApiUrl, opts, out byte[] body);
            if (!dl.Success || body == null || body.Length == 0)
            {
                error = "GitHub releases lookup failed: " + dl.Error;
                return false;
            }

            string found = FindIsoUrl(Encoding.UTF8.GetString(body));
            if (string.IsNullOrEmpty(found))
            {
                error = "No GitHub release carries an .iso asset.";
                return false;
            }

            isoUrl = found;
            return true;
        }

        public static string FindIsoUrl(string json)
        {
            if (string.IsNullOrEmpty(json))
                return string.Empty;

            const string key = "\"browser_download_url\"";
            string fallback = string.Empty;
            int idx = 0;
            while (true)
            {
                int k = json.IndexOf(key, idx, StringComparison.Ordinal);
                if (k < 0)
                    break;
                int colon = json.IndexOf(':', k + key.Length);
                if (colon < 0)
                    break;
                int q1 = json.IndexOf('"', colon + 1);
                if (q1 < 0)
                    break;
                int q2 = json.IndexOf('"', q1 + 1);
                if (q2 < 0)
                    break;
                string url = json.Substring(q1 + 1, q2 - q1 - 1);
                if (url.StartsWith(GitHubDownloadPrefix, StringComparison.Ordinal) &&
                    url.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
                {
#if ARCH_ARM64
                    if (url.IndexOf("arm64", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        url.IndexOf("rpi4", StringComparison.OrdinalIgnoreCase) >= 0)
                        return url;
#else
                    if (url.IndexOf("arm64", StringComparison.OrdinalIgnoreCase) < 0 &&
                        url.IndexOf("rpi4", StringComparison.OrdinalIgnoreCase) < 0)
                        return url;
#endif
                    if (string.IsNullOrEmpty(fallback))
                        fallback = url;
                }
                idx = q2 + 1;
            }
            return fallback;
        }

        public static bool DownloadIsoToFile(
            string isoUrl,
            string destPath,
            HttpDownloadOptions baseOptions,
            Action<int, string> progress,
            out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(isoUrl))
            {
                error = "ISO URL is empty.";
                return false;
            }

            string dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            if (File.Exists(destPath))
            {
                File.Delete(destPath);
            }

            HttpDownloadOptions opts = CloneOptions(baseOptions, MaxIsoBytes);
            if (isoUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                opts.AllowInsecureHttp = true;
            }

            progress?.Invoke(5, "Downloading ISO over network...");
            int lastPct = 5;
            HttpDownloadResult res = HttpStreamClient.DownloadToFile(
                isoUrl, destPath, null, opts,
                (received, total) =>
                {
                    if (total > 0)
                    {
                        int pct = 5 + (int)((received * 50L) / total);
                        if (pct > lastPct && pct <= 55)
                        {
                            lastPct = pct;
                            progress?.Invoke(pct, "Downloading ISO... " + (received / 1024) + " / " + (total / 1024) + " KiB");
                        }
                    }
                });

            if (!res.Success)
            {
                try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                error = "ISO download failed: " + res.Error;
                return false;
            }

            return true;
        }

        private static HttpDownloadOptions CloneOptions(HttpDownloadOptions src, long maxBytes)
        {
            if (src == null)
            {
                return new HttpDownloadOptions { MaxBytes = maxBytes };
            }
            return new HttpDownloadOptions
            {
                TimeoutMs = src.TimeoutMs,
                MaxRedirects = src.MaxRedirects,
                MaxBytes = maxBytes,
                AllowInsecureHttp = src.AllowInsecureHttp,
                DnsResolver = src.DnsResolver,
                ExtraTrustedRoot = src.ExtraTrustedRoot,
                UserAgent = src.UserAgent,
                // A cancel set by the caller (UI stop) must reach every OTA download;
                // dropping it here made updates uncancellable.
                Cancellation = src.Cancellation
            };
        }

        private static byte[] DecodeEd25519Signature(byte[] raw)
        {
            if (raw == null)
                return null;
            if (raw.Length == 64)
                return raw;

            string text = Encoding.ASCII.GetString(raw).Trim();
            if (text.Length == 128)
            {
                try
                {
                    byte[] decoded = Convert.FromHexString(text);
                    return decoded.Length == 64 ? decoded : null;
                }
                catch
                {
                    return null;
                }
            }
            return null;
        }

        private static void ResetDirectory(string dir)
        {
            if (Directory.Exists(dir))
            {
                string[] files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
                for (int i = 0; i < files.Length; i++)
                {
                    try { File.Delete(files[i]); } catch { }
                }
                string[] subdirs = Directory.GetDirectories(dir);
                for (int i = 0; i < subdirs.Length; i++)
                {
                    try { Directory.Delete(subdirs[i], true); } catch { }
                }
            }
            else
            {
                Directory.CreateDirectory(dir);
            }
        }
    }
}
