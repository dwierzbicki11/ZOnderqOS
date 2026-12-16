using System;
using System.IO;

namespace ZonderqOS
{
    public static class UserManager
    {
        private struct CachedShadowEntry
        {
            public string Username;
            public int Iterations;
            public string Salt;
            public string Hash;
            public bool IsV2;
            public string LegacyRaw;
            public bool Active;
        }

        private const int MaxCachedCredentials = 32;
        private static readonly object DatabaseSync = new object();
        private static readonly object CredentialCacheSync = new object();
        private static readonly CachedShadowEntry[] CredentialCache = new CachedShadowEntry[MaxCachedCredentials];
        private static int cachedCredentialCount;
        private static bool credentialCacheLoaded;
        private static bool credentialCacheTruncated;
        private static bool initialRootSetupChecked;
        private static bool initialRootSetupRequired;

        private const string CredentialVersion = "v2";
        private static readonly string PasswdPath = @"/etc/passwd";
        private static readonly string ShadowPath = @"/etc/shadow";

        public static void Initialize()
        {
            lock (DatabaseSync)
            {
                try
                {
                    if (!Directory.Exists("/etc"))
                        Directory.CreateDirectory("/etc");

                    // Power loss between the .bak rename and the commit of a
                    // replacement leaves only the backup: restore it before the
                    // missing-file checks below can re-create factory defaults.
                    // A leftover .new file is never trusted.
                    ShadowFileTransaction.RecoverMissingPrimary(PasswdPath);
                    ShadowFileTransaction.RecoverMissingPrimary(ShadowPath);

                    // Never overwrite an existing account database just because its companion
                    // file is missing. Each database is initialized independently.
                    if (!File.Exists(PasswdPath))
                    {
                        File.WriteAllText(PasswdPath, "root:x:0:/root\n");
                        // Pre-write content was "absent": the baseline only adopts
                        // this if it also recorded the file as absent.
                        ZonderqOS.Security.IntegrityGuard.RecordManagedWrite(PasswdPath, string.Empty, 644);
                    }

                    if (!File.Exists(ShadowPath))
                    {
                        File.WriteAllText(ShadowPath, "root:" + BuildCredential("root") + "\n");
                        ZonderqOS.Security.IntegrityGuard.RecordManagedWrite(ShadowPath, string.Empty, 600);
                    }

                    InvalidateCredentialCache();
                }
                catch (Exception ex)
                {
                    WriteMessage.WriteError("UserManager init failed: " + ex.Message, "AUTH");
                }
            }
        }

