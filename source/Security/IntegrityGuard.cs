using System;
using System.Collections.Generic;
using System.IO;

namespace ZonderqOS.Security
{
    public enum IntegrityStatus
    {
        Unknown = 0,
        Match = 1,
        Modified = 2,
        Missing = 3,
        PermissionMismatch = 4
    }

    public sealed class FileIntegrityRecord
    {
        public string Path { get; set; } = string.Empty;
        public string ExpectedHash { get; set; } = string.Empty;
        public string CurrentHash { get; set; } = string.Empty;
        public int ExpectedPerms { get; set; } = 644;
        public int CurrentPerms { get; set; } = 644;
        public IntegrityStatus Status { get; set; } = IntegrityStatus.Unknown;
        public long FileSize { get; set; } = 0;
    }

    public static class IntegrityGuard
    {
        private const string DatabasePath = "/etc/integrity.db";
        private const string DatabaseBackupPath = "/etc/integrity.db.bak";

        private static readonly string[] MonitoredPaths = new string[]
        {
            "/etc/passwd",
            "/etc/shadow",
            "/etc/acl.map",
            "/etc/hostname",
            "/etc/firewall.cfg",
            "/etc/zonderq/settings.conf"
        };

        private static readonly Dictionary<string, FileIntegrityRecord> records =
            new Dictionary<string, FileIntegrityRecord>(StringComparer.OrdinalIgnoreCase);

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
                    if (!Directory.Exists("/etc"))
                        Directory.CreateDirectory("/etc");

                    if (!File.Exists(DatabasePath) && File.Exists(DatabaseBackupPath))
                    {
                        File.Copy(DatabaseBackupPath, DatabasePath, true);
                    }

                    bool createdFreshBaseline = false;
                    if (!File.Exists(DatabasePath))
                    {
                        CreateDefaultBaseline();
                        createdFreshBaseline = true;
                    }
                    else
                    {
                        LoadBaseline();
                    }

