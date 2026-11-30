using System;
using System.Collections.Generic;
using ZonderqOS.GUI;
using ZonderqOS.SystemCore;

namespace ZonderqOS.Storage
{
    /// <summary>
    /// Centralized filesystem safety policy for ZonderqOS:
    ///   - Path and filename validation + path traversal defense
    ///   - Critical system directory and boot/config file protection
    ///   - Read-only mounted volume tracking
    ///   - Active write-scope reference counting (prevents unsafe unmount mid-write)
    ///
    /// Note: FAT32 is a non-journaling filesystem. Interrupted operations do not
    /// claim hardware-level FAT32 atomicity; instead, callers close file handles
    /// deterministically and clean up partial targets on error or cancellation.
    /// </summary>
    public static class FileStoragePolicy
    {
        public const int MaxPathLength = 260;

        private static readonly string[] ProtectedSystemDirectories =
        {
            "/",
            "/boot",
            "/boot/limine",
            "/boot/slot_a",
            "/boot/slot_b",
            "/etc",
            "/etc/zonderq",
            "/bin",
            "/sbin",
            "/lib",
            "/lib64",
            "/proc",
            "/sys",
            "/dev",
            "/run",
            "/tmp",
            "/usr",
            "/var",
            "/var/log",
            "/mnt",
            "/media",
            "/cdrom"
        };

        private static readonly string[] ProtectedSystemFiles =
        {
            "/boot/ZonderqOS.elf",
            "/boot/slot_a/ZonderqOS.elf",
            "/boot/slot_b/ZonderqOS.elf",
            "/boot/limine/limine.conf",
            "/boot/limine.conf",
            "/limine.conf",
            "/etc/passwd",
            "/etc/shadow",
            "/etc/acl.map",
            "/etc/zonderq/settings.conf"
        };

        private static readonly object StateLock = new object();
        private static readonly List<string> ReadOnlyMountRoots = new List<string>(8);
        private static readonly Dictionary<string, int> ActiveWriteScopes =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            string s = path.Trim().Replace('\\', '/');
            while (s.IndexOf("//", StringComparison.Ordinal) >= 0)
                s = s.Replace("//", "/");

            if (s.Length > 1 && s[s.Length - 1] == '/')
                s = s.TrimEnd('/');

            return s.Length == 0 ? "/" : s;
        }

        /// <summary>
        /// Returns true if the raw path contains any '.' or '..' traversal segment.
        /// </summary>
        public static bool ContainsTraversalSegment(string rawPath)
        {
            if (string.IsNullOrEmpty(rawPath))
                return false;

            int len = rawPath.Length;
            int segStart = 0;
            for (int i = 0; i <= len; i++)
            {
                if (i < len && rawPath[i] != '/' && rawPath[i] != '\\')
                    continue;

                int segLen = i - segStart;
                if (segLen == 1 && rawPath[segStart] == '.')
                    return true;
                if (segLen == 2 && rawPath[segStart] == '.' && rawPath[segStart + 1] == '.')
                    return true;

                segStart = i + 1;
            }

            return false;
        }

        /// <summary>
        /// Validates a single entry name (file or folder) against FAT32 and GUI safety rules.
        /// </summary>
        public static bool ValidateEntryName(string name, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(name))
            {
                error = "Name cannot be empty.";
                return false;
            }

            if (name.Length > 255)
            {
                error = "Name exceeds FAT32 255-character limit.";
                return false;
            }

            if (name == "." || name == "..")
            {
                error = "Path traversal segments '.' and '..' are not allowed as entry names.";
                return false;
            }

