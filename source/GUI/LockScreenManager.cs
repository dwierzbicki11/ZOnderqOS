using System;
using System.Drawing;
using System.Threading;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Graphics.Fonts;
using Cosmos.Kernel.System.Input;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// Full-screen session lock. Open applications stay alive only while the same user
    /// unlocks the session. Choosing another user ends the session first, preventing the
    /// next account from inheriting windows or data from the previous desktop.
    /// </summary>
    public static class LockScreenManager
    {
        private static CursorDamageRenderer cursorDamageRenderer;
        private static Canvas cursorDamageCanvas;
        private static readonly LockScreen ReusableScreen = new LockScreen();

        internal static void ClearSessionResources()
        {
            cursorDamageRenderer = null;
            cursorDamageCanvas = null;
            ReusableScreen.ClearSessionState();
        }

        public static bool Run(Canvas canvas)
        {
            if (canvas == null || !SecurityContext.IsAuthenticated ||
                string.IsNullOrEmpty(SecurityContext.CurrentUser))
                return false;

            try
            {
                MouseManager.SetScreenSize(canvas.Width, canvas.Height);
                ReusableScreen.Reset((int)canvas.Width, (int)canvas.Height,
                    SecurityContext.CurrentUser);
                LockScreen screen = ReusableScreen;

                if (cursorDamageRenderer == null || !ReferenceEquals(cursorDamageCanvas, canvas))
                {
                    cursorDamageCanvas = canvas;
                    cursorDamageRenderer = new CursorDamageRenderer(canvas);
                }
                else
                {
                    cursorDamageRenderer.Reset();
                }

                bool previousLeft = MouseManager.LeftButton;
                int previousMouseX = (int)MouseManager.X;
                int previousMouseY = (int)MouseManager.Y;

                screen.Render(canvas);
                cursorDamageRenderer.DrawAfterScene(previousMouseX, previousMouseY);
                canvas.Display();

                while (!screen.Unlocked && SecurityContext.IsAuthenticated)
                {
                    bool keyboardActivity = false;

                    while (KeyboardManager.TryReadKey(out KeyEvent? key))
                    {
                        if (key == null)
                            continue;

                        keyboardActivity = true;
                        screen.HandleKeyboard(key);
                        if (screen.Unlocked || !SecurityContext.IsAuthenticated)
                            break;
                    }

                    int mouseX = (int)MouseManager.X;
                    int mouseY = (int)MouseManager.Y;
                    bool currentLeft = MouseManager.LeftButton;
                    bool pointerMoved = mouseX != previousMouseX || mouseY != previousMouseY;
                    bool buttonChanged = currentLeft != previousLeft;

                    if (!screen.Unlocked && SecurityContext.IsAuthenticated)
                        screen.HandleMouse(mouseX, mouseY, currentLeft, previousLeft);

                    previousLeft = currentLeft;
                    previousMouseX = mouseX;
                    previousMouseY = mouseY;

#if !ZONDERQ_ARCH_ARM64
                    global::ZonderqOS.Platform.X64.SerialMemoryTelemetry.SampleIfDue(
                        System.Diagnostics.Stopwatch.GetTimestamp(), System.Diagnostics.Stopwatch.Frequency);
#endif

                    if (!screen.Unlocked && SecurityContext.IsAuthenticated)
                    {
                        bool cursorOnly = pointerMoved && !keyboardActivity && !buttonChanged && !currentLeft;
                        if (cursorOnly && cursorDamageRenderer != null &&
                            cursorDamageRenderer.TryMove(mouseX, mouseY))
                        {
                            // Only the two 24x28 cursor damage rectangles were repainted.
                        }
                        else if (keyboardActivity || pointerMoved || buttonChanged)
                        {
                            cursorDamageRenderer?.Reset();
                            screen.Render(canvas);
                            if (cursorDamageRenderer != null)
                                cursorDamageRenderer.DrawAfterScene(mouseX, mouseY);
                            else
                                Cursor.Draw(canvas, mouseX, mouseY);
                            canvas.Display();
                        }
                    }

                    if (keyboardActivity || pointerMoved || buttonChanged)
                        Thread.Sleep(15);
                    else
                        Thread.Sleep(25);
                }

                screen.ClearSensitiveData();
                return screen.Unlocked && SecurityContext.IsAuthenticated;
            }
            catch (Exception ex)
            {
                WriteMessage.WriteError("Lock screen failed: " + ex.Message, "AUTH");
                return false;
            }
            finally
            {
                ReusableScreen.ClearSensitiveData();
            }
        }

        private sealed class LockScreen
        {
            private const int MaxPasswordLength = 128;
            private const string PasswordMask =
                "********************************************************************************************************************************";

            private static Color Background => SystemTheme.Surface;
            private static Color TopBand => SystemTheme.WindowTitlebar;
            private static Color Card => SystemTheme.SurfaceElevated;
            private static Color CardAlt => SystemTheme.ButtonBackground;
            private static Color Border => SystemTheme.Border;
            private static Color Text => SystemTheme.PrimaryText;
            private static Color Muted => SystemTheme.MutedText;
            private static Color Good => SystemTheme.Success;
            private static Color Warning => SystemTheme.Warning;
            private static Color Danger => SystemTheme.Error;

            private int screenWidth;
            private int screenHeight;
            private string username = string.Empty;
            private readonly char[] password = new char[MaxPasswordLength];

            private int passwordLength;
            private string status = "SESSION LOCKED";
            private Color statusColor = Muted;
            private string cachedUserForLogs = string.Empty;
            private string cachedSwitchLog = "Switch-user requested from lock screen.";
            private string cachedFailedUnlockLog = "Failed graphical unlock attempt.";
            private int cachedWaitSeconds = -1;
            private string cachedWaitStatus = string.Empty;
            private int cachedLockSeconds = -1;
            private string cachedLockStatus = string.Empty;

            public bool Unlocked { get; private set; }

            public LockScreen()
            {
            }

            public void Reset(int width, int height, string currentUser)
            {
                screenWidth = width;
                screenHeight = height;
                username = currentUser ?? string.Empty;
                ClearPassword();
                Unlocked = false;
                status = "SESSION LOCKED";
                statusColor = Muted;
            }

            public void ClearSensitiveData()
            {
                ClearPassword();
            }

            public void ClearSessionState()
            {
                ClearPassword();
                username = string.Empty;
                cachedUserForLogs = string.Empty;
                cachedSwitchLog = "Switch-user requested from lock screen.";
                cachedFailedUnlockLog = "Failed graphical unlock attempt.";
                cachedWaitSeconds = -1;
                cachedWaitStatus = string.Empty;
                cachedLockSeconds = -1;
                cachedLockStatus = string.Empty;
                Unlocked = false;
                status = "SESSION LOCKED";
                statusColor = Muted;
            }

            public void HandleKeyboard(KeyEvent key)
            {
                if (key == null || Unlocked)
                    return;

                if (key.Key == ConsoleKeyEx.Backspace)
                {
                    if (passwordLength > 0)
                    {
                        passwordLength--;
                        password[passwordLength] = '\0';
                    }
                    return;
                }

                if (key.Key == ConsoleKeyEx.Delete || key.Key == ConsoleKeyEx.Escape)
                {
                    ClearPassword();
                    SetStatus("ENTER PASSWORD TO UNLOCK", Muted);
                    return;
                }

                if (key.Key == ConsoleKeyEx.Enter)
                {
                    Authenticate();
                    return;
                }

                char ch = key.KeyChar;
                if (ch >= 32 && ch <= 126 && passwordLength < MaxPasswordLength)
                {
                    password[passwordLength++] = ch;
                    SetStatus("ENTER UNLOCKS SESSION", Muted);
                }
            }

            private struct ScreenLayout
            {
                public bool Compact;
                public int TopBandHeight;
                public int TopIconX;
                public int TopIconY;
                public int TopIconSize;
                public int TopTitleX;
                public int TopTitleY;
                public int TopSubX;
                public int TopSubY;

                public int CardX;
                public int CardY;
                public int CardWidth;
                public int CardHeight;
                public int HeaderIconX;
                public int HeaderIconY;
                public int HeaderIconSize;
                public int HeaderTitleX;
                public int HeaderTitleY;
                public int HeaderSubX;
                public int HeaderSubY;

                public int FieldX;
                public int FieldWidth;
                public int UserLabelY;
                public int UserBoxY;
                public int UserBoxHeight;
                public int PassLabelY;
                public int PassBoxY;
                public int PassBoxHeight;
                public int UnlockBtnY;
                public int UnlockBtnHeight;
                public int SwitchBtnY;
                public int SwitchBtnHeight;
                public int StatusBoxY;
                public int StatusBoxHeight;

                public int HintX;
                public int HintY;
                public int HintMaxWidth;
                public int PowerBtnY;
                public int PowerBtnHeight;
                public int RebootX;
                public int RebootWidth;
                public int ShutdownX;
                public int ShutdownWidth;
            }

            private ScreenLayout GetLayout()
            {
                ScreenLayout l = default(ScreenLayout);
                bool compact = screenHeight < 560 || screenWidth < 560;
                l.Compact = compact;

                if (compact)
                {
                    l.TopBandHeight = 56;
                    l.TopIconX = 20;
                    l.TopIconY = 10;
                    l.TopIconSize = 34;
                    l.TopTitleX = 64;
                    l.TopTitleY = 10;
                    l.TopSubX = 64;
                    l.TopSubY = 34;

                    l.PowerBtnHeight = 34;
                    l.PowerBtnY = screenHeight - 48;
                    l.RebootWidth = 92;
                    l.ShutdownWidth = 100;
                    l.RebootX = screenWidth - 226;
                    l.ShutdownX = screenWidth - 124;
                    l.HintX = 20;
                    l.HintY = l.PowerBtnY + (l.PowerBtnHeight - 7) / 2;
                    l.HintMaxWidth = System.Math.Max(60, l.RebootX - l.HintX - 10);

                    l.CardWidth = System.Math.Min(520, System.Math.Max(300, screenWidth - 24));
                    l.CardHeight = 336;
                    int availTop = l.TopBandHeight;
                    int availHeight = System.Math.Max(l.CardHeight, l.PowerBtnY - availTop);
                    l.CardX = (screenWidth - l.CardWidth) / 2;
                    l.CardY = availTop + (availHeight - l.CardHeight) / 2;

                    l.HeaderIconX = l.CardX + 30;
                    l.HeaderIconY = l.CardY + 18;
                    l.HeaderIconSize = 40;
                    l.HeaderTitleX = l.CardX + 84;
                    l.HeaderTitleY = l.CardY + 17;
                    l.HeaderSubX = l.CardX + 86;
                    l.HeaderSubY = l.CardY + 46;

                    l.FieldX = l.CardX + 40;
                    l.FieldWidth = l.CardWidth - 80;
                    l.UserLabelY = l.CardY + 72;
                    l.UserBoxY = l.CardY + 84;
                    l.UserBoxHeight = 36;
                    l.PassLabelY = l.CardY + 130;
                    l.PassBoxY = l.CardY + 142;
                    l.PassBoxHeight = 38;
                    l.UnlockBtnY = l.CardY + 194;
                    l.UnlockBtnHeight = 40;
                    l.SwitchBtnY = l.CardY + 244;
                    l.SwitchBtnHeight = 36;
                    l.StatusBoxY = l.CardY + 290;
                    l.StatusBoxHeight = 24;
                    return l;
                }

                l.TopBandHeight = 86;
                l.TopIconX = 28;
                l.TopIconY = 22;
                l.TopIconSize = 40;
                l.TopTitleX = 84;
                l.TopTitleY = 18;
                l.TopSubX = 86;
                l.TopSubY = 56;

                l.PowerBtnHeight = 42;
                l.PowerBtnY = screenHeight - 66;
                l.RebootWidth = 102;
                l.ShutdownWidth = 116;
                l.RebootX = screenWidth - 248;
                l.ShutdownX = screenWidth - 138;
                l.HintX = 28;
                l.HintY = screenHeight - 38;
                l.HintMaxWidth = System.Math.Max(60, l.RebootX - l.HintX - 16);

                l.CardWidth = 520;
                l.CardHeight = 420;
                l.CardX = (screenWidth - l.CardWidth) / 2;
                l.CardY = (screenHeight - l.CardHeight) / 2;

                l.HeaderIconX = l.CardX + 36;
                l.HeaderIconY = l.CardY + 35;
                l.HeaderIconSize = 54;
                l.HeaderTitleX = l.CardX + 112;
                l.HeaderTitleY = l.CardY + 34;
                l.HeaderSubX = l.CardX + 114;
                l.HeaderSubY = l.CardY + 75;

                l.FieldX = l.CardX + 48;
                l.FieldWidth = 424;
                l.UserLabelY = l.CardY + 123;
                l.UserBoxY = l.CardY + 143;
                l.UserBoxHeight = 46;
                l.PassLabelY = l.CardY + 202;
                l.PassBoxY = l.CardY + 222;
                l.PassBoxHeight = 46;
                l.UnlockBtnY = l.CardY + 286;
                l.UnlockBtnHeight = 50;
                l.SwitchBtnY = l.CardY + 344;
                l.SwitchBtnHeight = 42;
                l.StatusBoxY = l.CardY + 393;
                l.StatusBoxHeight = 22;
                return l;
            }

            public void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked)
            {
                if (Unlocked || !leftClicked || leftWasClicked)
                    return;

                ScreenLayout layout = GetLayout();

                if (Hit(mouseX, mouseY, layout.FieldX, layout.UnlockBtnY, layout.FieldWidth, layout.UnlockBtnHeight))
                {
                    Authenticate();
                    return;
                }

                if (Hit(mouseX, mouseY, layout.FieldX, layout.SwitchBtnY, layout.FieldWidth, layout.SwitchBtnHeight))
                {
                    ClearPassword();
                    EnsureCachedUserLogs();
                    SecurityLogger.LogEvent("INFO", cachedSwitchLog);
                    UserProfileManager.RememberLastUser(username);
                    UserManager.EndSession();
                    return;
                }

                if (Hit(mouseX, mouseY, layout.RebootX, layout.PowerBtnY, layout.RebootWidth, layout.PowerBtnHeight))
                {
                    ClearPassword();
                    global::ZonderqOS.SystemCore.SystemPower.Reboot("gui-reboot");
                    return;
                }

                if (Hit(mouseX, mouseY, layout.ShutdownX, layout.PowerBtnY, layout.ShutdownWidth, layout.PowerBtnHeight))
                {
                    ClearPassword();
                    global::ZonderqOS.SystemCore.SystemPower.Shutdown("gui-shutdown");
                }
            }

            public void Render(Canvas canvas)
            {
                ScreenLayout layout = GetLayout();

                // Rich zero-allocation theme-aware layered backdrop across all 8 themes
                UiControls.DrawThemeBackdrop(canvas, screenWidth, screenHeight);

                // Sleek top brand & live clock bar
                canvas.DrawFilledRectangle(TopBand, 0, 0, screenWidth, layout.TopBandHeight);
                canvas.DrawFilledRectangle(Border, 0, layout.TopBandHeight - 1, screenWidth, 1);

                UiControls.DrawZonderqEmblem(canvas, layout.TopIconX, layout.TopIconY, layout.TopIconSize, true);
                UiTypography.DisplayHeading(canvas, "ZOnderqOS", layout.TopTitleX, layout.TopTitleY,
                    240, Text, TopBand);
                UiTypography.Caption(canvas, "Session Locked  |  Applications Preserved",
                    layout.TopSubX, layout.TopSubY, 340, Muted, TopBand);

                if (screenWidth >= 560)
                {
                    DateTime now = DateTime.UtcNow.AddHours(global::ZonderqOS.SystemSettings.TimeZoneOffsetHours);
                    int pillW = 132;
                    int pillH = 34;
                    int pillX = screenWidth - pillW - 24;
                    int pillY = (layout.TopBandHeight - pillH) / 2;
                    UiPainter.RoundedPanel(canvas, pillX, pillY, pillW, pillH, 10, CardAlt, Border);
                    ModernFontAtlas.DrawTimeCentered(canvas, now.Hour, now.Minute, now.Second, false,
                        pillX + 6, pillY + 9, 60, ModernFontSize.Body, Text, CardAlt);
                    ModernFontAtlas.DrawDateCentered(canvas, now.Day, now.Month,
                        pillX + 68, pillY + 10, 56, ModernFontSize.Small, Muted, CardAlt);
                }

                // Centered elevated modern V3 lock card
                UiPainter.Shadow(canvas, layout.CardX, layout.CardY, layout.CardWidth, layout.CardHeight,
                    UiMetrics.WindowRadius);
                UiPainter.RoundedPanel(canvas, layout.CardX, layout.CardY, layout.CardWidth, layout.CardHeight,
                    UiMetrics.WindowRadius, Card, SystemTheme.AccentBorder);
                canvas.DrawFilledRectangle(SystemTheme.Accent, layout.CardX + 16, layout.CardY + 1,
                    layout.CardWidth - 32, 3);

                // User Avatar Badge + Session Locked Heading
                string initial = !string.IsNullOrEmpty(username) ? username.Substring(0, 1).ToUpperInvariant() : "Z";
                UiPainter.RoundedPanel(canvas, layout.HeaderIconX, layout.HeaderIconY,
                    layout.HeaderIconSize, layout.HeaderIconSize, layout.HeaderIconSize / 2,
                    SystemTheme.AccentSoft, SystemTheme.AccentBorder);
                ModernFontAtlas.DrawTextCentered(canvas, initial, layout.HeaderIconX,
                    layout.HeaderIconY + (layout.HeaderIconSize - 20) / 2,
                    layout.HeaderIconSize, ModernFontSize.Heading, SystemTheme.Accent, SystemTheme.AccentSoft);

                UiTypography.DisplayHeading(canvas, "Session Locked", layout.HeaderTitleX, layout.HeaderTitleY,
                    layout.CardX + layout.CardWidth - 20 - layout.HeaderTitleX, Text, Card);
                ModernFontAtlas.DrawTextClipped(canvas, "Open applications remain active in memory",
                    layout.HeaderSubX, layout.HeaderSubY,
                    layout.CardX + layout.CardWidth - 20 - layout.HeaderSubX, ModernFontSize.Small, Muted, Card);

                UiTypography.Caption(canvas, "ACTIVE USER", layout.FieldX, layout.UserLabelY - 4,
                    layout.FieldWidth, Muted, Card);
                UiPainter.RoundedPanel(canvas, layout.FieldX, layout.UserBoxY, layout.FieldWidth, layout.UserBoxHeight,
                    UiMetrics.ButtonRadius, CardAlt, Border);
                int userTextY = layout.UserBoxY + (layout.UserBoxHeight - 15) / 2;
                ModernFontAtlas.DrawTextClipped(canvas, username,
                    layout.FieldX + 14, userTextY, layout.FieldWidth - 28, ModernFontSize.Body, Text, CardAlt);

                UiTypography.Caption(canvas, "PASSWORD", layout.FieldX, layout.PassLabelY - 4,
                    layout.FieldWidth, Muted, Card);
                Color passBg = SystemTheme.InputBackground;
                UiPainter.RoundedPanel(canvas, layout.FieldX, layout.PassBoxY, layout.FieldWidth, layout.PassBoxHeight,
                    UiMetrics.ButtonRadius, passBg, SystemTheme.AccentBorder);
                canvas.DrawFilledRectangle(SystemTheme.Accent, layout.FieldX + 10, layout.PassBoxY + layout.PassBoxHeight - 2,
                    layout.FieldWidth - 20, 2);

                int passTextY = layout.PassBoxY + (layout.PassBoxHeight - 15) / 2;
                if (passwordLength == 0)
                {
                    ModernFontAtlas.DrawTextClipped(canvas, "Enter password to unlock",
                        layout.FieldX + 14, passTextY, layout.FieldWidth - 28, ModernFontSize.Body, Muted, passBg);
                }
                else
                {
                    int maxVisible = System.Math.Max(1, (layout.FieldWidth - 30) / 10);
                    int visible = System.Math.Min(passwordLength, System.Math.Min(maxVisible, 36));
                    int dotY = layout.PassBoxY + (layout.PassBoxHeight - 7) / 2;
                    for (int i = 0; i < visible; i++)
                        UiPainter.RoundedFill(canvas, layout.FieldX + 14 + i * 10, dotY, 7, 7, 3, Text);
                }

                UiControls.DrawButton(canvas, layout.FieldX, layout.UnlockBtnY,
                    layout.FieldWidth, layout.UnlockBtnHeight,
                    "Unlock Session", IconType.Play,
                    passwordLength > 0 ? UiButtonVariant.Primary : UiButtonVariant.Secondary, false);

                UiControls.DrawButton(canvas, layout.FieldX, layout.SwitchBtnY,
                    layout.FieldWidth, layout.SwitchBtnHeight,
                    "Switch User", IconType.Start, UiButtonVariant.Secondary, false);

                UiPainter.RoundedPanel(canvas, layout.FieldX, layout.StatusBoxY,
                    layout.FieldWidth, layout.StatusBoxHeight, 6, CardAlt, Border);
                int statusTextY = layout.StatusBoxY + (layout.StatusBoxHeight - 14) / 2;
                UiPainter.RoundedFill(canvas, layout.FieldX + 11, layout.StatusBoxY + (layout.StatusBoxHeight - 6) / 2, 6, 6, 3, statusColor);
                ModernFontAtlas.DrawTextClipped(canvas, status,
                    layout.FieldX + 24, statusTextY, layout.FieldWidth - 34, ModernFontSize.Small, statusColor, CardAlt);

                ModernFontAtlas.DrawTextClipped(canvas,
                    "Ctrl+Alt+L locks the desktop without closing running applications.",
                    layout.HintX, layout.HintY - 3, layout.HintMaxWidth, ModernFontSize.Small, Muted, Background);
                RenderPowerButton(canvas, layout.RebootX, layout.PowerBtnY,
                    layout.RebootWidth, layout.PowerBtnHeight, "Restart", IconType.Reboot, false);
                RenderPowerButton(canvas, layout.ShutdownX, layout.PowerBtnY,
                    layout.ShutdownWidth, layout.PowerBtnHeight, "Shut Down", IconType.Shutdown, true);
            }

            private void Authenticate()
            {
                if (passwordLength <= 0)
                {
                    SetStatus("PASSWORD IS REQUIRED", Danger);
                    return;
                }

                int retryAfter;
                if (!AuthenticationGuard.CanAttempt(username, out retryAfter))
                {
                    ClearPassword();
                    SetStatus(GetWaitStatus(retryAfter), Danger);
                    return;
                }

                bool ok;
                try
                {
                    ok = UserManager.ValidateCredentialsChars(username, password, passwordLength);
                }
                catch
                {
                    ok = false;
                }
                finally
                {
                    ClearPassword();
                }

                if (ok)
                {
                    AuthenticationGuard.RecordSuccess(username);
                    Unlocked = true;
                    SetStatus("UNLOCKED", Good);
                    return;
                }

                AuthenticationGuard.RecordFailure(username);
                retryAfter = AuthenticationGuard.GetRetryAfterSeconds(username);
                EnsureCachedUserLogs();
                SecurityLogger.LogSessionUnlockFailure(cachedFailedUnlockLog, retryAfter > 0);
                if (retryAfter > 0)
                    SetStatus(GetLockStatus(retryAfter), Danger);
                else
                    SetStatus("INCORRECT PASSWORD", Danger);
            }

            private void EnsureCachedUserLogs()
            {
                string user = username ?? string.Empty;
                if (!string.Equals(cachedUserForLogs, user, StringComparison.Ordinal))
                {
                    cachedUserForLogs = user;
                    cachedSwitchLog = "Switch-user requested from lock screen by '" + user + "'.";
                    cachedFailedUnlockLog = "Failed graphical unlock attempt for user '" + user + "'.";
                }
            }

            private string GetWaitStatus(int retryAfter)
            {
                if (retryAfter != cachedWaitSeconds || string.IsNullOrEmpty(cachedWaitStatus))
                {
                    cachedWaitSeconds = retryAfter;
                    cachedWaitStatus = "TOO MANY ATTEMPTS - WAIT " + retryAfter + " S";
                }
                return cachedWaitStatus;
            }

            private string GetLockStatus(int retryAfter)
            {
                if (retryAfter != cachedLockSeconds || string.IsNullOrEmpty(cachedLockStatus))
                {
                    cachedLockSeconds = retryAfter;
                    cachedLockStatus = "INCORRECT PASSWORD - LOCKED FOR " + retryAfter + " S";
                }
                return cachedLockStatus;
            }

            private void ClearPassword()
            {
                Array.Clear(password, 0, password.Length);
                passwordLength = 0;
            }

            private void SetStatus(string message, Color color)
            {
                status = message ?? string.Empty;
                statusColor = color;
            }

            private static void RenderPowerButton(Canvas canvas, int x, int y, int width, int height,
                string label, IconType icon, bool danger)
            {
                UiControls.DrawButton(canvas, x, y, width, height, label, icon,
                    danger ? UiButtonVariant.Danger : UiButtonVariant.Secondary, false);
            }

            private static bool Hit(int px, int py, int x, int y, int width, int height)
            {
                return px >= x && px < x + width && py >= y && py < y + height;
            }
        }
    }
}
