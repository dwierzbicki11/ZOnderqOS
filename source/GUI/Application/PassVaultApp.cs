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

        private const int InactivityTimeoutSeconds = 90;
        private const int ClipboardTimeoutSeconds = 20;

        private enum VaultMode
        {
            Locked,
            SetupNew,
            SetupConfirm,
            Unlocked,
            ChangeNew,
            ChangeConfirm,
            Unavailable
        }

        private readonly List<PassVaultEntry> entries = new List<PassVaultEntry>(16);
        private int selectedIndex = 0;
        private VaultMode mode = VaultMode.Locked;
        private bool isUnlocked => mode == VaultMode.Unlocked || mode == VaultMode.ChangeNew || mode == VaultMode.ChangeConfirm;

        private static readonly string[] DigitLabels = { "0", "1", "2", "3", "4", "5", "6", "7", "8", "9" };
        private static readonly string[] SecretMaskLabels = BuildMaskLabels(PassVaultFormat.MaxSecretLength);

        // Secret state (never logged)
        private string secretInput = "";
        private string pendingNewSecret = "";
        private string unlockedSecret = "";
        private string vaultSalt = "";
        private int failedAttempts = 0;
        private long lockoutUntilTicks = 0;
        private long lastActivityTicks = 0;
        private long clipboardClearTicks = 0;
        private string lastCopiedPassword = "";

        // Display state
        private bool showPassword = false;
        private string statusMessage = "Enter your master password to unlock the vault.";
        private Color statusColor = AccentColor;
        private string lockSubtitle = "Enter your master password or PIN";

        // Constant strings only: read from Render().
        private string CurrentLockSubtitle
        {
            get
            {
                switch (mode)
                {
                    case VaultMode.SetupConfirm:
                    case VaultMode.ChangeConfirm:
                        return "Confirm the new master password";
                    case VaultMode.ChangeNew:
                        return "Type a new master password (8+ characters)";
                    default:
                        return lockSubtitle;
                }
            }
        }
        private readonly Action closeCallback;
        private readonly IPassVaultFileSystem fileSystem = PassVaultDiskFileSystem.Instance;

        public PassVaultApp(int x, int y, Action onClose) : base("Password Vault")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 580, 420, "Password Vault - Encrypted Storage");
            Window.CloseAction = Close;

            lastActivityTicks = Stopwatch.GetTimestamp();

            // Inspect the vault file only; nothing is created before the user confirms a password.
            LoadVault();
        }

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

        private static string[] BuildMaskLabels(int max)
        {
            string[] labels = new string[max + 1];
            labels[0] = "----";
            var sb = new StringBuilder(max * 2);
            for (int i = 1; i <= max; i++)
            {
                sb.Append('*');
                labels[i] = sb.ToString();
            }
            return labels;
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

        private void RegisterActivity()
        {
            lastActivityTicks = Stopwatch.GetTimestamp();
        }

        private void ClearSecretInput()
        {
            secretInput = "";
        }

        private void LockVault()
        {
            bool vaultExists = mode != VaultMode.SetupNew && mode != VaultMode.SetupConfirm && mode != VaultMode.Unavailable;
            ClearSecretInput();
            pendingNewSecret = "";
            unlockedSecret = "";
            showPassword = false;
            lastCopiedPassword = "";
            clipboardClearTicks = 0;
            entries.Clear();
            if (vaultExists)
            {
                mode = VaultMode.Locked;
                statusMessage = "Vault locked. Enter your master password.";
                statusColor = MutedColor;
            }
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
                ClearSecretInput();
                return;
            }

            if (secretInput.Length == 0)
            {
                statusMessage = "Enter your master password first.";
                statusColor = YellowColor;
                return;
            }

            string candidatePin = secretInput;
            ClearSecretInput();

            // Version-aware verification, integrity check and decryption happen together.
            if (!DecryptVaultData(candidatePin))
                return;

            // Unlock only after secret verification AND integrity verification succeed
            mode = VaultMode.Unlocked;
            failedAttempts = 0;
            lockoutUntilTicks = 0;
            unlockedSecret = candidatePin;
            RegisterActivity();
        }

        private void RegisterFailedAttempt()
        {
            long now = Stopwatch.GetTimestamp();
            long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;
            failedAttempts++;

            if (failedAttempts >= 8)
            {
                lockoutUntilTicks = now + (freq * 60L);
                SecurityLogger.LogEvent("CRITICAL", "Brute-force attack on PassVault! 8 incorrect password attempts.");
                statusMessage = "ALERT: Brute-force attack detected! Locked for 60 seconds.";
            }
            else if (failedAttempts >= 5)
            {
                lockoutUntilTicks = now + (freq * 30L);
                SecurityLogger.LogEvent("WARN", "Multiple incorrect password attempts in PassVault (5 attempts).");
                statusMessage = "5 incorrect attempts! Vault locked for 30 seconds.";
            }
            else if (failedAttempts >= 3)
            {
                lockoutUntilTicks = now + (freq * 5L);
                statusMessage = "3 incorrect attempts! Wait 5 seconds.";
            }
            else
            {
                statusMessage = "Incorrect password! Attempts remaining: " + (3 - failedAttempts);
            }
            statusColor = RedColor;
        }

        // =========================================================================
        // ENCRYPTED STORAGE ENGINE (format and crash-safe persistence: PassVaultFormat.cs)
        // =========================================================================
        private void LoadVault()
        {
            entries.Clear();
            string vaultPath = GetVaultPath(out _);

            try
            {
                if (PassVaultStore.RecoverInterruptedCommit(fileSystem, vaultPath, out string note) && note != null)
                    SecurityLogger.LogEvent("WARN", "PassVault: " + note);

                if (!fileSystem.Exists(vaultPath))
                {
                    if (PassVaultStore.AnyVaultFileExists(fileSystem, vaultPath))
                    {
                        // Leftover .bak/.new that could not be recovered: never replace it with a new vault.
                        mode = VaultMode.Unavailable;
                        statusMessage = "Vault files are damaged. Nothing was overwritten.";
                        statusColor = RedColor;
                        lockSubtitle = "Vault unavailable";
                        return;
                    }

                    mode = VaultMode.SetupNew;
                    lockSubtitle = "Create a master password (" + PassVaultFormat.MinNewSecretLength + "+ characters)";
                    statusMessage = "No vault yet. Type a new master password and press Enter.";
                    statusColor = AccentColor;
                    return;
                }

                string[] lines = fileSystem.ReadAllLines(vaultPath);
                if (!PassVaultFormat.TryReadHeader(lines, out _))
                {
                    mode = VaultMode.Unavailable;
                    lockSubtitle = "Vault unavailable";
                    statusMessage = "Vault file header is corrupted. Nothing was overwritten.";
                    statusColor = RedColor;
                    return;
                }

                mode = VaultMode.Locked;
                lockSubtitle = "Enter your master password or PIN";
                statusMessage = "Enter your master password to unlock the vault.";
                statusColor = AccentColor;
            }
            catch (Exception ex)
            {
                mode = VaultMode.Unavailable;
                lockSubtitle = "Vault unavailable";
                statusMessage = "Vault could not be read. Nothing was overwritten.";
                statusColor = RedColor;
                SecurityLogger.LogEvent("WARN", "PassVault header load failed: " + ex.GetType().Name);
            }
        }

        private bool DecryptVaultData(string pin)
        {
            string vaultPath = GetVaultPath(out _);
            try
            {
                if (!fileSystem.Exists(vaultPath))
                {
                    statusMessage = "Vault file is missing. Reopen Password Vault.";
                    statusColor = RedColor;
                    return false;
                }

                string[] lines = fileSystem.ReadAllLines(vaultPath);
                var loaded = new List<PassVaultEntry>(16);
                PassVaultOpenStatus status = PassVaultFormat.Open(lines, pin, loaded, out string version, out string salt);
                switch (status)
                {
                    case PassVaultOpenStatus.Success:
                        break;
                    case PassVaultOpenStatus.WrongSecret:
                        RegisterFailedAttempt();
                        return false;
                    case PassVaultOpenStatus.IntegrityFailure:
                        statusMessage = "Vault integrity error: stored data was modified!";
                        statusColor = RedColor;
                        SecurityLogger.LogEvent("CRITICAL", "PassVault integrity verification failed! Database tampering detected.");
                        return false;
                    case PassVaultOpenStatus.UnsupportedVersion:
                        statusMessage = "Unsupported vault file version!";
                        statusColor = RedColor;
                        return false;
                    default:
                        statusMessage = "Vault file is corrupted. Nothing was overwritten.";
                        statusColor = RedColor;
                        return false;
                }

                entries.Clear();
                entries.AddRange(loaded);
                selectedIndex = entries.Count == 0 ? 0 : Math.Min(selectedIndex, entries.Count - 1);
                vaultSalt = salt;
                statusMessage = "Vault unlocked successfully.";
                statusColor = GreenColor;

                if (version == PassVaultFormat.HeaderV2)
                {
                    // Upgrade the weak v2 container. The v2 file stays in place unless the
                    // v4 copy is written and verified first.
                    if (SaveEncryptedVault(pin, salt))
                        statusMessage = "Vault unlocked and upgraded to the current format.";
                    else
                        statusMessage = "Vault unlocked. Format upgrade failed; legacy file kept.";
                }
                return true;
            }
            catch (Exception ex)
            {
                statusMessage = "Vault could not be decrypted. Nothing was overwritten.";
                statusColor = RedColor;
                SecurityLogger.LogEvent("WARN", "PassVault decrypt failed: " + ex.GetType().Name);
                return false;
            }
        }

        /// <summary>
        /// Persists the current entries. Returns false (and sets an error status) when the
        /// vault was not durably written; the previous vault file is then left in place.
        /// </summary>
        private bool SaveEncryptedVault(string pin, string salt)
        {
            string vaultPath = GetVaultPath(out string owner);
            string nonce = Crypto.GenerateSalt();
            PassVaultSaveResult result = PassVaultStore.Save(fileSystem, vaultPath, entries, pin, salt, nonce);
            if (!result.Succeeded)
            {
                statusMessage = result.Message;
                statusColor = RedColor;
                SecurityLogger.LogEvent("WARN", "PassVault save failed: " + result.Status);
                return false;
            }

            try
            {
                // Protect permissions: 600 for active owner
                PermissionManager.SetPermission(vaultPath, owner, 600);
            }
            catch (Exception ex)
            {
                SecurityLogger.LogEvent("WARN", "PassVault permission update failed: " + ex.GetType().Name);
            }
            return true;
        }

        private bool SaveEncryptedVault()
        {
            return SaveEncryptedVault(unlockedSecret, vaultSalt);
        }

        private void CreateNewVault(string secret)
        {
            string vaultPath = GetVaultPath(out _);
            if (PassVaultStore.AnyVaultFileExists(fileSystem, vaultPath))
            {
                mode = VaultMode.Unavailable;
                statusMessage = "A vault file already exists. Nothing was overwritten.";
                statusColor = RedColor;
                return;
            }

            entries.Clear();
            string salt = Crypto.GenerateSalt();
            if (!SaveEncryptedVault(secret, salt))
            {
                mode = VaultMode.SetupNew;
                pendingNewSecret = "";
                return;
            }

            vaultSalt = salt;
            unlockedSecret = secret;
            pendingNewSecret = "";
            mode = VaultMode.Unlocked;
            failedAttempts = 0;
            selectedIndex = 0;
            statusMessage = PassVaultFormat.IsDigitsOnly(secret)
                ? "Vault created. Note: a numeric-only PIN is weaker than a passphrase."
                : "Vault created and encrypted.";
            statusColor = GreenColor;
            lockSubtitle = "Enter your master password or PIN";
            SecurityLogger.LogEvent("INFO", "PassVault created.");
            RegisterActivity();
        }

        private void ChangeMasterSecret(string newSecret)
        {
            string newSalt = Crypto.GenerateSalt();
            if (!SaveEncryptedVault(newSecret, newSalt))
            {
                // In-memory secret stays the old one, matching the vault still on disk.
                mode = VaultMode.Unlocked;
                pendingNewSecret = "";
                return;
            }

            unlockedSecret = newSecret;
            vaultSalt = newSalt;
            pendingNewSecret = "";
            mode = VaultMode.Unlocked;
            statusMessage = "Master password changed and vault re-encrypted.";
            statusColor = GreenColor;
            SecurityLogger.LogEvent("INFO", "PassVault master password updated successfully.");
        }

        // =========================================================================
        // INPUT & EVENTS
        // =========================================================================
        private bool AcceptsSecretInput =>
            mode == VaultMode.Locked || mode == VaultMode.SetupNew || mode == VaultMode.SetupConfirm ||
            mode == VaultMode.ChangeNew || mode == VaultMode.ChangeConfirm;

        private void AppendSecretChar(char c)
        {
            if (!PassVaultFormat.IsAllowedSecretChar(c) || secretInput.Length >= PassVaultFormat.MaxSecretLength)
                return;
            secretInput += c;
        }

        private void SubmitSecret()
        {
            switch (mode)
            {
                case VaultMode.Locked:
                    UnlockVault();
                    return;

                case VaultMode.SetupNew:
                case VaultMode.ChangeNew:
                {
                    if (!PassVaultFormat.ValidateNewSecret(secretInput, null, out string error))
                    {
                        statusMessage = error;
                        statusColor = RedColor;
                        ClearSecretInput();
                        return;
                    }
                    pendingNewSecret = secretInput;
                    ClearSecretInput();
                    mode = mode == VaultMode.SetupNew ? VaultMode.SetupConfirm : VaultMode.ChangeConfirm;
                    statusMessage = "Confirm the new master password and press Enter.";
                    statusColor = YellowColor;
                    return;
                }

                case VaultMode.SetupConfirm:
                case VaultMode.ChangeConfirm:
                {
                    bool setup = mode == VaultMode.SetupConfirm;
                    string confirmation = secretInput;
                    ClearSecretInput();
                    if (!PassVaultFormat.ValidateNewSecret(pendingNewSecret, confirmation, out string error))
                    {
                        pendingNewSecret = "";
                        mode = setup ? VaultMode.SetupNew : VaultMode.ChangeNew;
                        statusMessage = error;
                        statusColor = RedColor;
                        return;
                    }
                    if (setup)
                        CreateNewVault(pendingNewSecret);
                    else
                        ChangeMasterSecret(pendingNewSecret);
                    return;
                }
            }
        }

        private void CancelSecretEntry()
        {
            ClearSecretInput();
            pendingNewSecret = "";
            if (mode == VaultMode.ChangeNew || mode == VaultMode.ChangeConfirm)
            {
                mode = VaultMode.Unlocked;
                statusMessage = "Password change cancelled.";
                statusColor = MutedColor;
            }
            else if (mode == VaultMode.SetupConfirm)
            {
                mode = VaultMode.SetupNew;
                statusMessage = "Type a new master password and press Enter.";
                statusColor = AccentColor;
            }
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            if (key == null)
                return;

            RegisterActivity();

            if (key.Key == ConsoleKeyEx.Escape)
            {
                if (mode == VaultMode.ChangeNew || mode == VaultMode.ChangeConfirm || mode == VaultMode.SetupConfirm)
                {
                    CancelSecretEntry();
                    return;
                }
                Close();
                return;
            }

            if (AcceptsSecretInput)
            {
                if (key.Key == ConsoleKeyEx.Backspace)
                {
                    if (secretInput.Length > 0)
                        secretInput = secretInput.Substring(0, secretInput.Length - 1);
                    return;
                }

                if (key.Key == ConsoleKeyEx.Enter)
                {
                    SubmitSecret();
                    return;
                }

                // No auto-submit on a fixed length: passwords may be longer than 4 characters.
                AppendSecretChar(key.KeyChar);
                return;
            }

            if (mode != VaultMode.Unlocked)
                return;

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

                // Lock / setup screen keypad (aligned with RenderLockScreen coordinates)
                if (mode != VaultMode.Unlocked)
                {
                    if (!AcceptsSecretInput)
                        return;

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
                            AppendSecretChar((char)('0' + n));
                            return;
                        }
                    }

                    int lastY = padY + 3 * (bH + 6);
                    // Button '0'
                    if (Hit(mouseX, mouseY, padX + bW + 8, lastY, bW, bH))
                    {
                        AppendSecretChar('0');
                        return;
                    }

                    // Button 'C' (Clear)
                    if (Hit(mouseX, mouseY, padX, lastY, bW, bH))
                    {
                        ClearSecretInput();
                        return;
                    }

                    // Button 'OK'
                    if (Hit(mouseX, mouseY, padX + 2 * (bW + 8), lastY, bW, bH))
                    {
                        SubmitSecret();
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
                // [GEN PASSWORD]
                if (Hit(mouseX, mouseY, contentX + 107, tbY + 2, 120, 24))
                {
                    GenerateNewPassword();
                    return;
                }
                // [CHANGE KEY]
                if (Hit(mouseX, mouseY, contentX + 233, tbY + 2, 90, 24))
                {
                    PromptChangePin();
                    return;
                }
                // [LOCK VAULT]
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

                // [SHOW / HIDE] password
                if (Hit(mouseX, mouseY, detailsX + 235, bodyY + 86, 80, 24))
                {
                    showPassword = !showPassword;
                    return;
                }

                // [COPY] with auto-clear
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

                // [DELETE] entry
                if (Hit(mouseX, mouseY, detailsX + detailsW - 95, bodyY + bodyH - 34, 85, 24))
                {
                    if (selectedIndex >= 0 && selectedIndex < entries.Count)
                    {
                        int removedIndex = selectedIndex;
                        PassVaultEntry removed = entries[removedIndex];
                        entries.RemoveAt(removedIndex);
                        if (SaveEncryptedVault())
                        {
                            selectedIndex = Math.Max(0, removedIndex - 1);
                            statusMessage = "Entry deleted: " + removed.Title;
                            statusColor = YellowColor;
                        }
                        else
                        {
                            entries.Insert(removedIndex, removed);
                        }
                    }
                    return;
                }
            }
        }

        private static bool Hit(int mx, int my, int x, int y, int w, int h)
        {
            return mx >= x && mx < x + w && my >= y && my < y + h;
        }

        private static void FillSecureRandom(byte[] buffer)
        {
            global::ZonderqOS.SystemCore.Networking.CryptoRandom.Fill(buffer, 0, buffer.Length);
        }

        private void AddNewEntry()
        {
            if (!PassVaultFormat.TryGeneratePassword(16, FillSecureRandom, out string password, out string error))
            {
                statusMessage = error;
                statusColor = RedColor;
                return;
            }

            PassVaultEntry newEntry;
            newEntry.Title = "New Account #" + (entries.Count + 1);
            newEntry.Username = "user";
            newEntry.Password = password;
            newEntry.Category = "System";
            newEntry.Notes = "Created " + DateTime.UtcNow.ToString("dd.MM.yyyy");

            entries.Add(newEntry);
            if (!SaveEncryptedVault())
            {
                entries.RemoveAt(entries.Count - 1);
                return;
            }

            selectedIndex = entries.Count - 1;
            showPassword = true;
            statusMessage = "New entry added and encrypted: " + newEntry.Title;
            statusColor = AccentColor;
        }

        private void GenerateNewPassword()
        {
            if (selectedIndex < 0 || selectedIndex >= entries.Count)
                return;

            if (!PassVaultFormat.TryGeneratePassword(18, FillSecureRandom, out string newPass, out string error))
            {
                statusMessage = error;
                statusColor = RedColor;
                return;
            }

            PassVaultEntry previous = entries[selectedIndex];
            PassVaultEntry cur = previous;
            cur.Password = newPass;
            entries[selectedIndex] = cur;
            if (!SaveEncryptedVault())
            {
                entries[selectedIndex] = previous;
                return;
            }

            showPassword = true;
            statusMessage = "Generated a new strong password (18 characters)!";
            statusColor = GreenColor;
        }

        private void PromptChangePin()
        {
            mode = VaultMode.ChangeNew;
            ClearSecretInput();
            pendingNewSecret = "";
            statusMessage = "Type a new master password (" + PassVaultFormat.MinNewSecretLength + "+ characters), Enter=next, Esc=cancel";
            statusColor = YellowColor;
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

            if (mode != VaultMode.Unlocked)
            {
                RenderLockScreen(canvas, contentX, contentY, contentWidth, contentHeight);
                return;
            }

            // Top Toolbar
            int tbY = contentY + 6;
            UiComponents.DrawToolbarStrip(canvas, contentX + 4, tbY, contentWidth - 8, 30);

            UiControls.DrawButton(canvas, contentX + 6, tbY + 3, 95, 24, "+ NEW ENTRY", true, false, false, false);
            UiControls.DrawButton(canvas, contentX + 107, tbY + 3, 120, 24, "GEN PASSWORD", false, false, false, false);
            UiControls.DrawButton(canvas, contentX + 233, tbY + 3, 90, 24, "CHANGE KEY", false, false, false, false);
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
                CurrentLockSubtitle, AccentColor);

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

            int maskIdx = Math.Min(secretInput.Length, 16); // box fits 16 mask glyphs
            ModernFontAtlas.DrawTextCentered(canvas, SecretMaskLabels[maskIdx], pinBoxX, pinBoxY + 7, pinBoxW, ModernFontSize.Body, GoldColor, SystemTheme.InputBackground);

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

            if (entries.Count == 0)
            {
                SmallTextRenderer.Draw(canvas, "No entries yet.", x + 10, y + 12, MutedColor);
                SmallTextRenderer.Draw(canvas, "Use + NEW ENTRY to add one.", x + 10, y + 26, MutedColor);
                return;
            }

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

            PassVaultEntry entry = entries[selectedIndex];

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