        public static bool RequiresInitialRootPasswordSetup()
        {
            try
            {
                lock (CredentialCacheSync)
                {
                    if (initialRootSetupChecked)
                        return initialRootSetupRequired;
                }

                bool required = UserExists("root") && ValidateCredentials("root", "root");
                lock (CredentialCacheSync)
                {
                    initialRootSetupRequired = required;
                    initialRootSetupChecked = true;
                }
                return required;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Replaces the factory root/root credential before any interactive session exists.
        /// This path is intentionally valid only while the default credential is still active.
        /// </summary>
        public static bool CompleteInitialRootPasswordSetup(string newPassword)
        {
            string reason;
            if (!PasswordPolicy.Validate(newPassword, out reason))
                return false;

            lock (DatabaseSync)
            {
                if (!RequiresInitialRootPasswordSetup())
                    return false;

                if (!RewritePasswordEntry("root", newPassword))
                    return false;
            }

            AuthenticationGuard.Reset("root");
            SecurityLogger.LogEvent("INFO", "Initial root credential was replaced during secure setup.");
            return true;
        }

        private static bool IsValidUsername(string username)
        {
            if (string.IsNullOrEmpty(username) || username.Length > 32)
                return false;

            for (int i = 0; i < username.Length; i++)
            {
                char c = username[i];
                if (!((c >= 'a' && c <= 'z') ||
                      (c >= 'A' && c <= 'Z') ||
                      (c >= '0' && c <= '9') ||
                      c == '_' || c == '-'))
                {
                    return false;
                }
            }

            return true;
        }

        public static bool UserExists(string username)
        {
            if (!IsValidUsername(username))
                return false;

            lock (DatabaseSync)
            {
                try
                {
                    if (!File.Exists(PasswdPath))
                        return false;

                    string[] lines = File.ReadAllLines(PasswdPath);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string line = lines[i];
                        int separator = string.IsNullOrEmpty(line) ? -1 : line.IndexOf(':');
                        if (separator > 0 && line.Substring(0, separator) == username)
                            return true;
                    }
                }
                catch (Exception ex)
                {
                    SecurityLogger.LogEvent("ERR", "Passwd file read error: " + ex.Message);
                }
            }

            return false;
        }

        public static bool ValidateCredentials(string username, string password)
        {
            if (!IsValidUsername(username) || password == null)
                return false;

            lock (DatabaseSync)
            {
                try
                {
                    CachedShadowEntry cached;
                    bool overflowed;
                    if (TryGetCachedShadowEntry(username, out cached, out overflowed))
                    {
                        if (cached.IsV2)
                        {
                            string computed = Crypto.HashPasswordV2(password, cached.Salt, cached.Iterations);
                            bool ok = Crypto.FixedTimeHexEquals(cached.Hash, computed);
                            computed = null;
                            return ok;
                        }

                        bool legacyMatch;
                        bool validCached = VerifyCredential(password, cached.LegacyRaw, out legacyMatch);
                        if (!validCached)
                            return false;
                        if (legacyMatch)
                            TryUpgradeLegacyCredential(username, password);
                        return true;
                    }

                    if (!overflowed)
                        return false;

                    if (!File.Exists(ShadowPath))
                        return false;

                    string[] lines = File.ReadAllLines(ShadowPath);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string line = lines[i];
                        int separator = string.IsNullOrEmpty(line) ? -1 : line.IndexOf(':');
                        if (separator <= 0 || line.Substring(0, separator) != username)
                            continue;

                        string credential = line.Substring(separator + 1);
                        bool legacy;
                        bool valid = VerifyCredential(password, credential, out legacy);
                        if (!valid)
                            return false;

                        // Existing installations used salt$FNV. A successful authentication is
                        // the only moment we know the original password, so transparently replace
                        // that legacy entry with the versioned PBKDF2-HMAC-SHA256 representation.
                        if (legacy)
                            TryUpgradeLegacyCredential(username, password);
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    SecurityLogger.LogEvent("ERR", "Shadow file read error: " + ex.Message);
                }
            }

            return false;
        }

        /// <summary>
        /// Zero-allocation credential verification used by LockScreen unlock paths.
        /// Validates directly from cached struct credentials and a caller char[] buffer.
        /// </summary>
        internal static bool ValidateCredentialsChars(string username, char[] passwordChars, int passwordLength)
        {
            if (!IsValidUsername(username) || passwordChars == null ||
                passwordLength < 0 || passwordLength > passwordChars.Length)
                return false;

            lock (DatabaseSync)
            {
                try
                {
                    CachedShadowEntry cached;
                    bool overflowed;
                    if (TryGetCachedShadowEntry(username, out cached, out overflowed))
                    {
                        if (cached.IsV2)
                        {
                            return Crypto.VerifyPasswordV2(
                                passwordChars, passwordLength,
                                cached.Salt, cached.Iterations, cached.Hash);
                        }

                        string fallbackPass = new string(passwordChars, 0, passwordLength);
                        bool legacyMatch;
                        bool validCached = VerifyCredential(fallbackPass, cached.LegacyRaw, out legacyMatch);
                        if (validCached && legacyMatch)
                            TryUpgradeLegacyCredential(username, fallbackPass);
                        fallbackPass = null;
                        return validCached;
                    }

                    if (!overflowed)
                        return false;

                    string overflowPass = new string(passwordChars, 0, passwordLength);
                    bool fallbackOk = ValidateCredentials(username, overflowPass);
                    overflowPass = null;
                    return fallbackOk;
                }
                catch (Exception ex)
                {
                    SecurityLogger.LogEvent("ERR", "Shadow verification error: " + ex.Message);
                    return false;
                }
            }
        }

        private static void InvalidateCredentialCache()
        {
            lock (CredentialCacheSync)
            {
                for (int i = 0; i < CredentialCache.Length; i++)
                    CredentialCache[i] = default(CachedShadowEntry);
                cachedCredentialCount = 0;
                credentialCacheLoaded = false;
                credentialCacheTruncated = false;
                initialRootSetupChecked = false;
                initialRootSetupRequired = false;
            }
        }

        private static bool TryGetCachedShadowEntry(string username, out CachedShadowEntry entry, out bool overflowed)
        {
            entry = default(CachedShadowEntry);
            lock (CredentialCacheSync)
            {
                if (!credentialCacheLoaded)
                    LoadCredentialCacheLocked();

                for (int i = 0; i < cachedCredentialCount; i++)
                {
                    if (CredentialCache[i].Active &&
                        string.Equals(CredentialCache[i].Username, username, StringComparison.Ordinal))
                    {
                        entry = CredentialCache[i];
                        overflowed = false;
                        return true;
                    }
                }

                overflowed = credentialCacheTruncated;
                return false;
            }
        }

        private static void LoadCredentialCacheLocked()
        {
            for (int i = 0; i < CredentialCache.Length; i++)
                CredentialCache[i] = default(CachedShadowEntry);
            cachedCredentialCount = 0;
            credentialCacheTruncated = false;

            if (!File.Exists(ShadowPath))
            {
                credentialCacheLoaded = true;
                return;
            }

            string[] lines = File.ReadAllLines(ShadowPath);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                int separator = string.IsNullOrEmpty(line) ? -1 : line.IndexOf(':');
                if (separator <= 0 || separator >= line.Length - 1)
                    continue;

                if (cachedCredentialCount >= MaxCachedCredentials)
                {
                    credentialCacheTruncated = true;
                    break;
                }

                string user = line.Substring(0, separator);
                string credential = line.Substring(separator + 1);
                CachedShadowEntry item = new CachedShadowEntry
                {
                    Username = user,
                    Active = true
                };

                if (credential.StartsWith(CredentialVersion + "$", StringComparison.Ordinal))
                {
                    string[] parts = credential.Split('$');
                    int iterations;
                    if (parts.Length == 4 && parts[0] == CredentialVersion &&
                        !string.IsNullOrEmpty(parts[2]) && !string.IsNullOrEmpty(parts[3]) &&
                        Int32.TryParse(parts[1], out iterations) && iterations >= 1 && iterations <= 1000000)
                    {
                        item.IsV2 = true;
                        item.Iterations = iterations;
                        item.Salt = parts[2];
                        item.Hash = parts[3];
                    }
                    else
                    {
                        item.LegacyRaw = credential;
                    }
                }
                else
                {
                    item.LegacyRaw = credential;
                }

                CredentialCache[cachedCredentialCount++] = item;
            }

            credentialCacheLoaded = true;
        }

