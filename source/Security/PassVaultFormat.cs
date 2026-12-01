#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ZonderqOS
{
    /// <summary>One decrypted PassVault record.</summary>
    public struct PassVaultEntry
    {
        public string Title;
        public string Username;
        public string Password;
        public string Category;
        public string Notes;
    }

    public enum PassVaultOpenStatus
    {
        Success,
        WrongSecret,
        IntegrityFailure,
        Corrupted,
        UnsupportedVersion
    }

    public enum PassVaultSaveStatus
    {
        Success,
        EncodeFailed,
        WriteFailed,
        VerifyFailed,
        CommitFailed
    }

    public struct PassVaultSaveResult
    {
        public PassVaultSaveStatus Status;
        public string Message;
        public bool Succeeded => Status == PassVaultSaveStatus.Success;

        internal static PassVaultSaveResult Fail(PassVaultSaveStatus status, string message)
        {
            return new PassVaultSaveResult { Status = status, Message = message };
        }
    }

    /// <summary>
    /// File operations used by <see cref="PassVaultStore"/>. Abstracted so host-side
    /// tests can inject write failures, missing permissions and interrupted commits.
    /// </summary>
    public interface IPassVaultFileSystem
    {
        bool Exists(string path);
        string[] ReadAllLines(string path);
        void WriteAllLines(string path, string[] lines);
        void Move(string source, string destination);
        void Delete(string path);
        void EnsureParentDirectory(string path);
    }

    public sealed class PassVaultDiskFileSystem : IPassVaultFileSystem
    {
        public static readonly PassVaultDiskFileSystem Instance = new PassVaultDiskFileSystem();

        public bool Exists(string path) => File.Exists(path);

        public string[] ReadAllLines(string path) => File.ReadAllLines(path);

        public void WriteAllLines(string path, string[] lines)
        {
            using (var sw = new StreamWriter(path, false))
            {
                for (int i = 0; i < lines.Length; i++)
                    sw.WriteLine(lines[i]);
            }
        }

        public void Move(string source, string destination) => File.Move(source, destination);

        public void Delete(string path) => File.Delete(path);

        public void EnsureParentDirectory(string path)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
        }
    }

    /// <summary>
    /// PassVault on-disk formats v2/v3 (read-only, legacy) and v4 (read/write).
    /// The cipher constructions are unchanged from earlier releases so existing
    /// vaults stay readable; the AEAD-based v5 format is tracked separately.
    /// </summary>
    public static class PassVaultFormat
    {
        public const string HeaderV2 = "ZONDERQ_VAULT_v2";
        public const string HeaderV3 = "ZONDERQ_VAULT_v3";
        public const string HeaderV4 = "ZONDERQ_VAULT_v4";

        /// <summary>Iterations are part of the v4 format; changing them breaks existing vaults.</summary>
        public const int V4PbkdfIterations = Crypto.PasswordHashIterations;

        public const int MinNewSecretLength = 8;
        public const int MaxSecretLength = 64;

        private const string FallbackSalt = "ZONDERQ_VAULT_SECURE_SALT_2026";

        public const string PasswordAlphabet =
            "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789!@#$%&*+=-_?";

        public static bool IsSupportedHeader(string header)
        {
            return header == HeaderV4 || header == HeaderV3 || header == HeaderV2;
        }

        /// <summary>Reads only the version line; never needs the secret.</summary>
        public static bool TryReadHeader(string[] lines, out string version)
        {
            version = lines != null && lines.Length > 0 && lines[0] != null ? lines[0].Trim() : "";
            if (version == HeaderV4 || version == HeaderV3)
                return lines.Length >= 6;
            if (version == HeaderV2)
                return lines.Length >= 5;
            return false;
        }

        public static bool IsAllowedSecretChar(char c) => c >= (char)0x20 && c <= (char)0x7E;

        /// <summary>Validation for a new master password (setup and change).</summary>
        public static bool ValidateNewSecret(string secret, string confirmation, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(secret) || secret.Length < MinNewSecretLength)
            {
                error = "Master password must contain at least " + MinNewSecretLength + " characters.";
                return false;
            }
            if (secret.Length > MaxSecretLength)
            {
                error = "Master password must not exceed " + MaxSecretLength + " characters.";
                return false;
            }
            for (int i = 0; i < secret.Length; i++)
            {
                if (!IsAllowedSecretChar(secret[i]))
                {
                    error = "Master password contains unsupported characters.";
                    return false;
                }
            }
            if (secret.Trim().Length == 0)
            {
                error = "Master password must not be blank.";
                return false;
            }
            if (confirmation != null && !string.Equals(secret, confirmation, StringComparison.Ordinal))
            {
                error = "Passwords do not match. Try again.";
                return false;
            }
            return true;
        }

        public static bool IsDigitsOnly(string secret)
        {
            if (string.IsNullOrEmpty(secret))
                return false;
            for (int i = 0; i < secret.Length; i++)
            {
                if (secret[i] < '0' || secret[i] > '9')
                    return false;
            }
            return true;
        }

        // ------------------------------------------------------------------
        // Hashing / key derivation (format-defined, do not change)
        // ------------------------------------------------------------------
        internal static string HashSecretLegacy(string secret, string salt)
        {
            string effectiveSalt = string.IsNullOrEmpty(salt) ? FallbackSalt : salt;
            return Crypto.ComputeSha256("VAULT_HASH:" + effectiveSalt + ":" + (secret ?? ""));
        }

        internal static string HashSecretV4(string secret, string salt)
        {
            string effectiveSalt = string.IsNullOrEmpty(salt) ? FallbackSalt : salt;
            return Crypto.HashPasswordV2(secret ?? "", "VAULT_PIN:" + effectiveSalt, V4PbkdfIterations)
                   ?? HashSecretLegacy(secret, salt);
        }

        private static string DeriveMasterV4(string secret, string salt, string pinHashFallback)
        {
            return Crypto.HashPasswordV2(secret ?? "", "VAULT_MASTER:" + salt, V4PbkdfIterations)
                   ?? pinHashFallback;
        }

        // ------------------------------------------------------------------
        // Open
        // ------------------------------------------------------------------

        /// <summary>
        /// Decrypts and authenticates a vault file. <paramref name="result"/> is only
        /// filled on success; on failure the caller's state is never touched.
        /// </summary>
        public static PassVaultOpenStatus Open(string[] lines, string secret, List<PassVaultEntry> result,
            out string version, out string salt)
        {
            salt = null;
            if (!TryReadHeader(lines, out version))
            {
                if (!IsSupportedHeader(version) && version.StartsWith("ZONDERQ_VAULT_", StringComparison.Ordinal))
                    return PassVaultOpenStatus.UnsupportedVersion;
                return PassVaultOpenStatus.Corrupted;
            }

            salt = lines[1].Trim();
            string storedHash = lines[2].Trim();
            string storedTag = lines[3].Trim();

            if (version == HeaderV4)
            {
                string expected = HashSecretV4(secret, salt);
                if (!Crypto.FixedTimeEquals(expected, storedHash))
                    return PassVaultOpenStatus.WrongSecret;
                string masterDerived = DeriveMasterV4(secret, salt, expected);
                return OpenV4WithMaster(lines, masterDerived, result);
            }

            if (version == HeaderV3)
            {
                if (!Crypto.FixedTimeEquals(HashSecretLegacy(secret, salt), storedHash))
                    return PassVaultOpenStatus.WrongSecret;
                string nonce = lines[4].Trim();
                string cipherHex = lines[5].Trim();
                string key = Crypto.ComputeSha256("KEY:" + secret + ":" + salt);
                string macKey = Crypto.ComputeSha256("MAC:" + secret + ":" + salt);
                string tag = Crypto.ComputeHmacSha256(macKey, "v3:" + salt + ":" + storedHash + ":" + nonce + ":" + cipherHex);
                if (!Crypto.FixedTimeEquals(storedTag, tag))
                    return PassVaultOpenStatus.IntegrityFailure;
                if (!TryHexToBytes(cipherHex, out byte[] cipher))
                    return PassVaultOpenStatus.Corrupted;
                return DeserializeInto(Encoding.UTF8.GetString(CipherTransformCtr(cipher, key, nonce)), result);
            }

            // v2
            {
                if (!Crypto.FixedTimeEquals(HashSecretLegacy(secret, salt), storedHash))
                    return PassVaultOpenStatus.WrongSecret;
                string cipherHex = lines[4].Trim();
                string key = Crypto.ComputeSha256("KEY:" + secret + ":" + salt);
                string macKey = Crypto.ComputeSha256("MAC:" + secret + ":" + salt);
                if (!Crypto.FixedTimeEquals(storedTag, Crypto.ComputeSha256(cipherHex + macKey)))
                    return PassVaultOpenStatus.IntegrityFailure;
                if (!TryHexToBytes(cipherHex, out byte[] cipher))
                    return PassVaultOpenStatus.Corrupted;
                return DeserializeInto(BytesToAscii(LegacyCipherTransform(cipher, key)), result);
            }
        }

        private static PassVaultOpenStatus OpenV4WithMaster(string[] lines, string masterDerived, List<PassVaultEntry> result)
        {
            if (!TryReadHeader(lines, out string version) || version != HeaderV4)
                return PassVaultOpenStatus.Corrupted;
            string salt = lines[1].Trim();
            string storedHash = lines[2].Trim();
            string storedTag = lines[3].Trim();
            string nonce = lines[4].Trim();
            string cipherHex = lines[5].Trim();
            string key = Crypto.ComputeSha256("KEY:" + masterDerived + ":" + salt);
            string macKey = Crypto.ComputeSha256("MAC:" + masterDerived + ":" + salt);
            string tag = Crypto.ComputeHmacSha256(macKey, "v4:" + salt + ":" + storedHash + ":" + nonce + ":" + cipherHex);
            if (!Crypto.FixedTimeEquals(storedTag, tag))
                return PassVaultOpenStatus.IntegrityFailure;
            if (!TryHexToBytes(cipherHex, out byte[] cipher))
                return PassVaultOpenStatus.Corrupted;
            return DeserializeInto(Encoding.UTF8.GetString(CipherTransformCtr(cipher, key, nonce)), result);
        }

        // ------------------------------------------------------------------
        // Encode (v4 only)
        // ------------------------------------------------------------------
        public static string[] EncodeV4(IList<PassVaultEntry> entries, string secret, string salt, string nonce,
            out string masterDerived)
        {
            if (string.IsNullOrEmpty(salt))
                throw new ArgumentException("Vault salt is required.");
            if (string.IsNullOrEmpty(nonce))
                throw new ArgumentException("Vault nonce is required.");

            string pinHash = HashSecretV4(secret, salt);
            masterDerived = DeriveMasterV4(secret, salt, pinHash);
            string key = Crypto.ComputeSha256("KEY:" + masterDerived + ":" + salt);
            string macKey = Crypto.ComputeSha256("MAC:" + masterDerived + ":" + salt);

            byte[] plain = Encoding.UTF8.GetBytes(Serialize(entries));
            byte[] cipher = CipherTransformCtr(plain, key, nonce);
            Array.Clear(plain, 0, plain.Length);
            string cipherHex = BytesToHex(cipher);
            string tag = Crypto.ComputeHmacSha256(macKey, "v4:" + salt + ":" + pinHash + ":" + nonce + ":" + cipherHex);
            return new[] { HeaderV4, salt, pinHash, tag, nonce, cipherHex };
        }

        /// <summary>Re-opens freshly encoded v4 lines without repeating PBKDF2.</summary>
        internal static bool VerifyEncodedV4(string[] lines, string masterDerived, IList<PassVaultEntry> expected)
        {
            var decoded = new List<PassVaultEntry>(expected.Count);
            if (OpenV4WithMaster(lines, masterDerived, decoded) != PassVaultOpenStatus.Success)
                return false;
            return string.Equals(Serialize(decoded), Serialize(expected), StringComparison.Ordinal);
        }

        // ------------------------------------------------------------------
        // Serialization
        // ------------------------------------------------------------------
        public static string Serialize(IList<PassVaultEntry> entries)
        {
            var sb = new StringBuilder();
            sb.Append(entries.Count).Append('\n');
            for (int i = 0; i < entries.Count; i++)
            {
                PassVaultEntry e = entries[i];
                sb.Append(Clean(e.Title)).Append('|')
                  .Append(Clean(e.Username)).Append('|')
                  .Append(Clean(e.Password)).Append('|')
                  .Append(Clean(e.Category)).Append('|')
                  .Append(Clean(e.Notes)).Append('\n');
            }
            return sb.ToString();
        }

        private static PassVaultOpenStatus DeserializeInto(string text, List<PassVaultEntry> result)
        {
            var parsed = new List<PassVaultEntry>(16);
            using (var sr = new StringReader(text ?? ""))
            {
                string countLine = sr.ReadLine();
                if (countLine == null || !int.TryParse(countLine.Trim(), out int count) || count < 0)
                    return PassVaultOpenStatus.Corrupted;

                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.Length == 0)
                        continue;
                    string[] parts = line.Split('|');
                    if (parts.Length < 5)
                        continue;
                    parsed.Add(new PassVaultEntry
                    {
                        Title = parts[0].TrimEnd('\r'),
                        Username = parts[1],
                        Password = parts[2],
                        Category = parts[3],
                        Notes = parts[4].TrimEnd('\r')
                    });
                }
            }

            result.Clear();
            result.AddRange(parsed);
            return PassVaultOpenStatus.Success;
        }

        private static string Clean(string s) => (s ?? "").Replace('|', '/').Replace('\r', ' ').Replace('\n', ' ');

        // ------------------------------------------------------------------
        // Password generator (CSPRNG only, unbiased)
        // ------------------------------------------------------------------

        /// <summary>
        /// Generates a password from <see cref="PasswordAlphabet"/> using rejection
        /// sampling. <paramref name="fillRandom"/> must be a CSPRNG and must throw
        /// when no verified entropy source exists; there is no weak fallback.
        /// </summary>
        public static bool TryGeneratePassword(int length, Action<byte[]> fillRandom, out string password, out string error)
        {
            password = null;
            error = null;
            if (length < 8 || length > MaxSecretLength || fillRandom == null)
            {
                error = "Invalid password generator request.";
                return false;
            }

            int alphabet = PasswordAlphabet.Length;
            int limit = 256 - (256 % alphabet);
            char[] chars = new char[length];
            byte[] buffer = new byte[64];
            int produced = 0;
            try
            {
                int rounds = 0;
                while (produced < length)
                {
                    if (++rounds > 64)
                    {
                        error = "Secure random generator returned unusable data.";
                        return false;
                    }
                    fillRandom(buffer);
                    for (int i = 0; i < buffer.Length && produced < length; i++)
                    {
                        if (buffer[i] < limit)
                            chars[produced++] = PasswordAlphabet[buffer[i] % alphabet];
                    }
                }
                password = new string(chars);
                return true;
            }
            catch (Exception)
            {
                error = "Secure random generator unavailable. Password was not generated.";
                return false;
            }
            finally
            {
                Array.Clear(buffer, 0, buffer.Length);
                Array.Clear(chars, 0, chars.Length);
            }
        }

        // ------------------------------------------------------------------
        // Legacy-compatible primitives
        // ------------------------------------------------------------------
        internal static byte[] CipherTransformCtr(byte[] input, string keyHex, string nonce)
        {
            byte[] output = new byte[input.Length];
            int blockIdx = 0;
            int offset = 0;
            while (offset < input.Length)
            {
                string blockHex = Crypto.ComputeSha256("CTR:" + keyHex + ":" + nonce + ":" + blockIdx);
                if (!TryHexToBytes(blockHex, out byte[] blockKey) || blockKey.Length == 0)
                    throw new InvalidOperationException("Failed to derive cipher block.");

                int take = Math.Min(blockKey.Length, input.Length - offset);
                for (int i = 0; i < take; i++)
                    output[offset + i] = (byte)(input[offset + i] ^ blockKey[i]);

                offset += take;
                blockIdx++;
            }
            return output;
        }

        internal static byte[] LegacyCipherTransform(byte[] input, string keyHex)
        {
            byte[] output = new byte[input.Length];
            if (!TryHexToBytes(keyHex, out byte[] keyBytes) || keyBytes.Length == 0)
                return output;
            int keyLen = keyBytes.Length;
            for (int i = 0; i < input.Length; i++)
                output[i] = (byte)(input[i] ^ keyBytes[i % keyLen] ^ ((i * 37) & 0xFF));
            return output;
        }

        internal static string BytesToAscii(byte[] b)
        {
            char[] c = new char[b.Length];
            for (int i = 0; i < b.Length; i++) c[i] = (char)b[i];
            return new string(c);
        }

        internal static string BytesToHex(byte[] b)
        {
            const string hex = "0123456789ABCDEF";
            char[] c = new char[b.Length * 2];
            for (int i = 0; i < b.Length; i++)
            {
                c[i * 2] = hex[b[i] >> 4];
                c[i * 2 + 1] = hex[b[i] & 0x0F];
            }
            return new string(c);
        }

        internal static bool TryHexToBytes(string hex, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrEmpty(hex) || (hex.Length & 1) != 0)
                return false;
            int len = hex.Length / 2;
            byte[] result = new byte[len];
            for (int i = 0; i < len; i++)
            {
                int hi = Nibble(hex[i * 2]);
                int lo = Nibble(hex[i * 2 + 1]);
                if (hi < 0 || lo < 0)
                    return false;
                result[i] = (byte)((hi << 4) | lo);
            }
            bytes = result;
            return true;
        }

        private static int Nibble(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }
    }

    /// <summary>
    /// Crash-safe vault persistence: write temp → re-read and verify → keep backup →
    /// commit. The previous vault is never removed before the new one is verified.
    /// </summary>
    public static class PassVaultStore
    {
        public static string TempPath(string vaultPath) => vaultPath + ".new";
        public static string BackupPath(string vaultPath) => vaultPath + ".bak";

        /// <summary>
        /// Restores a vault left behind by an interrupted commit. Returns true when the
        /// vault file exists afterwards. Never deletes any file.
        /// </summary>
        public static bool RecoverInterruptedCommit(IPassVaultFileSystem fs, string vaultPath, out string note)
        {
            note = null;
            if (fs.Exists(vaultPath))
                return true;

            string backup = BackupPath(vaultPath);
            string temp = TempPath(vaultPath);
            try
            {
                // The backup is the last committed vault; prefer it over an unverified temp file.
                if (fs.Exists(backup) && LooksLikeVault(fs, backup))
                {
                    fs.Move(backup, vaultPath);
                    note = "Recovered vault from backup after an interrupted save.";
                    return true;
                }

                if (fs.Exists(temp) && LooksLikeVault(fs, temp))
                {
                    fs.Move(temp, vaultPath);
                    note = "Recovered vault from an interrupted save.";
                    return true;
                }
            }
            catch (Exception)
            {
                note = "Vault recovery failed. Files were left untouched.";
            }
            return false;
        }

        /// <summary>True when any vault artefact exists, i.e. a new vault must not be created.</summary>
        public static bool AnyVaultFileExists(IPassVaultFileSystem fs, string vaultPath)
        {
            return fs.Exists(vaultPath) || fs.Exists(BackupPath(vaultPath)) || fs.Exists(TempPath(vaultPath));
        }

        private static bool LooksLikeVault(IPassVaultFileSystem fs, string path)
        {
            try
            {
                return PassVaultFormat.TryReadHeader(fs.ReadAllLines(path), out _);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static PassVaultSaveResult Save(IPassVaultFileSystem fs, string vaultPath, IList<PassVaultEntry> entries,
            string secret, string salt, string nonce)
        {
            string[] lines;
            string masterDerived;
            try
            {
                lines = PassVaultFormat.EncodeV4(entries, secret, salt, nonce, out masterDerived);
            }
            catch (Exception)
            {
                return PassVaultSaveResult.Fail(PassVaultSaveStatus.EncodeFailed, "Vault encryption failed. Nothing was saved.");
            }

            string temp = TempPath(vaultPath);
            string backup = BackupPath(vaultPath);

            try
            {
                fs.EnsureParentDirectory(vaultPath);
                if (fs.Exists(temp))
                    fs.Delete(temp);
                fs.WriteAllLines(temp, lines);
            }
            catch (Exception ex)
            {
                TryDelete(fs, temp);
                return PassVaultSaveResult.Fail(PassVaultSaveStatus.WriteFailed,
                    "Vault save failed (" + DescribeIoError(ex) + "). Previous vault kept.");
            }

            try
            {
                string[] written = fs.ReadAllLines(temp);
                if (!PassVaultFormat.VerifyEncodedV4(written, masterDerived, entries))
                {
                    TryDelete(fs, temp);
                    return PassVaultSaveResult.Fail(PassVaultSaveStatus.VerifyFailed,
                        "Vault save verification failed. Previous vault kept.");
                }
            }
            catch (Exception)
            {
                TryDelete(fs, temp);
                return PassVaultSaveResult.Fail(PassVaultSaveStatus.VerifyFailed,
                    "Vault save verification failed. Previous vault kept.");
            }

            bool hadVault;
            try
            {
                hadVault = fs.Exists(vaultPath);
                if (hadVault)
                {
                    if (fs.Exists(backup))
                        fs.Delete(backup);
                    fs.Move(vaultPath, backup);
                }
            }
            catch (Exception ex)
            {
                TryDelete(fs, temp);
                return PassVaultSaveResult.Fail(PassVaultSaveStatus.CommitFailed,
                    "Vault save failed (" + DescribeIoError(ex) + "). Previous vault kept.");
            }

            try
            {
                fs.Move(temp, vaultPath);
            }
            catch (Exception ex)
            {
                try
                {
                    if (hadVault && !fs.Exists(vaultPath) && fs.Exists(backup))
                        fs.Move(backup, vaultPath);
                }
                catch (Exception)
                {
                    // Backup stays on disk and is restored by RecoverInterruptedCommit().
                }
                return PassVaultSaveResult.Fail(PassVaultSaveStatus.CommitFailed,
                    "Vault save failed (" + DescribeIoError(ex) + "). Previous vault kept.");
            }

            // New vault is committed and verified; the backup is now redundant.
            TryDelete(fs, backup);
            return new PassVaultSaveResult { Status = PassVaultSaveStatus.Success, Message = "Vault saved." };
        }

        private static void TryDelete(IPassVaultFileSystem fs, string path)
        {
            try
            {
                if (fs.Exists(path))
                    fs.Delete(path);
            }
            catch (Exception)
            {
                // Best effort cleanup of a non-authoritative file.
            }
        }

        private static string DescribeIoError(Exception ex)
        {
            if (ex is UnauthorizedAccessException)
                return "permission denied";
            if (ex is DirectoryNotFoundException)
                return "directory not found";
            if (ex is IOException)
                return "I/O error or disk full";
            return "unexpected error";
        }
    }
}