            if (name[name.Length - 1] == '.' || name[name.Length - 1] == ' ')
            {
                error = "FAT32 entry names cannot end with a dot or trailing space.";
                return false;
            }

            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c == '/' || c == '\\' || c == ':' || c == '*' || c == '?' ||
                    c == '"' || c == '<' || c == '>' || c == '|')
                {
                    error = "Name contains illegal FAT32 character '" + c + "'.";
                    return false;
                }
                if (char.IsControl(c))
                {
                    error = "Name contains control characters.";
                    return false;
                }
            }

            if (!FileManagerNamePolicy.IsSafeNewEntryName(name))
            {
                error = "Name is reserved or contains disallowed Unicode characters.";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Validates and resolves a path while rejecting traversal segments, control bytes,
        /// illegal FAT32 symbols, and overlong paths.
        /// </summary>
        public static bool ValidateAndNormalizePath(
            string currentPath,
            string rawPath,
            out string normalizedPath,
            out string error)
        {
            normalizedPath = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(rawPath))
            {
                error = "Path cannot be empty.";
                return false;
            }

            if (rawPath.Length > MaxPathLength)
            {
                error = "Path exceeds maximum length (" + MaxPathLength + " chars).";
                return false;
            }

            if (ContainsTraversalSegment(rawPath))
            {
                error = "Path traversal segments ('.' or '..') are rejected.";
                return false;
            }

            for (int i = 0; i < rawPath.Length; i++)
            {
                char c = rawPath[i];
                if (c < ' ' || c == '\u007f')
                {
                    error = "Path contains invalid control characters.";
                    return false;
                }
                if (c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|' || c == ':')
                {
                    error = "Path contains illegal character '" + c + "'.";
                    return false;
                }
            }

            string trimmed = rawPath.Trim().Replace('\\', '/');
            string combined;
            if (trimmed[0] == '/')
            {
                combined = trimmed;
            }
            else
            {
                string baseDir = NormalizePath(string.IsNullOrWhiteSpace(currentPath) ? "/" : currentPath);
                if (baseDir == "/")
                    combined = "/" + trimmed;
                else
                    combined = baseDir + "/" + trimmed;
            }

            string normalized = NormalizePath(combined);
            if (normalized.Length > MaxPathLength)
            {
                error = "Resolved path exceeds maximum length (" + MaxPathLength + " chars).";
                return false;
            }

            if (normalized.Length == 0 || normalized[0] != '/')
            {
                error = "Resolved path must be absolute.";
                return false;
            }

            // Validate every path segment individually.
            if (normalized != "/")
            {
                int start = 1;
                for (int i = 1; i <= normalized.Length; i++)
                {
                    if (i < normalized.Length && normalized[i] != '/')
                        continue;

                    string seg = normalized.Substring(start, i - start);
                    if (!ValidateEntryName(seg, out error))
                        return false;
                    start = i + 1;
                }
            }

            normalizedPath = normalized;
            return true;
        }

        /// <summary>
        /// Returns true if the given path is a critical system directory or boot/config file
        /// that must not be deleted, moved, or renamed.
        /// </summary>
        public static bool IsProtectedSystemPath(string path, out string reason)
        {
            reason = string.Empty;
            string normalized = NormalizePath(path);
            if (string.IsNullOrEmpty(normalized))
            {
                reason = "Invalid empty path.";
                return true;
            }

            for (int i = 0; i < ProtectedSystemDirectories.Length; i++)
            {
                if (string.Equals(normalized, ProtectedSystemDirectories[i], StringComparison.OrdinalIgnoreCase))
                {
                    reason = "Protected critical system directory: " + normalized;
                    return true;
                }
            }

            for (int i = 0; i < ProtectedSystemFiles.Length; i++)
            {
                if (string.Equals(normalized, ProtectedSystemFiles[i], StringComparison.OrdinalIgnoreCase))
                {
                    reason = "Protected critical system file: " + normalized;
                    return true;
                }
            }

            return false;
        }

        public static void RegisterReadOnlyMount(string mountPoint)
        {
            string norm = NormalizePath(mountPoint);
            if (string.IsNullOrEmpty(norm) || norm == "/")
                return;

            lock (StateLock)
            {
                for (int i = 0; i < ReadOnlyMountRoots.Count; i++)
                {
                    if (string.Equals(ReadOnlyMountRoots[i], norm, StringComparison.OrdinalIgnoreCase))
                        return;
                }
                ReadOnlyMountRoots.Add(norm);
            }
        }

        public static void UnregisterReadOnlyMount(string mountPoint)
        {
            string norm = NormalizePath(mountPoint);
            if (string.IsNullOrEmpty(norm))
                return;

            lock (StateLock)
            {
                for (int i = ReadOnlyMountRoots.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(ReadOnlyMountRoots[i], norm, StringComparison.OrdinalIgnoreCase))
                        ReadOnlyMountRoots.RemoveAt(i);
                }
            }
        }

        public static bool IsReadOnlyMountPath(string path)
        {
            string norm = NormalizePath(path);
            if (string.IsNullOrEmpty(norm))
                return false;

            if (VirtualFs.IsReadOnlyPath(norm))
                return true;

            if (string.Equals(norm, "/cdrom", StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith("/cdrom/", StringComparison.OrdinalIgnoreCase))
                return true;

            lock (StateLock)
            {
                for (int i = 0; i < ReadOnlyMountRoots.Count; i++)
                {
                    string root = ReadOnlyMountRoots[i];
                    if (string.Equals(norm, root, StringComparison.OrdinalIgnoreCase) ||
                        norm.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return false;
        }

        public static void BeginWriteScope(string path)
        {
            string key = ResolveMountScopeKey(path);
            lock (StateLock)
            {
                if (ActiveWriteScopes.TryGetValue(key, out int count))
                    ActiveWriteScopes[key] = count + 1;
                else
                    ActiveWriteScopes[key] = 1;
            }
        }

        public static void EndWriteScope(string path)
        {
            string key = ResolveMountScopeKey(path);
            lock (StateLock)
            {
                if (ActiveWriteScopes.TryGetValue(key, out int count))
                {
                    if (count <= 1)
                        ActiveWriteScopes.Remove(key);
                    else
                        ActiveWriteScopes[key] = count - 1;
                }
            }
        }

        public static bool HasActiveWritesOnMount(string mountPoint)
        {
            string norm = NormalizePath(mountPoint);
            if (string.IsNullOrEmpty(norm))
                return false;

            lock (StateLock)
            {
                foreach (var kvp in ActiveWriteScopes)
                {
                    if (kvp.Value <= 0)
                        continue;
                    if (string.Equals(kvp.Key, norm, StringComparison.OrdinalIgnoreCase) ||
                        kvp.Key.StartsWith(norm + "/", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return false;
        }

        private static string ResolveMountScopeKey(string path)
        {
            string norm = NormalizePath(path);
            if (string.IsNullOrEmpty(norm) || norm == "/")
                return "/";

            if (norm.StartsWith("/mnt/", StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith("/media/", StringComparison.OrdinalIgnoreCase))
            {
                int secondSlash = norm.IndexOf('/', 1);
                if (secondSlash > 0)
                {
                    int thirdSlash = norm.IndexOf('/', secondSlash + 1);
                    return thirdSlash > 0 ? norm.Substring(0, thirdSlash) : norm;
                }
            }

            return "/";
        }
    }
}