        public static bool TryStartSession(string username, string password)
        {
            if (!ValidateCredentials(username, password))
            {
                SecurityLogger.LogEvent("WARN", "Failed login attempt for '" + (username ?? "?") + "'.");
                return false;
            }

            int uid;
            string home;
            if (!TryGetUserInfo(username, out uid, out home))
            {
                SecurityLogger.LogEvent("ERR", "Authenticated user '" + username + "' is missing from passwd database.");
                return false;
            }

            SecurityContext.SetAuthenticated(username, home, uid);
            EnvironmentManager.Set("USER", username);
            EnvironmentManager.Set("HOME", home);
            UserProfileManager.EnsureProfile(username, home);
            UserProfileManager.RememberLastUser(username);
            SessionManager.BeginSession();
            SecurityLogger.LogEvent("INFO", "User '" + username + "' logged in.");
            return true;
        }

        internal static bool ActivateSession(string username)
        {
            int uid;
            string home;
            if (!TryGetUserInfo(username, out uid, out home))
                return false;

            SecurityContext.SetAuthenticated(username, home, uid);
            EnvironmentManager.Set("USER", username);
            EnvironmentManager.Set("HOME", home);
            UserProfileManager.EnsureProfile(username, home);
            UserProfileManager.RememberLastUser(username);
            SessionManager.BeginSession();
            return true;
        }

