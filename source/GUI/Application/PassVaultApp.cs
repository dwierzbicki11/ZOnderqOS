using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI.Apps
{
    public sealed class PassVaultApp : Application
    {
        private static Color Surface => SystemTheme.WindowBackground;
        private static Color Panel => SystemTheme.PanelSurface;
        private static Color PanelHover => SystemTheme.PanelHover;
        private static Color PanelSelected => SystemTheme.SurfaceSelected;
        private static Color Border => SystemTheme.Border;
        private static Color TextColor => SystemTheme.PrimaryText;
        private static Color MutedColor => SystemTheme.MutedText;
        private static Color AccentColor => SystemTheme.Accent;
        private static Color GreenColor => SystemTheme.Success;
        private static Color RedColor => SystemTheme.Error;
        private static Color YellowColor => SystemTheme.Warning;
        private static Color GoldColor => SystemTheme.Warning;

        private const string FallbackSalt = "ZONDERQ_VAULT_SECURE_SALT_2026";
        private const int InactivityTimeoutSeconds = 90;
        private const int ClipboardTimeoutSeconds = 20;

        private string vaultSalt = "";
        private string vaultHeaderVersion = "";

        private struct VaultEntry
        {
            public string Title;
            public string Username;
            public string Password;
            public string Category;
            public string Notes;
        }

        private readonly List<VaultEntry> entries = new List<VaultEntry>(16);
        private int selectedIndex = 0;
        private bool isUnlocked = false;

        private static readonly string[] DigitLabels = { "0", "1", "2", "3", "4", "5", "6", "7", "8", "9" };
        private static readonly string[] PinMaskLabels =
        {
            "----", " * ", " * * ", " * * * ", " * * * * ",
            " * * * * * ", " * * * * * * ", " * * * * * * * ", " * * * * * * * * "
        };

        // PIN & Master Key state
        private string pinInput = "";
        private string unlockedPin = "";
        private string masterPinHash = "";
        private int failedAttempts = 0;
        private long lockoutUntilTicks = 0;
        private long lastActivityTicks = 0;
        private long clipboardClearTicks = 0;
        private string lastCopiedPassword = "";

        // PIN change mode
        private bool isChangingPin = false;

        // Display state
        private bool showPassword = false;
        private string statusMessage = "Enter PIN: 1234 to unlock vault";
        private Color statusColor = AccentColor;
        private readonly Action closeCallback;

        public PassVaultApp(int x, int y, Action onClose) : base("Password Vault")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 580, 420, "Password Vault - Encrypted Storage");
            Window.CloseAction = Close;

            // Deferred vault metadata load (salt/hash initialized without exposing secrets)
            lastActivityTicks = Stopwatch.GetTimestamp();

            // Load vault metadata or defer default creation until valid unlock
            LoadVault();
        }

        private const int VaultPbkdfIterations = Crypto.PasswordHashIterations;
        private long lastRenderedLockoutSecond = -1;
        private string cachedLockoutBanner = string.Empty;

        public override bool NeedsContinuousRedraw => false;

        public override void Close()
        {
            LockVault();
            base.Close();
            closeCallback?.Invoke();
        }

        public override void Update()
        {
            base.Update();

            long now = Stopwatch.GetTimestamp();
            long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;

            // Auto-lock on inactivity
            if (isUnlocked && lastActivityTicks > 0)
            {
                long idleSeconds = (now - lastActivityTicks) / freq;
                if (idleSeconds >= InactivityTimeoutSeconds)
                {
                    LockVault();
                    statusMessage = "Vault locked automatically due to inactivity.";
                    statusColor = YellowColor;
                }
            }

            // Auto-clear copied password
            if (clipboardClearTicks > 0 && now >= clipboardClearTicks)
            {
                clipboardClearTicks = 0;
                lastCopiedPassword = "";
                if (isUnlocked)
                {
                    statusMessage = "Password clipboard cleared securely.";
                    statusColor = MutedColor;
                }
            }
        }

        private static string GetVaultOwner()
        {
            string user = SecurityContext.CurrentUser;
            return string.IsNullOrWhiteSpace(user) ? "root" : user.Trim();
        }

        private static string GetVaultPath(out string owner)
        {
            owner = GetVaultOwner();
            return string.Equals(owner, "root", StringComparison.Ordinal)
                ? "/root/.zonderq-vault.enc"
                : "/home/" + owner + "/.zonderq-vault.enc";
        }

        private static string HashPinLegacy(string pin, string salt)
        {
            string effectiveSalt = string.IsNullOrEmpty(salt) ? FallbackSalt : salt;
            return Crypto.ComputeSha256("VAULT_HASH:" + effectiveSalt + ":" + (pin ?? ""));
        }

        private static string HashPin(string pin, string salt)
        {
            string effectiveSalt = string.IsNullOrEmpty(salt) ? FallbackSalt : salt;
            return Crypto.HashPasswordV2(pin ?? "", "VAULT_PIN:" + effectiveSalt, VaultPbkdfIterations)
                   ?? HashPinLegacy(pin, salt);
        }

        private void RegisterActivity()
        {
            lastActivityTicks = Stopwatch.GetTimestamp();
        }

        private void LockVault()
        {
            isUnlocked = false;
            pinInput = "";
            unlockedPin = "";
            showPassword = false;
            lastCopiedPassword = "";
            clipboardClearTicks = 0;
            isChangingPin = false;
            entries.Clear();
            statusMessage = "Vault locked. Enter master PIN.";
            statusColor = MutedColor;
        }

        private void UnlockVault()
        {
            long now = Stopwatch.GetTimestamp();
            long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;

            // Check if currently locked out
            if (lockoutUntilTicks > 0 && now < lockoutUntilTicks)
            {
                long remainSec = ((lockoutUntilTicks - now) + freq - 1) / freq;
                statusMessage = "Locked after failed attempts. Wait " + remainSec + " s";
                statusColor = RedColor;
                pinInput = "";
                return;
            }

            string candidatePin = pinInput;
            string effectiveSalt = string.IsNullOrEmpty(vaultSalt) ? FallbackSalt : vaultSalt;
            // v2/v3 headers store the legacy SHA-256 PIN hash; only v4 uses PBKDF2.
            string enteredHash = (vaultHeaderVersion == "ZONDERQ_VAULT_v3" || vaultHeaderVersion == "ZONDERQ_VAULT_v2")
                ? HashPinLegacy(candidatePin, effectiveSalt)
                : HashPin(candidatePin, effectiveSalt);
            if (Crypto.FixedTimeEquals(enteredHash, masterPinHash))
            {
                if (!DecryptVaultData(candidatePin))
                {
                    pinInput = "";
                    return;
                }

                // Unlock only after PIN verification AND integrity verification succeed
                isUnlocked = true;
                failedAttempts = 0;
                lockoutUntilTicks = 0;
                unlockedPin = candidatePin;
                statusMessage = "Vault unlocked successfully.";
                statusColor = GreenColor;
                RegisterActivity();
                pinInput = "";
            }
            else
            {
                // Failed attempt
                failedAttempts++;
                pinInput = "";

                if (failedAttempts >= 8)
                {
                    lockoutUntilTicks = now + (freq * 60L);
                    SecurityLogger.LogEvent("CRITICAL", "Brute-force attack on PassVault! 8 incorrect PIN attempts.");
                    statusMessage = "ALERT: Brute-force attack detected! Locked for 60 seconds.";
                }
                else if (failedAttempts >= 5)
                {
                    lockoutUntilTicks = now + (freq * 30L);
                    SecurityLogger.LogEvent("WARN", "Multiple incorrect PIN attempts in PassVault (5 attempts).");
                    statusMessage = "5 incorrect attempts! Vault locked for 30 seconds.";
                }
                else if (failedAttempts >= 3)
                {
                    lockoutUntilTicks = now + (freq * 5L);
                    statusMessage = "3 incorrect attempts! Wait 5 seconds.";
                }
                else
                {
                    int remain = 3 - failedAttempts;
                    statusMessage = "Incorrect PIN! Attempts remaining: " + remain;
                }

                statusColor = RedColor;
            }
        }

        // =========================================================================
        // ENCRYPTED STORAGE ENGINE
        // =========================================================================
        private void LoadVault()
        {
            entries.Clear();
            string vaultPath = GetVaultPath(out _);
            if (!File.Exists(vaultPath))
            {
                vaultSalt = Crypto.GenerateSalt();
                masterPinHash = HashPin("1234", vaultSalt);
                return;
            }

            try
            {
                string[] lines = File.ReadAllLines(vaultPath);
                string header = lines.Length > 0 ? lines[0].Trim() : "";
                if (lines.Length >= 3 && (header == "ZONDERQ_VAULT_v4" || header == "ZONDERQ_VAULT_v3" || header == "ZONDERQ_VAULT_v2"))
                {
                    vaultHeaderVersion = header;
                    vaultSalt = lines[1].Trim();
                    masterPinHash = lines[2].Trim();
                }
                else
                {
                    vaultSalt = Crypto.GenerateSalt();
                    masterPinHash = "";
                    statusMessage = "Vault file header is corrupted.";
                    statusColor = RedColor;
                }
            }
            catch (Exception ex)
            {
                vaultSalt = Crypto.GenerateSalt();
                masterPinHash = "";
                SecurityLogger.LogEvent("WARN", "PassVault header load failed: " + ex.Message);
            }
        }

        private bool DecryptVaultData(string pin)
        {
            string vaultPath = GetVaultPath(out _);
            if (!File.Exists(vaultPath))
            {
                if (string.IsNullOrEmpty(vaultSalt))
                    vaultSalt = Crypto.GenerateSalt();
                masterPinHash = HashPin(pin, vaultSalt);
                LoadDefaultEntries();
                SaveEncryptedVault(pin);
                return true;
            }

            try
            {
                string[] lines = File.ReadAllLines(vaultPath);
                if (lines.Length == 0)
                {
                    statusMessage = "Invalid vault file format!";
                    statusColor = RedColor;
                    return false;
                }

                string version = lines[0].Trim();
                if (version == "ZONDERQ_VAULT_v4")
                {
                    if (lines.Length < 6)
                    {
                        statusMessage = "Invalid vault v4 file format!";
                        statusColor = RedColor;
                        return false;
                    }

                    string salt = lines[1].Trim();
                    string storedPinHash = lines[2].Trim();
                    string storedHmac = lines[3].Trim();
                    string nonce = lines[4].Trim();
                    string cipherHex = lines[5].Trim();

                    string expectedPinHash = HashPin(pin, salt);
                    if (!Crypto.FixedTimeEquals(expectedPinHash, storedPinHash))
                    {
                        statusMessage = "Incorrect PIN!";
                        statusColor = RedColor;
                        return false;
                    }

                    string masterDerived = Crypto.HashPasswordV2(pin ?? "", "VAULT_MASTER:" + salt, VaultPbkdfIterations)
                                           ?? expectedPinHash;
                    string key = Crypto.ComputeSha256("KEY:" + masterDerived + ":" + salt);
                    string macKey = Crypto.ComputeSha256("MAC:" + masterDerived + ":" + salt);
                    string actualHmac = Crypto.ComputeHmacSha256(macKey, "v4:" + salt + ":" + storedPinHash + ":" + nonce + ":" + cipherHex);
                    if (!Crypto.FixedTimeEquals(storedHmac, actualHmac))
                    {
                        entries.Clear();
                        statusMessage = "Vault integrity error: stored data was modified!";
                        statusColor = RedColor;
                        SecurityLogger.LogEvent("CRITICAL", "PassVault HMAC-SHA256 verification failed! Database tampering detected.");
                        return false;
                    }

                    if (!TryHexToBytes(cipherHex, out byte[] cipherBytes))
                    {
                        entries.Clear();
                        statusMessage = "Vault ciphertext is corrupted!";
                        statusColor = RedColor;
                        return false;
                    }

                    byte[] plainBytes = CipherTransformCtr(cipherBytes, key, nonce);
                    string plainText = Encoding.UTF8.GetString(plainBytes);
                    vaultSalt = salt;
                    masterPinHash = storedPinHash;
                    DeserializeEntries(plainText);
                    return true;
                }

                if (version == "ZONDERQ_VAULT_v3")
                {
                    if (lines.Length < 6)
                    {
                        statusMessage = "Invalid vault v3 file format!";
                        statusColor = RedColor;
                        return false;
                    }

                    string salt = lines[1].Trim();
                    string storedPinHash = lines[2].Trim();
                    string storedHmac = lines[3].Trim();
                    string nonce = lines[4].Trim();
                    string cipherHex = lines[5].Trim();

                    string expectedPinHash = HashPinLegacy(pin, salt);
                    if (!Crypto.FixedTimeEquals(expectedPinHash, storedPinHash))
                    {
                        statusMessage = "Incorrect PIN!";
                        statusColor = RedColor;
                        return false;
                    }

                    string key = Crypto.ComputeSha256("KEY:" + pin + ":" + salt);
                    string macKey = Crypto.ComputeSha256("MAC:" + pin + ":" + salt);
                    string actualHmac = Crypto.ComputeHmacSha256(macKey, "v3:" + salt + ":" + storedPinHash + ":" + nonce + ":" + cipherHex);
                    if (!Crypto.FixedTimeEquals(storedHmac, actualHmac))
                    {
                        entries.Clear();
                        statusMessage = "Vault integrity error: stored data was modified!";
                        statusColor = RedColor;
                        SecurityLogger.LogEvent("CRITICAL", "PassVault HMAC-SHA256 verification failed! Database tampering detected.");
                        return false;
                    }

                    if (!TryHexToBytes(cipherHex, out byte[] cipherBytes))
                    {
                        entries.Clear();
                        statusMessage = "Vault ciphertext is corrupted!";
                        statusColor = RedColor;
                        return false;
                    }

                    byte[] plainBytes = CipherTransformCtr(cipherBytes, key, nonce);
                    string plainText = Encoding.UTF8.GetString(plainBytes);
                    vaultSalt = salt;
                    masterPinHash = storedPinHash;
                    DeserializeEntries(plainText);
                    return true;
                }

                if (version == "ZONDERQ_VAULT_v2")
                {
                    if (lines.Length < 5)
                    {
                        statusMessage = "Invalid vault v2 file format!";
                        statusColor = RedColor;
                        return false;
                    }

                    string salt = lines[1].Trim();
                    string storedPinHash = lines[2].Trim();
                    string storedHmac = lines[3].Trim();
                    string cipherHex = lines[4].Trim();

                    string expectedPinHash = HashPinLegacy(pin, salt);
                    if (!Crypto.FixedTimeEquals(expectedPinHash, storedPinHash))
                    {
                        statusMessage = "Incorrect PIN!";
                        statusColor = RedColor;
                        return false;
                    }

                    string key = Crypto.ComputeSha256("KEY:" + pin + ":" + salt);
                    string macKey = Crypto.ComputeSha256("MAC:" + pin + ":" + salt);
                    string actualHmac = Crypto.ComputeSha256(cipherHex + macKey);
                    if (!Crypto.FixedTimeEquals(storedHmac, actualHmac))
                    {
                        entries.Clear();
                        statusMessage = "Vault integrity error: stored data was modified!";
                        statusColor = RedColor;
                        SecurityLogger.LogEvent("CRITICAL", "PassVault legacy v2 integrity verification failed!");
                        return false;
                    }

                    if (!TryHexToBytes(cipherHex, out byte[] cipherBytes))
                    {
                        entries.Clear();
                        statusMessage = "Vault ciphertext is corrupted!";
                        statusColor = RedColor;
                        return false;
                    }

                    byte[] plainBytes = LegacyCipherTransform(cipherBytes, key);
                    string plainText = BytesToAscii(plainBytes);
                    DeserializeEntries(plainText);

                    // Upgrade legacy v2 database in-place to v3 (HMAC-SHA256 + SHA-256 CTR)
                    vaultSalt = salt;
                    masterPinHash = storedPinHash;
                    SaveEncryptedVault(pin);
                    return true;
                }

                statusMessage = "Unsupported vault file version!";
                statusColor = RedColor;
                return false;
            }
            catch (Exception ex)
            {
                entries.Clear();
                statusMessage = "Decryption error: " + ex.Message;
                statusColor = RedColor;
                return false;
            }
        }

        private void SaveEncryptedVault(string pin)
        {
            string tempPath = null;
            string backupPath = null;
            try
            {
                string vaultPath = GetVaultPath(out string owner);
                string dir = Path.GetDirectoryName(vaultPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                if (string.IsNullOrEmpty(vaultSalt))
                    vaultSalt = Crypto.GenerateSalt();

                string nonce = Crypto.GenerateSalt();
                masterPinHash = HashPin(pin, vaultSalt);

                string serialized = SerializeEntries();
                byte[] plainBytes = Encoding.UTF8.GetBytes(serialized);

                string masterDerived = Crypto.HashPasswordV2(pin ?? "", "VAULT_MASTER:" + vaultSalt, VaultPbkdfIterations)
                                       ?? masterPinHash;
                string key = Crypto.ComputeSha256("KEY:" + masterDerived + ":" + vaultSalt);
                string macKey = Crypto.ComputeSha256("MAC:" + masterDerived + ":" + vaultSalt);

                byte[] cipherBytes = CipherTransformCtr(plainBytes, key, nonce);
                string cipherHex = BytesToHex(cipherBytes);
                string hmacTag = Crypto.ComputeHmacSha256(macKey, "v4:" + vaultSalt + ":" + masterPinHash + ":" + nonce + ":" + cipherHex);

                // Atomic write-then-rename so crash/power loss never corrupts the encrypted vault
                tempPath = vaultPath + ".new";
                backupPath = vaultPath + ".bak";
                if (File.Exists(tempPath))
                    File.Delete(tempPath);

                using (var sw = new StreamWriter(tempPath, false))
                {
                    sw.WriteLine("ZONDERQ_VAULT_v4");
                    sw.WriteLine(vaultSalt);
                    sw.WriteLine(masterPinHash);
                    sw.WriteLine(hmacTag);
                    sw.WriteLine(nonce);
                    sw.WriteLine(cipherHex);
                }

                if (File.Exists(backupPath))
                    File.Delete(backupPath);
                if (File.Exists(vaultPath))
                    File.Move(vaultPath, backupPath);

                try
                {
                    File.Move(tempPath, vaultPath);
                }
                catch
                {
                    if (!File.Exists(vaultPath) && File.Exists(backupPath))
                        File.Move(backupPath, vaultPath);
                    throw;
                }

                if (File.Exists(backupPath))
                    File.Delete(backupPath);
                vaultHeaderVersion = "ZONDERQ_VAULT_v4";

                // Protect permissions: 600 for active owner
                PermissionManager.SetPermission(vaultPath, owner, 600);
            }
            catch (Exception ex)
            {
                try
                {
                    if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch { }
                statusMessage = "Vault save error: " + ex.Message;
                statusColor = RedColor;
            }
        }

        private static byte[] CipherTransformCtr(byte[] input, string keyHex, string nonce)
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

        private static byte[] LegacyCipherTransform(byte[] input, string keyHex)
        {
            byte[] output = new byte[input.Length];
            if (!TryHexToBytes(keyHex, out byte[] keyBytes) || keyBytes.Length == 0)
                return output;
            int keyLen = keyBytes.Length;

            for (int i = 0; i < input.Length; i++)
            {
                byte keyByte = keyBytes[i % keyLen];
                output[i] = (byte)(input[i] ^ keyByte ^ ((i * 37) & 0xFF));
            }
            return output;
        }

        private string SerializeEntries()
        {
            var sw = new StringWriter();
            sw.WriteLine(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                VaultEntry e = entries[i];
                sw.WriteLine(Clean(e.Title) + "|" + Clean(e.Username) + "|" + Clean(e.Password) + "|" + Clean(e.Category) + "|" + Clean(e.Notes));
            }
            return sw.ToString();
        }

        private void DeserializeEntries(string text)
        {
            entries.Clear();
            using (var sr = new StringReader(text))
            {
                string countLine = sr.ReadLine();
                int count;
                if (!int.TryParse(countLine, out count)) count = 0;

                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    string[] parts = line.Split('|');
                    if (parts.Length >= 5)
                    {
                        entries.Add(new VaultEntry
                        {
                            Title = parts[0],
                            Username = parts[1],
                            Password = parts[2],
                            Category = parts[3],
                            Notes = parts[4]
                        });
                    }
                }
            }

            if (entries.Count == 0) LoadDefaultEntries();
            selectedIndex = Math.Min(selectedIndex, entries.Count - 1);
        }

        private static string Clean(string s) => (s ?? "").Replace('|', '/').Replace('\n', ' ');

        private static byte[] AsciiToBytes(string s)
        {
            byte[] b = new byte[s.Length];
            for (int i = 0; i < s.Length; i++) b[i] = (byte)s[i];
            return b;
        }

        private static string BytesToAscii(byte[] b)
        {
            char[] c = new char[b.Length];
            for (int i = 0; i < b.Length; i++) c[i] = (char)b[i];
            return new string(c);
        }

        private static string BytesToHex(byte[] b)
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

        private static bool TryHexToBytes(string hex, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrEmpty(hex) || (hex.Length & 1) != 0)
                return false;

            int len = hex.Length / 2;
            byte[] result = new byte[len];
            for (int i = 0; i < len; i++)
            {
                int hi = ParseHexNibble(hex[i * 2]);
                int lo = ParseHexNibble(hex[i * 2 + 1]);
                if (hi < 0 || lo < 0)
                    return false;
                result[i] = (byte)((hi << 4) | lo);
            }
            bytes = result;
            return true;
        }

        private static int ParseHexNibble(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private void LoadDefaultEntries()
        {
            entries.Clear();
            entries.Add(new VaultEntry { Title = "ZOnderq Local Account", Username = "zonderq", Password = "password123", Category = "System", Notes = "System administrator account" });
            entries.Add(new VaultEntry { Title = "Home Wi-Fi Router", Username = "admin", Password = "WPA3-SecureKey#2026", Category = "Network", Notes = "IP address: 192.168.1.1" });
            entries.Add(new VaultEntry { Title = "Backup SSH Server", Username = "root", Password = "Zonderq-SuperSsh!99", Category = "Server", Notes = "Port: 2222, ed25519 key" });
            entries.Add(new VaultEntry { Title = "Crypto Wallet / Database", Username = "dwierzbicki", Password = "vault-k7m9-p2x4-w8q1", Category = "Finance", Notes = "Offline backup key" });
            selectedIndex = 0;
        }

        // =========================================================================
        // INPUT & EVENTS
        // =========================================================================
        public override void HandleKeyboard(KeyEvent key)
        {
            if (key == null)
                return;

            RegisterActivity();

            if (key.Key == ConsoleKeyEx.Escape)
            {
                if (isChangingPin)
                {
                    isChangingPin = false;
                    statusMessage = "PIN change cancelled.";
                    return;
                }
                Close();
                return;
            }

            if (!isUnlocked)
            {
                if (key.Key == ConsoleKeyEx.Backspace && pinInput.Length > 0)
                {
                    pinInput = pinInput.Substring(0, pinInput.Length - 1);
                    return;
                }

                if (key.Key == ConsoleKeyEx.Enter)
                {
                    UnlockVault();
                    return;
                }

                if (key.KeyChar >= '0' && key.KeyChar <= '9' && pinInput.Length < 8)
                {
                    pinInput += key.KeyChar;
                    if (pinInput.Length == 4)
                    {
                        UnlockVault();
                    }
                }
                return;
            }

            if (isChangingPin)
            {
                if (key.Key == ConsoleKeyEx.Backspace && pinInput.Length > 0)
                {
                    pinInput = pinInput.Substring(0, pinInput.Length - 1);
                    statusMessage = "New PIN (" + pinInput.Length + " digits) [Enter=save, Esc=cancel]";
                    return;
                }

                if (key.Key == ConsoleKeyEx.Enter)
                {
                    if (pinInput.Length < 4)
                    {
                        statusMessage = "New PIN must contain at least 4 digits.";
                        statusColor = RedColor;
                        return;
                    }

                    unlockedPin = pinInput;
                    vaultSalt = Crypto.GenerateSalt();
                    masterPinHash = HashPin(unlockedPin, vaultSalt);
                    SaveEncryptedVault(unlockedPin);
                    isChangingPin = false;
                    pinInput = "";
                    statusMessage = "Master PIN changed and vault re-encrypted.";
                    statusColor = GreenColor;
                    SecurityLogger.LogEvent("INFO", "PassVault master PIN updated successfully.");
                    return;
                }

                if (key.KeyChar >= '0' && key.KeyChar <= '9' && pinInput.Length < 8)
                {
                    pinInput += key.KeyChar;
                    statusMessage = "New PIN (" + pinInput.Length + " digits) [Enter=save, Esc=cancel]";
                    statusColor = YellowColor;
                }
                return;
            }

            // Keyboard navigation when unlocked
            if (key.Key == ConsoleKeyEx.UpArrow)
            {
                if (selectedIndex > 0) selectedIndex--;
                return;
            }
            if (key.Key == ConsoleKeyEx.DownArrow)
            {
                if (selectedIndex < entries.Count - 1) selectedIndex++;
                return;
            }
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            base.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked, rightClicked, rightWasClicked);

            if (!Window.Visible || Window.IsMinimized)
                return;

            int contentX = Window.X + 8;
            int contentY = Window.Y + 38;
            int contentWidth = Math.Max(1, Window.Width - 16);
            int contentHeight = Math.Max(1, Window.Height - 46);

            if (rightClicked && !rightWasClicked)
                RegisterActivity();

            if (leftClicked && !leftWasClicked)
            {
                RegisterActivity();

                // Lock screen keypad (aligned with RenderLockScreen coordinates)
                if (!isUnlocked)
                {
                    int centerX = contentX + contentWidth / 2;
                    int padX = centerX - 70;
                    int padY = contentY + 140;
                    int bW = 42;
                    int bH = 32;

                    for (int n = 1; n <= 9; n++)
                    {
                        int r = (n - 1) / 3;
                        int c = (n - 1) % 3;
                        int bx = padX + c * (bW + 8);
                        int by = padY + r * (bH + 6);

                        if (Hit(mouseX, mouseY, bx, by, bW, bH))
                        {
                            if (pinInput.Length < 8) pinInput += DigitLabels[n];
                            if (pinInput.Length == 4) UnlockVault();
                            return;
                        }
                    }

                    int lastY = padY + 3 * (bH + 6);
                    // Button '0'
                    if (Hit(mouseX, mouseY, padX + bW + 8, lastY, bW, bH))
                    {
                        if (pinInput.Length < 8) pinInput += "0";
                        if (pinInput.Length == 4) UnlockVault();
                        return;
                    }

                    // Button 'C' (Clear)
                    if (Hit(mouseX, mouseY, padX, lastY, bW, bH))
                    {
                        pinInput = "";
                        return;
                    }

                    // Button 'OK'
                    if (Hit(mouseX, mouseY, padX + 2 * (bW + 8), lastY, bW, bH))
                    {
                        UnlockVault();
                        return;
                    }
                    return;
                }

                // Top Toolbar Buttons
                int tbY = contentY + 6;
                // [+ NEW ENTRY]
                if (Hit(mouseX, mouseY, contentX + 6, tbY + 2, 95, 24))
                {
                    AddNewEntry();
                    return;
                }
                // [GENERUJ HASŁO]
                if (Hit(mouseX, mouseY, contentX + 107, tbY + 2, 120, 24))
                {
                    GenerateNewPassword();
                    return;
                }
                // [ZMIEŃ PIN]
                if (Hit(mouseX, mouseY, contentX + 233, tbY + 2, 90, 24))
                {
                    PromptChangePin();
                    return;
                }
                // [BLOKUJ SEJF]
                if (Hit(mouseX, mouseY, contentX + 329, tbY + 2, 90, 24))
                {
                    LockVault();
                    return;
                }

                // Split layout coordinates matching Render() & RenderEntriesList()/RenderEntryDetails()
                int bodyY = contentY + 42;
                int bodyH = contentHeight - 48;
                const int listW = 205;
                int listX = contentX + 4;
                int itemH = 34;

                for (int i = 0; i < entries.Count; i++)
                {
                    int iy = bodyY + 4 + i * (itemH + 4);
                    if (iy + itemH > bodyY + bodyH) break;
                    if (Hit(mouseX, mouseY, listX + 3, iy, listW - 6, itemH))
                    {
                        selectedIndex = i;
                        showPassword = false;
                        return;
                    }
                }

                // Right panel interactions
                int detailsX = contentX + listW + 8;
                int detailsW = contentWidth - listW - 14;

                // [POKAŻ / UKRYJ] hasło
                if (Hit(mouseX, mouseY, detailsX + 235, bodyY + 86, 80, 24))
                {
                    showPassword = !showPassword;
                    return;
                }

                // [KOPIUJ] do schowka z autoczyszczeniem
                if (Hit(mouseX, mouseY, detailsX + 150, bodyY + 86, 75, 24))
                {
                    if (selectedIndex >= 0 && selectedIndex < entries.Count)
                    {
                        lastCopiedPassword = entries[selectedIndex].Password;
                        long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;
                        clipboardClearTicks = Stopwatch.GetTimestamp() + (ClipboardTimeoutSeconds * freq);
                        statusMessage = "Password copied! Clipboard clears in 20 seconds.";
                        statusColor = GreenColor;
                    }
                    return;
                }

                // [USUŃ] wpis
                if (Hit(mouseX, mouseY, detailsX + detailsW - 95, bodyY + bodyH - 34, 85, 24))
                {
                    if (entries.Count > 1 && selectedIndex >= 0 && selectedIndex < entries.Count)
                    {
                        string deleted = entries[selectedIndex].Title;
                        entries.RemoveAt(selectedIndex);
                        selectedIndex = Math.Max(0, selectedIndex - 1);
                        statusMessage = "Entry deleted: " + deleted;
                        statusColor = YellowColor;
                        SaveEncryptedVault(unlockedPin);
                    }
                    return;
                }
            }
        }

        private static bool Hit(int mx, int my, int x, int y, int w, int h)
        {
            return mx >= x && mx < x + w && my >= y && my < y + h;
        }

        private void AddNewEntry()
        {
            VaultEntry newEntry;
            newEntry.Title = "New Account #" + (entries.Count + 1);
            newEntry.Username = "user";
            newEntry.Password = GenerateRandomPassword(16);
            newEntry.Category = "System";
            newEntry.Notes = "Created " + DateTime.UtcNow.ToString("dd.MM.yyyy");

            entries.Add(newEntry);
            selectedIndex = entries.Count - 1;
            showPassword = true;
            statusMessage = "New entry added and encrypted: " + newEntry.Title;
            statusColor = AccentColor;
            SaveEncryptedVault(unlockedPin);
        }

        private void GenerateNewPassword()
        {
            string newPass = GenerateRandomPassword(18);
            if (selectedIndex >= 0 && selectedIndex < entries.Count)
            {
                VaultEntry cur = entries[selectedIndex];
                cur.Password = newPass;
                entries[selectedIndex] = cur;
                showPassword = true;
                statusMessage = "Generated a new strong password (18 characters)!";
                statusColor = GreenColor;
                SaveEncryptedVault(unlockedPin);
            }
        }

        private void PromptChangePin()
        {
            isChangingPin = true;
            pinInput = "";
            statusMessage = "Enter a new PIN (4-8 digits) and press Enter [Esc=cancel]";
            statusColor = YellowColor;
        }

        private static string GenerateRandomPassword(int length)
        {
            // High-entropy character set derived from SHA-256 over mixed clock/salt entropy
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789!@#$%&*+=-_?";
            string seedMaterial = Crypto.GenerateSalt() + ":" + Stopwatch.GetTimestamp();
            string digestHex = Crypto.ComputeSha256(seedMaterial);
            char[] result = new char[length];
            int blockCounter = 0;
            int hexPos = 0;
            for (int i = 0; i < length; i++)
            {
                if (hexPos + 2 > digestHex.Length)
                {
                    blockCounter++;
                    digestHex = Crypto.ComputeSha256(digestHex + ":" + blockCounter + ":" + Crypto.GenerateSalt());
                    hexPos = 0;
                }
                int b = ParseHexByte(digestHex, hexPos);
                hexPos += 2;
                result[i] = chars[b % chars.Length];
            }
            return new string(result);
        }

        private static int ParseHexByte(string hex, int offset)
        {
            int hi = HexNibble(hex[offset]);
            int lo = HexNibble(hex[offset + 1]);
            return ((hi >= 0 ? hi : 0) << 4) | (lo >= 0 ? lo : 0);
        }

        private static int HexNibble(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return 0;
        }

        // =========================================================================
        // RENDERING
        // =========================================================================
        public override void Render(Canvas canvas)
        {
            if (!Window.Visible || Window.IsMinimized)
                return;

            base.Render(canvas);

            int contentX = Window.X + 8;
            int contentY = Window.Y + 38;
            int contentWidth = Math.Max(1, Window.Width - 16);
            int contentHeight = Math.Max(1, Window.Height - 46);

            canvas.DrawFilledRectangle(Surface, contentX, contentY, contentWidth, contentHeight);

            if (!isUnlocked)
            {
                RenderLockScreen(canvas, contentX, contentY, contentWidth, contentHeight);
                return;
            }

            // Top Toolbar
            int tbY = contentY + 6;
            UiComponents.DrawToolbarStrip(canvas, contentX + 4, tbY, contentWidth - 8, 30);

            UiControls.DrawButton(canvas, contentX + 6, tbY + 3, 95, 24, "+ NEW ENTRY", true, false, false, false);
            UiControls.DrawButton(canvas, contentX + 107, tbY + 3, 120, 24, "GEN PASSWORD", false, false, false, false);
            UiControls.DrawButton(canvas, contentX + 233, tbY + 3, 90, 24, "CHANGE PIN", false, false, false, false);
            UiControls.DrawButton(canvas, contentX + 329, tbY + 3, 90, 24, "LOCK VAULT", false, false, false, false);

            // Status message
            ModernFontAtlas.DrawTextClipped(canvas, statusMessage, contentX + 426, tbY + 8,
                Math.Max(20, contentWidth - 434), ModernFontSize.Small, statusColor, Panel);

            // Split Layout
            int bodyY = contentY + 42;
            int bodyH = contentHeight - 48;
            int listW = 205;
            int detailsX = contentX + listW + 8;
            int detailsW = contentWidth - listW - 14;

            RenderEntriesList(canvas, contentX + 4, bodyY, listW, bodyH);
            RenderEntryDetails(canvas, detailsX, bodyY, detailsW, bodyH);
        }

        private void RenderLockScreen(Canvas canvas, int x, int y, int w, int h)
        {
            int centerX = x + w / 2;

            UiComponents.DrawAppBanner(canvas, x + 16, y + 10, Math.Max(120, w - 32), 54,
                IconType.Settings, "Zonderq Encrypted Vault",
                "Enter your numeric Master PIN (default: 1234)", AccentColor);

            // Lockout banner if active (cached per second, no per-frame string allocation)
            long now = Stopwatch.GetTimestamp();
            long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;
            if (lockoutUntilTicks > 0 && now < lockoutUntilTicks)
            {
                long remain = ((lockoutUntilTicks - now) + freq - 1) / freq;
                if (remain != lastRenderedLockoutSecond)
                {
                    lastRenderedLockoutSecond = remain;
                    cachedLockoutBanner = "BRUTE-FORCE PROTECTION! REMAINING: " + remain + " S";
                }
                ModernFontAtlas.DrawTextCentered(canvas, cachedLockoutBanner, x, y + 66, w, ModernFontSize.Small, RedColor, Surface);
            }

            // PIN Box
            int pinBoxW = 160;
            int pinBoxX = centerX - pinBoxW / 2;
            int pinBoxY = y + 84;
            UiPainter.RoundedPanel(canvas, pinBoxX, pinBoxY, pinBoxW, 30, UiMetrics.ButtonRadius, SystemTheme.InputBackground, AccentColor);

            int maskIdx = Math.Min(pinInput.Length, PinMaskLabels.Length - 1);
            ModernFontAtlas.DrawTextCentered(canvas, PinMaskLabels[maskIdx], pinBoxX, pinBoxY + 7, pinBoxW, ModernFontSize.Body, GoldColor, SystemTheme.InputBackground);

            ModernFontAtlas.DrawTextCentered(canvas, statusMessage, x + 12, pinBoxY + 35, w - 24, ModernFontSize.Small, statusColor, Surface);

            // Keypad
            int padX = centerX - 70;
            int padY = y + 140;
            int bW = 42;
            int bH = 32;

            for (int n = 1; n <= 9; n++)
            {
                int r = (n - 1) / 3;
                int c = (n - 1) % 3;
                int bx = padX + c * (bW + 8);
                int by = padY + r * (bH + 6);
                UiControls.DrawButton(canvas, bx, by, bW, bH, DigitLabels[n], false, false, false, false);
            }

            int lastY = padY + 3 * (bH + 6);
            UiControls.DrawButton(canvas, padX, lastY, bW, bH, "C", false, false, false, false);
            UiControls.DrawButton(canvas, padX + bW + 8, lastY, bW, bH, "0", false, false, false, false);
            UiControls.DrawButton(canvas, padX + 2 * (bW + 8), lastY, bW, bH, "OK", true, false, false, false);
        }

        private void RenderEntriesList(Canvas canvas, int x, int y, int w, int h)
        {
            UiPainter.RoundedPanel(canvas, x, y, w, h, 4, Panel, Border);

            int itemH = 34;
            for (int i = 0; i < entries.Count; i++)
            {
                int iy = y + 4 + i * (itemH + 4);
                if (iy + itemH > y + h) break;

                bool isSel = (i == selectedIndex);
                Color bg = isSel ? PanelSelected : Panel;
                Color brd = isSel ? AccentColor : Border;

                UiPainter.RoundedPanel(canvas, x + 3, iy, w - 6, itemH, 3, bg, brd);

                if (isSel)
                    canvas.DrawFilledRectangle(AccentColor, x + 3, iy, 3, itemH);

                SmallTextRenderer.Draw(canvas, entries[i].Title, x + 10, iy + 6, isSel ? AccentColor : TextColor);
                SmallTextRenderer.Draw(canvas, entries[i].Username, x + 10, iy + 19, MutedColor);
                int catX = x + 16 + SmallTextRenderer.Width(entries[i].Username);
                if (catX + 18 < x + w - 8)
                {
                    SmallTextRenderer.Draw(canvas, "(", catX, iy + 19, MutedColor);
                    SmallTextRenderer.Draw(canvas, entries[i].Category, catX + 6, iy + 19, MutedColor);
                    SmallTextRenderer.Draw(canvas, ")", catX + 6 + SmallTextRenderer.Width(entries[i].Category), iy + 19, MutedColor);
                }
            }
        }

        private void RenderEntryDetails(Canvas canvas, int x, int y, int w, int h)
        {
            UiPainter.RoundedPanel(canvas, x, y, w, h, 4, Panel, Border);

            if (selectedIndex < 0 || selectedIndex >= entries.Count)
                return;

            VaultEntry entry = entries[selectedIndex];

            // Header title
            SmallTextRenderer.Draw(canvas, "ENTRY: ", x + 14, y + 14, AccentColor);
            SmallTextRenderer.DrawClipped(canvas, entry.Title, x + 56, y + 14, w - 70, AccentColor);
            canvas.DrawLine(Border, x + 14, y + 32, x + w - 14, y + 32);

            // Username
            SmallTextRenderer.Draw(canvas, "LOGIN / IDENTIFIER:", x + 14, y + 42, MutedColor);
            SmallTextRenderer.Draw(canvas, entry.Username, x + 14, y + 56, TextColor);

            // Password
            SmallTextRenderer.Draw(canvas, "PASSWORD (ENCRYPTED):", x + 14, y + 78, MutedColor);
            string maskedPass = showPassword ? entry.Password : "****************";
            SmallTextRenderer.Draw(canvas, maskedPass, x + 14, y + 92, TextColor);

            // Buttons: [COPY], [SHOW/HIDE]
            UiControls.DrawButton(canvas, x + 150, y + 86, 75, 24, "COPY", true, false, false, false);
            UiControls.DrawButton(canvas, x + 235, y + 86, 80, 24, showPassword ? "HIDE" : "SHOW", false, false, false, false);

            // Entropy strength meter (zero per-frame string allocation)
            int strengthScore = CalculateStrength(entry.Password);
            string strengthLabel = strengthScore >= 80 ? "EXCELLENT / VERY STRONG" : (strengthScore >= 50 ? "GOOD" : "WEAK");
            Color strengthColor = strengthScore >= 80 ? GreenColor : (strengthScore >= 50 ? YellowColor : RedColor);

            SmallTextRenderer.Draw(canvas, "ENTROPY & STRENGTH: ", x + 14, y + 120, strengthColor);
            int lblX = x + 134;
            SmallTextRenderer.Draw(canvas, strengthLabel, lblX, y + 120, strengthColor);
            int pctX = lblX + SmallTextRenderer.Width(strengthLabel) + 6;
            SmallTextRenderer.Draw(canvas, "(", pctX, y + 120, strengthColor);
            SmallTextRenderer.DrawUInt(canvas, (ulong)Math.Max(0, strengthScore), pctX + 6, y + 120, strengthColor);
            int closeX = pctX + 6 + (strengthScore >= 100 ? 18 : strengthScore >= 10 ? 12 : 6);
            SmallTextRenderer.Draw(canvas, "%)", closeX, y + 120, strengthColor);

            UiComponents.DrawProgressBar(canvas, x + 14, y + 134, 210, 8, strengthScore, 100, strengthColor);

            // Category & Notes
            SmallTextRenderer.Draw(canvas, "CATEGORY: ", x + 14, y + 152, MutedColor);
            SmallTextRenderer.DrawClipped(canvas, entry.Category, x + 74, y + 152, w - 88, MutedColor);
            SmallTextRenderer.Draw(canvas, "SECURE NOTES:", x + 14, y + 176, MutedColor);
            SmallTextRenderer.Draw(canvas, entry.Notes, x + 14, y + 192, TextColor);

            // Security Info footer
            SmallTextRenderer.Draw(canvas, "Encryption: PBKDF2 + SHA-256 HMAC | Auto-lock: 90 s", x + 14, y + h - 26, MutedColor);

            // Delete button
            DrawBtn(canvas, "DELETE ENTRY", x + w - 95, y + h - 34, 85, 24, RedColor);
        }

        private static int CalculateStrength(string pass)
        {
            if (string.IsNullOrEmpty(pass)) return 0;
            int score = pass.Length * 4;
            bool hasUpper = false, hasLower = false, hasDigit = false, hasSpecial = false;
            for (int i = 0; i < pass.Length; i++)
            {
                if (char.IsUpper(pass[i])) hasUpper = true;
                if (char.IsLower(pass[i])) hasLower = true;
                if (char.IsDigit(pass[i])) hasDigit = true;
                if (!char.IsLetterOrDigit(pass[i])) hasSpecial = true;
            }
            if (hasUpper) score += 12;
            if (hasLower) score += 12;
            if (hasDigit) score += 15;
            if (hasSpecial) score += 20;
            if (pass.Length >= 16) score += 15;
            return Math.Min(100, score);
        }

        private static void DrawBtn(Canvas canvas, string text, int x, int y, int w, int h, Color color)
        {
            UiPainter.RoundedPanel(canvas, x, y, w, h, 3, Panel, Border);
            SmallTextRenderer.DrawCentered(canvas, text, x, y + (h - 7) / 2, w, color);
        }
    }
}