                    isInitialized = true;
                    if (!createdFreshBaseline)
                        ScanAll();
                }
                catch (Exception ex)
                {
                    SecurityLogger.LogEvent("WARN", "IntegrityGuard init warning: " + ex.Message);
                }
            }
        }

        private static void CreateDefaultBaseline()
        {
            records.Clear();
            for (int i = 0; i < MonitoredPaths.Length; i++)
            {
                string path = MonitoredPaths[i];
                int expectedPerms = DefaultExpectedPerms(path);
                string hash = string.Empty;
                long size = 0;

                if (File.Exists(path))
                {
                    try
                    {
                        byte[] data = File.ReadAllBytes(path);
                        hash = Crypto.ComputeSha256(data);
                        size = data.Length;
                    }
                    catch (Exception ex)
                    {
                        SecurityLogger.LogEvent("WARN", "IntegrityGuard default baseline skipped unreadable file " + path + ": " + ex.Message);
                    }
                }

                records[path] = new FileIntegrityRecord
                {
                    Path = path,
                    ExpectedHash = hash,
                    CurrentHash = hash,
                    ExpectedPerms = expectedPerms,
                    CurrentPerms = expectedPerms,
                    FileSize = size,
                    Status = string.IsNullOrEmpty(hash) ? IntegrityStatus.Missing : IntegrityStatus.Match
                };
            }

            SaveBaselineLocked();
            SecurityLogger.LogEvent("INFO", "Host integrity baseline created with " + records.Count + " entries.");
        }

        private static void LoadBaseline()
        {
            records.Clear();
            if (!File.Exists(DatabasePath))
                return;

            string[] lines = File.ReadAllLines(DatabasePath);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#"))
                    continue;

                string[] parts = line.Split('|');
                if (parts.Length >= 3)
                {
                    string path = parts[0].Trim();
                    string expectedHash = parts[1].Trim();
                    int perms = 644;
                    int.TryParse(parts[2].Trim(), out perms);

                    records[path] = new FileIntegrityRecord
                    {
                        Path = path,
                        ExpectedHash = expectedHash,
                        ExpectedPerms = perms,
                        Status = IntegrityStatus.Unknown
                    };
                }
            }

            // Ensure all known monitored paths exist in dictionary
            for (int i = 0; i < MonitoredPaths.Length; i++)
            {
                string path = MonitoredPaths[i];
                if (!records.ContainsKey(path))
                {
                    int perms = DefaultExpectedPerms(path);
                    records[path] = new FileIntegrityRecord
                    {
                        Path = path,
                        ExpectedHash = string.Empty,
                        ExpectedPerms = perms,
                        Status = IntegrityStatus.Unknown
                    };
                }
            }
        }

        private static void SaveBaselineLocked()
        {
            try
            {
                using (var sw = new StreamWriter(DatabasePath, false))
                {
                    sw.WriteLine("# ZOnderqOS File Integrity Baseline Database");
                    sw.WriteLine("# Format: Path|ExpectedSha256|ExpectedChmod");
                    foreach (var kvp in records)
                    {
                        sw.WriteLine(kvp.Key + "|" + kvp.Value.ExpectedHash + "|" + kvp.Value.ExpectedPerms);
                    }
                }
                File.Copy(DatabasePath, DatabaseBackupPath, true);
            }
            catch (Exception ex)
            {
                SecurityLogger.LogEvent("ERROR", "Failed to save integrity baseline: " + ex.Message);
            }
        }

        public static void ScanAll()
        {
            // ACL modes are read before _lock is taken: PermissionManager calls
            // RecordManagedWrite while holding its own lock, so taking the two
            // locks in the opposite order here could deadlock.
            Dictionary<string, int> aclModes = ReadAclModes();

            lock (_lock)
            {
                int violations = 0;

                foreach (var kvp in records)
                {
                    FileIntegrityRecord rec = kvp.Value;
                    string path = rec.Path;

                    if (!File.Exists(path))
                    {
                        rec.CurrentHash = string.Empty;
                        rec.FileSize = 0;
                        if (string.IsNullOrEmpty(rec.ExpectedHash))
                        {
                            // Absent in the baseline and still absent (for example
                            // settings.conf before the first save): not tampering.
                            rec.Status = IntegrityStatus.Match;
                            continue;
                        }

                        rec.Status = IntegrityStatus.Missing;
                        violations++;
                        continue;
                    }

                    try
                    {
                        byte[] data = File.ReadAllBytes(path);
                        rec.FileSize = data.Length;
                        rec.CurrentHash = Crypto.ComputeSha256(data);

                        // Check permissions
                        int actualPerms;
                        if (!aclModes.TryGetValue(path, out actualPerms) || actualPerms == 0)
                            actualPerms = 644;
                        rec.CurrentPerms = actualPerms;

                        if (rec.ExpectedPerms != 0 && actualPerms != rec.ExpectedPerms)
                        {
                            rec.Status = IntegrityStatus.PermissionMismatch;
                            violations++;
                            SecurityLogger.LogEvent("WARN", "Permission mismatch on " + path + ": expected " + rec.ExpectedPerms + ", found " + actualPerms);
                        }
                        else if (!string.IsNullOrEmpty(rec.ExpectedHash) && !Crypto.FixedTimeEquals(rec.ExpectedHash, rec.CurrentHash))
                        {
                            rec.Status = IntegrityStatus.Modified;
                            violations++;
                            SecurityLogger.LogEvent("CRITICAL", "Host integrity alert: " + path + " has been modified! Hash mismatch.");
                        }
                        else
                        {
                            rec.Status = IntegrityStatus.Match;
                        }
                    }
                    catch (Exception ex)
                    {
                        rec.Status = IntegrityStatus.Unknown;
                        SecurityLogger.LogEvent("WARN", "Integrity check failed for " + path + ": " + ex.Message);
                    }
                }

                if (violations > 0)
                {
                    SecurityLogger.LogEvent("WARN", "Integrity scan detected " + violations + " file status violation(s).");
                }
            }
        }

        public static void UpdateBaseline()
        {
            Dictionary<string, int> aclModes = ReadAclModes();

            lock (_lock)
            {
                foreach (var kvp in records)
                {
                    FileIntegrityRecord rec = kvp.Value;
                    string path = rec.Path;

                    if (File.Exists(path))
                    {
                        try
                        {
                            byte[] data = File.ReadAllBytes(path);
                            rec.ExpectedHash = Crypto.ComputeSha256(data);
                            rec.CurrentHash = rec.ExpectedHash;
                            rec.FileSize = data.Length;
                            int perms;
                            if (aclModes.TryGetValue(path, out perms) && perms != 0)
                                rec.ExpectedPerms = perms;
                            rec.CurrentPerms = rec.ExpectedPerms;
                            rec.Status = IntegrityStatus.Match;
                        }
                        catch (Exception ex)
                    {
                        SecurityLogger.LogEvent("WARN", "IntegrityGuard default baseline skipped unreadable file " + path + ": " + ex.Message);
                    }
                    }
                    else
                    {
                        rec.ExpectedHash = string.Empty;
                        rec.CurrentHash = string.Empty;
                        rec.Status = IntegrityStatus.Missing;
                    }
                }

                SaveBaselineLocked();
                SecurityLogger.LogEvent("INFO", "Integrity baseline re-calculated by user " + SecurityContext.CurrentUser);
            }
        }

        /// <summary>
        /// SHA-256 of a monitored file as it is on disk right before a managed
        /// write ("" when absent, null when unreadable). Pass the result to
        /// <see cref="RecordManagedWrite"/> once the write has finished.
        /// </summary>
        public static string CaptureBeforeManagedWrite(string path)
        {
            if (!IsMonitoredPath(path))
                return null;

            try
            {
                return File.Exists(path) ? Crypto.ComputeSha256(File.ReadAllBytes(path)) : string.Empty;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Moves the baseline of one monitored file to the content a system
        /// component has just written, so legitimate account, ACL, settings,
        /// hostname and firewall changes stop raising integrity alerts.
        /// The baseline only moves when the file matched it before the write;
        /// earlier tampering is never laundered by a later legitimate save.
        /// </summary>
        public static void RecordManagedWrite(string path, string hashBeforeWrite, int expectedPerms)
        {
            if (!IsMonitoredPath(path))
                return;

            string newHash;
            long size;
            try
            {
                if (File.Exists(path))
                {
                    byte[] data = File.ReadAllBytes(path);
                    newHash = Crypto.ComputeSha256(data);
                    size = data.Length;
                }
                else
                {
                    newHash = string.Empty;
                    size = 0;
                }
            }
            catch (Exception ex)
            {
                SecurityLogger.LogEvent("WARN", "IntegrityGuard could not hash managed write of " + path + ": " + ex.Message);
                return;
            }

            lock (_lock)
            {
                try
                {
                    bool createdFresh;
                    if (!EnsureBaselineLoadedLocked(out createdFresh))
                        return;

                    // A baseline created just now already hashed the file as
                    // this write left it, so there is nothing to compare against.
                    if (createdFresh)
                        return;

                    FileIntegrityRecord rec;
                    if (!records.TryGetValue(path, out rec))
                        return;

                    if (!ShouldAdoptManagedWrite(rec.ExpectedHash, hashBeforeWrite))
                    {
                        SecurityLogger.LogEvent("CRITICAL", "Host integrity alert: " + path +
                            " did not match its baseline before a managed write; baseline left unchanged.");
                        return;
                    }

                    rec.ExpectedHash = newHash;
                    rec.CurrentHash = newHash;
                    rec.FileSize = size;
                    if (IsValidPermsMode(expectedPerms))
                    {
                        rec.ExpectedPerms = expectedPerms;
                        rec.CurrentPerms = expectedPerms;
                    }
                    rec.Status = IntegrityStatus.Match;
                    SaveBaselineLocked();
                }
                catch (Exception ex)
                {
                    SecurityLogger.LogEvent("WARN", "IntegrityGuard managed write bookkeeping failed for " + path + ": " + ex.Message);
                }
            }
        }

        /// <summary>
        /// A managed write may move the baseline only when the pre-write content
        /// is known and equals the baseline. An empty baseline means the file was
        /// absent when the baseline was taken, so there is nothing to protect yet.
        /// </summary>
        public static bool ShouldAdoptManagedWrite(string baselineHash, string hashBeforeWrite)
        {
            if (hashBeforeWrite == null)
                return false;
            if (string.IsNullOrEmpty(baselineHash))
                return true;
            return Crypto.FixedTimeEquals(baselineHash, hashBeforeWrite);
        }

        private static bool EnsureBaselineLoadedLocked(out bool createdFresh)
        {
            createdFresh = false;
            if (records.Count > 0)
                return true;

            if (!Directory.Exists("/etc"))
                Directory.CreateDirectory("/etc");
            if (!File.Exists(DatabasePath) && File.Exists(DatabaseBackupPath))
                File.Copy(DatabaseBackupPath, DatabasePath, true);

            if (File.Exists(DatabasePath))
            {
                LoadBaseline();
            }
            else
            {
                CreateDefaultBaseline();
                createdFresh = true;
            }

            return records.Count > 0;
        }

        private static bool IsMonitoredPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;
            for (int i = 0; i < MonitoredPaths.Length; i++)
            {
                if (string.Equals(MonitoredPaths[i], path, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static int DefaultExpectedPerms(string path)
        {
            return (path == "/etc/shadow" || path == "/etc/acl.map" ||
                    path == "/etc/firewall.cfg" || path == "/etc/zonderq/settings.conf") ? 600 : 644;
        }

        private static bool IsValidPermsMode(int mode)
        {
            return mode >= 0 && mode <= 777 &&
                mode % 10 <= 7 && (mode / 10) % 10 <= 7 && (mode / 100) % 10 <= 7;
        }

        private static Dictionary<string, int> ReadAclModes()
        {
            List<string> paths;
            lock (_lock)
            {
                paths = new List<string>(records.Keys);
            }

            var modes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < paths.Count; i++)
            {
                try
                {
                    modes[paths[i]] = PermissionManager.GetPermission(paths[i]).Perms;
                }
                catch
                {
                }
            }
            return modes;
        }

        public static List<FileIntegrityRecord> GetRecords()
        {
            lock (_lock)
            {
                var list = new List<FileIntegrityRecord>(records.Count);
                foreach (var r in records.Values)
                {
                    list.Add(new FileIntegrityRecord
                    {
                        Path = r.Path,
                        ExpectedHash = r.ExpectedHash,
                        CurrentHash = r.CurrentHash,
                        ExpectedPerms = r.ExpectedPerms,
                        CurrentPerms = r.CurrentPerms,
                        Status = r.Status,
                        FileSize = r.FileSize
                    });
                }
                return list;
            }
        }

        public static void GetReportSummary(out int total, out int passed, out int modified, out int missing, out int permIssues)
        {
            lock (_lock)
            {
                total = records.Count;
                passed = 0;
                modified = 0;
                missing = 0;
                permIssues = 0;

                foreach (var r in records.Values)
                {
                    switch (r.Status)
                    {
                        case IntegrityStatus.Match: passed++; break;
                        case IntegrityStatus.Modified: modified++; break;
                        case IntegrityStatus.Missing: missing++; break;
                        case IntegrityStatus.PermissionMismatch: permIssues++; break;
                    }
                }
            }
        }

        public static bool VerifyPackagePayload(byte[] packageBytes, string expectedSha256, out string actualSha256)
        {
            actualSha256 = string.Empty;
            if (packageBytes == null || packageBytes.Length == 0 || string.IsNullOrWhiteSpace(expectedSha256))
                return false;

            string expectedTrimmed = expectedSha256.Trim();
            if (expectedTrimmed.Length != 64)
                return false;

            actualSha256 = Crypto.ComputeSha256(packageBytes);
            return Crypto.FixedTimeEquals(actualSha256, expectedTrimmed.ToUpperInvariant());
        }
    }
}