        public static void PrepareLogin()
        {
            SessionManager.EndSession();
            SecurityContext.EnterLoginState();
            EnvironmentManager.Set("USER", string.Empty);
            EnvironmentManager.Set("HOME", "/");
        }

        public static void EndSession()
        {
            string user = SecurityContext.CurrentUser;
            if (SecurityContext.IsAuthenticated)
                SecurityLogger.LogEvent("INFO", "User '" + user + "' logged out.");

            SecurityLogger.Flush();
            SystemLogger.Flush();
            PrepareLogin();
        }

        public static bool TryGetUserInfo(string username, out int uid, out string home)
        {
            uid = -1;
            home = "/";
            if (!IsValidUsername(username))
                return false;

            lock (DatabaseSync)
            {
                try
                {
                    if (!File.Exists(PasswdPath))
                        return false;

                    string[] lines = File.ReadAllLines(PasswdPath);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string[] parts = lines[i].Split(':');
                        if (parts.Length < 4 || parts[0] != username)
                            continue;

                        int parsedUid;
                        if (!Int32.TryParse(parts[2], out parsedUid))
                            return false;

                        uid = parsedUid;
                        home = string.IsNullOrEmpty(parts[3]) ? "/" : parts[3];
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    SecurityLogger.LogEvent("ERR", "User info lookup failed: " + ex.Message);
                }
            }

            return false;
        }

        public static bool CreateUser(string username, string password)
        {
            string passwordError;
            if (!SecurityContext.IsAuthenticated || SecurityContext.CurrentUid != 0 ||
                !IsValidUsername(username) || !PasswordPolicy.Validate(password, out passwordError))
            {
                return false;
            }

            try
            {
                string homeDir = "/home/" + username;
                lock (DatabaseSync)
                {
                    if (UserExists(username))
                        return false;

                    int uid = FindNextUid();
                    if (uid < 1000)
                        return false;

                    string credential = BuildCredential(password);
                    if (string.IsNullOrEmpty(credential))
                        return false;

                    if (!File.Exists(PasswdPath) || !File.Exists(ShadowPath))
                        return false;

                    string passwdEntry = username + ":x:" + uid + ":" + homeDir;
                    string shadowEntry = username + ":" + credential;
                    string passwdBefore = ZonderqOS.Security.IntegrityGuard.CaptureBeforeManagedWrite(PasswdPath);
                    string shadowBefore = ZonderqOS.Security.IntegrityGuard.CaptureBeforeManagedWrite(ShadowPath);

                    // Neither committed database is overwritten in place. Shadow
                    // is published before passwd, so a power cut between the two
                    // commits leaves a non-loginable orphan, never a passwd-only
                    // account. Ordinary IO errors roll shadow back.
                    try
                    {
                        AccountFileTransaction.AppendAccount(
                            PasswdPath, ShadowPath, username, passwdEntry, shadowEntry,
                            (path, mode) => PermissionManager.SetPermission(path, "root", mode));

                        PermissionManager.SetPermission(ShadowPath, "root", 600);
                        PermissionManager.SetPermission(PasswdPath, "root", 644);
                    }
                    finally
                    {
                        InvalidateCredentialCache();
                        RemoveStagingPermissions(PasswdPath);
                        RemoveStagingPermissions(ShadowPath);
                        // Runs on rollback too: the baseline follows whatever this
                        // transaction left on disk.
                        ZonderqOS.Security.IntegrityGuard.RecordManagedWrite(ShadowPath, shadowBefore, 600);
                        ZonderqOS.Security.IntegrityGuard.RecordManagedWrite(PasswdPath, passwdBefore, 644);
                    }
                }

                if (!Directory.Exists(homeDir))
                    Directory.CreateDirectory(homeDir);
                UserProfileManager.EnsureProfile(username, homeDir);
                SecurityLogger.LogEvent("INFO", "Local user '" + username + "' created by '" +
                    SecurityContext.CurrentUser + "'.");
                return true;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError("CreateUser exception: " + ex.Message, "AUTH");
                return false;
            }
        }

        /// <summary>
        /// Changes a local account password only after authenticating the current session.
        /// A normal user may change only their own password. Root may reset another account,
        /// but must still confirm the root password before /etc/shadow is rewritten.
        /// </summary>
        public static bool ChangePassword(string username, string authorizationPassword, string newPassword)
        {
            string passwordError;
            if (!SecurityContext.IsAuthenticated || !IsValidUsername(username) ||
                authorizationPassword == null || !PasswordPolicy.Validate(newPassword, out passwordError))
            {
                return false;
            }

            string actor = SecurityContext.CurrentUser;
            if (!IsValidUsername(actor))
                return false;

            bool ownAccount = actor == username;
            bool rootReset = SecurityContext.CurrentUid == 0 && actor == "root";
            if (!ownAccount && !rootReset)
            {
                SecurityLogger.LogEvent("WARN", "User '" + actor + "' attempted to change password for '" +
                    username + "'.");
                return false;
            }

            lock (DatabaseSync)
            {
                if (!ValidateCredentials(actor, authorizationPassword))
                {
                    SecurityLogger.LogEvent("WARN", "Password change authorization failed for '" + actor + "'.");
                    return false;
                }

                if (!RewritePasswordEntry(username, newPassword))
                    return false;
            }

            AuthenticationGuard.Reset(username);
            SecurityLogger.LogEvent("INFO", "Password changed for '" + username + "' by '" + actor + "'.");
            return true;
        }

        public static string GetHomeDirectory(string username)
        {
            int uid;
            string home;
            return TryGetUserInfo(username, out uid, out home) ? home : "/root";
        }

        private static bool VerifyCredential(string password, string credential, out bool legacy)
        {
            legacy = false;
            if (string.IsNullOrEmpty(credential))
                return false;

            if (credential.StartsWith(CredentialVersion + "$", StringComparison.Ordinal))
            {
                string[] parts = credential.Split('$');
                if (parts.Length != 4 || parts[0] != CredentialVersion ||
                    string.IsNullOrEmpty(parts[2]) || string.IsNullOrEmpty(parts[3]))
                {
                    return false;
                }

                int iterations;
                if (!Int32.TryParse(parts[1], out iterations) || iterations < 1 || iterations > 1000000)
                    return false;

                string computed = Crypto.HashPasswordV2(password, parts[2], iterations);
                bool ok = Crypto.FixedTimeHexEquals(parts[3], computed);
                computed = null;
                return ok;
            }

            int saltSeparator = credential.IndexOf('$');
            if (saltSeparator <= 0 || saltSeparator >= credential.Length - 1 ||
                credential.IndexOf('$', saltSeparator + 1) >= 0)
            {
                return false;
            }

            string salt = credential.Substring(0, saltSeparator);
            string storedHash = credential.Substring(saltSeparator + 1);
            string legacyHash = Crypto.HashPassword(password, salt);
            bool valid = Crypto.FixedTimeHexEquals(storedHash, legacyHash);
            legacyHash = null;
            legacy = valid;
            return valid;
        }

        private static string BuildCredential(string password)
        {
            string salt = Crypto.GenerateSalt();
            string hash = Crypto.HashPasswordV2(password, salt, Crypto.PasswordHashIterations);
            if (string.IsNullOrEmpty(hash))
                return null;

            return CredentialVersion + "$" + Crypto.PasswordHashIterations + "$" + salt + "$" + hash;
        }

        private static void TryUpgradeLegacyCredential(string username, string password)
        {
            try
            {
                string credential = BuildCredential(password);
                if (!string.IsNullOrEmpty(credential) && ReplaceShadowCredential(username, credential))
                    SecurityLogger.LogEvent("INFO", "Credential hash upgraded for local user '" + username + "'.");
            }
            catch (Exception ex)
            {
                // Authentication remains valid even if migration cannot be persisted. The
                // next successful login can retry the upgrade instead of locking the user out.
                SecurityLogger.LogEvent("WARN", "Credential upgrade failed for '" + username + "': " + ex.Message);
            }
        }

        private static bool RewritePasswordEntry(string username, string newPassword)
        {
            try
            {
                string credential = BuildCredential(newPassword);
                if (string.IsNullOrEmpty(credential))
                    return false;
                return ReplaceShadowCredential(username, credential);
            }
            catch (Exception ex)
            {
                SecurityLogger.LogEvent("ERR", "Password database update failed for '" + username + "': " + ex.Message);
                return false;
            }
        }

        private static bool ReplaceShadowCredential(string username, string credential)
        {
            lock (DatabaseSync)
            {
                if (!File.Exists(ShadowPath))
                    return false;

                string[] lines = File.ReadAllLines(ShadowPath);
                int entryIndex = -1;
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    int separator = string.IsNullOrEmpty(line) ? -1 : line.IndexOf(':');
                    if (separator <= 0)
                        continue;

                    if (line.Substring(0, separator) == username)
                    {
                        entryIndex = i;
                        break;
                    }
                }

                if (entryIndex < 0)
                    return false;

                lines[entryIndex] = username + ":" + credential;
                string shadowBefore = ZonderqOS.Security.IntegrityGuard.CaptureBeforeManagedWrite(ShadowPath);
                try
                {
                    // Stage, back up and commit: the old hashes stay readable
                    // until the complete replacement exists.
                    ShadowFileTransaction.Replace(ShadowPath, lines,
                        path => PermissionManager.SetPermission(path, "root", 600));
                    PermissionManager.SetPermission(ShadowPath, "root", 600);
                    return true;
                }
                finally
                {
                    InvalidateCredentialCache();
                    RemoveStagingPermissions(ShadowPath);
                    ZonderqOS.Security.IntegrityGuard.RecordManagedWrite(ShadowPath, shadowBefore, 600);
                }
            }
        }

        // Temporary .new/.bak ACL records must not accumulate in /etc/acl.map.
        // A surviving .bak keeps its root-only entry until boot recovery.
        private static void RemoveStagingPermissions(string path)
        {
            PermissionManager.RemovePermission(path + ".new");
            if (!File.Exists(path + ".bak"))
                PermissionManager.RemovePermission(path + ".bak");
        }

        private static int FindNextUid()
        {
            int nextUid = 1000;
            lock (DatabaseSync)
            {
                try
                {
                    if (!File.Exists(PasswdPath))
                        return nextUid;

                    string[] lines = File.ReadAllLines(PasswdPath);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string[] parts = lines[i].Split(':');
                        if (parts.Length < 3)
                            continue;

                        int uid;
                        if (!Int32.TryParse(parts[2], out uid) || uid < 1000)
                            continue;

                        if (uid >= nextUid)
                        {
                            if (uid == Int32.MaxValue)
                                return -1;
                            nextUid = uid + 1;
                        }
                    }
                }
                catch
                {
                    return -1;
                }
            }

            return nextUid;
        }
    }
}
