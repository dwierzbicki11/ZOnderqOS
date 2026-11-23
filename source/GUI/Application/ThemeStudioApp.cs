using System;
using System.Diagnostics;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI.Apps
{
    /// <summary>
    /// ZonderqOS Theme Studio 2.0.
    /// Supports the 8 full system themes (Zonderq Dark, Zonderq Light, OLED Midnight,
    /// Cyberpunk Neon, Nordic Frost, Retro Classic, Emerald Forest, Custom), live preview
    /// before applying, custom RGB accent presets, High Contrast toggle, desktop wallpapers,
    /// and safe .ztheme import/export.
    /// </summary>
    public sealed class ThemeStudioApp : Application
    {
        private const string DefaultThemeExportPath = "/etc/zonderq/custom.ztheme";

        private static readonly string[] ThemeNames =
        {
            "Zonderq Dark",
            "Zonderq Light",
            "OLED Midnight",
            "Cyberpunk Neon",
            "Nordic Frost",
            "Retro Classic",
            "Emerald Forest",
            "Custom"
        };

        private static readonly Color[] ThemeAccentColors =
        {
            Color.FromArgb(27, 117, 208),
            Color.FromArgb(0, 103, 192),
            Color.FromArgb(240, 195, 45),
            Color.FromArgb(245, 55, 150),
            Color.FromArgb(90, 205, 240),
            Color.FromArgb(0, 145, 145),
            Color.FromArgb(62, 168, 118),
            Color.FromArgb(165, 105, 245)
        };

        private static readonly string[] BackgroundNames =
        {
            "PNG Wallpaper",
            "Graphite",
            "Cosmos Navy",
            "OLED Black",
            "Retro 95 Teal",
            "Cyber Matrix",
            "Arctic Ice"
        };

        private static readonly Color[] BackgroundPreviewColors =
        {
            Color.FromArgb(35, 50, 75),
            Color.FromArgb(25, 30, 36),
            Color.FromArgb(17, 31, 47),
            Color.FromArgb(8, 10, 14),
            Color.FromArgb(0, 128, 128),
            Color.FromArgb(10, 26, 18),
            Color.FromArgb(22, 36, 48)
        };

        private static readonly Color[] CustomRgbPresets =
        {
            Color.FromArgb(27, 117, 208),
            Color.FromArgb(165, 105, 245),
            Color.FromArgb(235, 65, 65),
            Color.FromArgb(245, 145, 35),
            Color.FromArgb(45, 195, 155),
            Color.FromArgb(230, 80, 185)
        };

        private int hoveredTheme = -1;
        private int hoveredBackground = -1;
        private int customRgbIndex;
        private bool previewOnlyMode = true;
        private string statusLine = "Select a theme to preview, then click APPLY THEME.";
        private long toneEndTicks;
        private readonly Action closeCallback;
        private int cachedPreviewAccent = -1;
        private string cachedAccentLine = string.Empty;
        private int cachedPreviewBg = -1;
        private string cachedBgLine = string.Empty;

        public ThemeStudioApp(int x, int y, Action onClose) : base("Theme Studio")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 580, 470, "ZonderqOS Theme Studio 2.0");
            Window.CloseAction = Close;
        }

        public override void Close()
        {
            if (SystemTheme.IsPreviewActive)
                SystemTheme.CancelPreview();
            ZonderqOS.Hardware.Speaker.Stop();
            base.Close();
            closeCallback?.Invoke();
        }

        public override void Update()
        {
            if (toneEndTicks > 0 && Stopwatch.GetTimestamp() >= toneEndTicks)
            {
                ZonderqOS.Hardware.Speaker.Stop();
                toneEndTicks = 0;
            }
        }

        private void PlayTone(ushort freq, int durationMs)
        {
            ZonderqOS.Hardware.Speaker.Tone(freq);
            long clock = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;
            toneEndTicks = Stopwatch.GetTimestamp() + (clock * durationMs) / 1000;
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            if (key == null)
                return;

            if (key.Key == ConsoleKeyEx.Escape)
            {
                Close();
                return;
            }

            if (key.Key == ConsoleKeyEx.Tab || key.Key == ConsoleKeyEx.RightArrow)
            {
                int next = (SystemTheme.EffectiveThemeId + 1) % 8;
                SelectThemePreset(next);
                PlayTone(650, 30);
            }
            else if (key.Key == ConsoleKeyEx.B)
            {
                int nextBg = (SystemTheme.EffectiveBackgroundId + 1) % 7;
                SelectBackgroundPreset(nextBg);
                PlayTone(520, 30);
            }
            else if (key.Key == ConsoleKeyEx.Enter)
            {
                if (SystemTheme.IsPreviewActive)
                {
                    SystemTheme.ApplyPreview();
                    statusLine = "Applied and saved theme: " + SystemTheme.GetThemePresetDisplayName(SystemTheme.EffectiveThemeId);
                }
            }
        }

        private void SelectThemePreset(int themeId)
        {
            if (previewOnlyMode)
            {
                SystemTheme.BeginPreview(themeId, SystemTheme.EffectiveBackgroundId);
                statusLine = "Previewing: " + SystemTheme.GetThemePresetDisplayName(themeId) + " (click APPLY to save)";
            }
            else
            {
                SystemTheme.CancelPreview();
                global::ZonderqOS.SystemSettings.SetAccentTheme(themeId);
                statusLine = "Applied theme: " + SystemTheme.GetThemePresetDisplayName(themeId);
            }
        }

        private void SelectBackgroundPreset(int bgId)
        {
            if (previewOnlyMode)
            {
                SystemTheme.BeginPreview(SystemTheme.EffectiveThemeId, bgId);
                statusLine = "Previewing background: " + BackgroundNames[bgId] + " (click APPLY to save)";
            }
            else
            {
                SystemTheme.CancelPreview();
                global::ZonderqOS.SystemSettings.SetDesktopBackground(bgId);
                statusLine = "Applied background: " + BackgroundNames[bgId];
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

            hoveredTheme = -1;
            hoveredBackground = -1;

            // 1. Theme preset tiles (8 tiles: 2 rows of 4)
            int themeGridY = contentY + 114;
            int tileW = (contentWidth - 28 - 3 * 8) / 4;
            int tileH = 36;

            for (int i = 0; i < 8; i++)
            {
                int col = i % 4;
                int row = i / 4;
                int tx = contentX + 14 + col * (tileW + 8);
                int ty = themeGridY + row * (tileH + 8);

                if (mouseX >= tx && mouseX < tx + tileW && mouseY >= ty && mouseY < ty + tileH)
                {
                    hoveredTheme = i;
                    if (leftClicked && !leftWasClicked)
                    {
                        SelectThemePreset(i);
                        PlayTone((ushort)(600 + i * 40), 30);
                        return;
                    }
                }
            }

            // 2. Desktop Background tiles (7 tiles: 1 row)
            int bgGridY = contentY + 224;
            int bgTileW = (contentWidth - 28 - 6 * 6) / 7;
            int bgTileH = 52;

            for (int i = 0; i < 7; i++)
            {
                int bx = contentX + 14 + i * (bgTileW + 6);
                int by = bgGridY;

                if (mouseX >= bx && mouseX < bx + bgTileW && mouseY >= by && mouseY < by + bgTileH)
                {
                    hoveredBackground = i;
                    if (leftClicked && !leftWasClicked)
                    {
                        SelectBackgroundPreset(i);
                        PlayTone(550, 30);
                        return;
                    }
                }
            }

            if (!leftClicked || leftWasClicked)
                return;

            // 3. Action Buttons Row 1 (y = contentY + 294)
            int row1Y = contentY + 294;
            int btnH = 26;

            // APPLY THEME
            if (Hit(mouseX, mouseY, contentX + 14, row1Y, 126, btnH))
            {
                if (SystemTheme.IsPreviewActive)
                    SystemTheme.ApplyPreview();
                else
                    global::ZonderqOS.SystemSettings.Save();
                statusLine = "Saved active theme: " + SystemTheme.GetThemePresetDisplayName(SystemTheme.EffectiveThemeId);
                PlayTone(780, 35);
                return;
            }

            // PREVIEW MODE TOGGLE
            if (Hit(mouseX, mouseY, contentX + 148, row1Y, 134, btnH))
            {
                previewOnlyMode = !previewOnlyMode;
                if (!previewOnlyMode && SystemTheme.IsPreviewActive)
                    SystemTheme.ApplyPreview();
                statusLine = previewOnlyMode ? "Live Preview mode enabled." : "Direct Apply mode enabled.";
                PlayTone(620, 25);
                return;
            }

            // HIGH CONTRAST TOGGLE
            if (Hit(mouseX, mouseY, contentX + 290, row1Y, 134, btnH))
            {
                bool nextHc = !SystemTheme.EffectiveHighContrast;
                if (previewOnlyMode)
                    SystemTheme.BeginPreview(SystemTheme.EffectiveThemeId, SystemTheme.EffectiveBackgroundId,
                        (byte)global::ZonderqOS.SystemSettings.CustomAccentR,
                        (byte)global::ZonderqOS.SystemSettings.CustomAccentG,
                        (byte)global::ZonderqOS.SystemSettings.CustomAccentB,
                        nextHc);
                else
                    global::ZonderqOS.SystemSettings.SetHighContrast(nextHc);
                statusLine = "High Contrast: " + (nextHc ? "ENABLED" : "DISABLED");
                PlayTone(660, 25);
                return;
            }

            // CUSTOM RGB CYCLE
            if (Hit(mouseX, mouseY, contentX + 432, row1Y, 118, btnH))
            {
                customRgbIndex = (customRgbIndex + 1) % CustomRgbPresets.Length;
                Color c = CustomRgbPresets[customRgbIndex];
                global::ZonderqOS.SystemSettings.SetCustomAccentRgb(c.R, c.G, c.B);
                SelectThemePreset(SystemTheme.ThemeCustom);
                statusLine = "Custom Accent RGB: (" + c.R + ", " + c.G + ", " + c.B + ")";
                PlayTone(710, 25);
                return;
            }

            // 4. Action Buttons Row 2 (y = contentY + 330): EXPORT, IMPORT, RESTORE DEFAULTS
            int row2Y = contentY + 330;
            if (Hit(mouseX, mouseY, contentX + 14, row2Y, 126, btnH))
            {
                if (SystemTheme.ExportThemeToFile(DefaultThemeExportPath, out string expErr))
                    statusLine = "Exported theme to " + DefaultThemeExportPath;
                else
                    statusLine = expErr;
                PlayTone(740, 30);
                return;
            }

            if (Hit(mouseX, mouseY, contentX + 148, row2Y, 134, btnH))
            {
                if (SystemTheme.ImportThemeFromFile(DefaultThemeExportPath, previewOnlyMode, out string impErr))
                    statusLine = "Imported theme from " + DefaultThemeExportPath;
                else
                    statusLine = impErr;
                PlayTone(700, 30);
                return;
            }

            if (Hit(mouseX, mouseY, contentX + 290, row2Y, 150, btnH))
            {
                SystemTheme.CancelPreview();
                global::ZonderqOS.SystemSettings.SetHighContrast(false);
                global::ZonderqOS.SystemSettings.SetAccentTheme(0);
                global::ZonderqOS.SystemSettings.SetDesktopBackground(0);
                statusLine = "Restored default Zonderq Dark theme.";
                PlayTone(800, 40);
            }
        }

        private static bool Hit(int mx, int my, int x, int y, int w, int h)
        {
            return mx >= x && mx < x + w && my >= y && my < y + h;
        }

        public override void Render(Canvas canvas)
        {
            if (!Window.Visible || Window.IsMinimized)
                return;

            base.Render(canvas);

            int contentX = Window.X + 8;
            int contentY = Window.Y + 38;
            int contentWidth = Math.Max(1, Window.Width - 16);
            int contentHeight = Math.Max(1, Window.Height - 46);

            Color surface = SystemTheme.Surface;
            Color panel = SystemTheme.PanelSurface;
            Color panelHover = SystemTheme.PanelHover;
            Color panelSelected = SystemTheme.AccentSoft;
            Color border = SystemTheme.Border;
            Color textColor = SystemTheme.TextPrimary;
            Color mutedColor = SystemTheme.TextMuted;

            // Background
            canvas.DrawFilledRectangle(surface, contentX, contentY, contentWidth, contentHeight);

            // Header labels
            SmallTextRenderer.Draw(canvas, "ZONDERQOS THEME ENGINE 2.0", contentX + 14, contentY + 12, SystemTheme.Accent);
            SmallTextRenderer.Draw(canvas, "Preview or apply full system themes, contrast, custom RGB accents and .ztheme files.",
                contentX + 14, contentY + 26, mutedColor);

            // Live Preview Card (Top Right)
            int prevW = 216;
            int prevH = 68;
            int prevX = contentX + contentWidth - prevW - 14;
            int prevY = contentY + 8;

            canvas.DrawFilledRectangle(panel, prevX, prevY, prevW, prevH);
            canvas.DrawRectangle(SystemTheme.AccentBorder, prevX, prevY, prevW, prevH);

            canvas.DrawFilledRectangle(SystemTheme.Accent, prevX + 1, prevY + 1, prevW - 2, 14);
            SmallTextRenderer.Draw(canvas, SystemTheme.IsPreviewActive ? "LIVE PREVIEW (UNSAVED)" : "ACTIVE SYSTEM THEME",
                prevX + 6, prevY + 4, Color.White);

            int curAccent = SystemTheme.EffectiveThemeId;
            if (curAccent != cachedPreviewAccent)
            {
                cachedPreviewAccent = curAccent;
                cachedAccentLine = "Theme: " + SystemTheme.GetThemePresetDisplayName(curAccent);
            }
            int curBg = SystemTheme.EffectiveBackgroundId;
            if (curBg != cachedPreviewBg)
            {
                cachedPreviewBg = curBg;
                cachedBgLine = "Wallpaper: " + BackgroundNames[Math.Max(0, Math.Min(6, curBg))];
            }
            SmallTextRenderer.Draw(canvas, cachedAccentLine, prevX + 8, prevY + 22, textColor);
            SmallTextRenderer.Draw(canvas, cachedBgLine, prevX + 8, prevY + 36, mutedColor);

            canvas.DrawFilledRectangle(SystemTheme.AccentSoft, prevX + 1, prevY + prevH - 12, prevW - 2, 11);
            canvas.DrawFilledRectangle(SystemTheme.Accent, prevX + 6, prevY + prevH - 3, 24, 2);

            // Section 1: 8 System Themes
            SmallTextRenderer.Draw(canvas, "SYSTEM THEME PRESET (SURFACES, TEXT, WINDOWS & TASKBAR):", contentX + 14, contentY + 96, textColor);

            int themeGridY = contentY + 114;
            int tileW = (contentWidth - 28 - 3 * 8) / 4;
            int tileH = 36;
            int activeAccent = SystemTheme.EffectiveThemeId;

            for (int i = 0; i < 8; i++)
            {
                int col = i % 4;
                int row = i / 4;
                int tx = contentX + 14 + col * (tileW + 8);
                int ty = themeGridY + row * (tileH + 8);

                bool isSelected = (i == activeAccent);
                bool isHovered = (i == hoveredTheme);

                Color bg = isSelected ? panelSelected : (isHovered ? panelHover : panel);
                Color tileBorder = isSelected ? SystemTheme.AccentBorder : (isHovered ? SystemTheme.Accent : border);

                canvas.DrawFilledRectangle(bg, tx, ty, tileW, tileH);
                canvas.DrawRectangle(tileBorder, tx, ty, tileW, tileH);

                Color swatch = i == 7 ? SystemTheme.Accent : ThemeAccentColors[i];
                canvas.DrawFilledRectangle(swatch, tx + 5, ty + 5, 14, tileH - 10);

                SmallTextRenderer.DrawClipped(canvas, ThemeNames[i], tx + 24, ty + 14, tileW - 32,
                    isSelected ? SystemTheme.Accent : textColor);

                if (isSelected)
                {
                    canvas.DrawFilledRectangle(SystemTheme.Accent, tx + tileW - 6, ty + 6, 3, tileH - 12);
                }
            }

            // Section 2: Desktop Background
            SmallTextRenderer.Draw(canvas, "DESKTOP WALLPAPER & BACKGROUND STYLE:", contentX + 14, contentY + 208, textColor);

            int bgGridY = contentY + 224;
            int bgTileW = (contentWidth - 28 - 6 * 6) / 7;
            int bgTileH = 52;
            int activeBg = SystemTheme.EffectiveBackgroundId;

            for (int i = 0; i < 7; i++)
            {
                int bx = contentX + 14 + i * (bgTileW + 6);
                int by = bgGridY;

                bool isSelected = (i == activeBg);
                bool isHovered = (i == hoveredBackground);

                Color tileBorder = isSelected ? SystemTheme.AccentBorder : (isHovered ? SystemTheme.Accent : border);

                canvas.DrawFilledRectangle(panel, bx, by, bgTileW, bgTileH);
                canvas.DrawRectangle(tileBorder, bx, by, bgTileW, bgTileH);

                canvas.DrawFilledRectangle(BackgroundPreviewColors[i], bx + 3, by + 3, bgTileW - 6, 24);

                SmallTextRenderer.DrawCentered(canvas, BackgroundNames[i], bx, by + 33, bgTileW,
                    isSelected ? SystemTheme.Accent : mutedColor);

                if (isSelected)
                {
                    canvas.DrawFilledRectangle(SystemTheme.Accent, bx + 4, by + bgTileH - 3, bgTileW - 8, 2);
                }
            }

            // Action Buttons Row 1
            int row1Y = contentY + 294;
            int btnH = 26;
            DrawBtn(canvas, contentX + 14, row1Y, 126, btnH, "APPLY THEME", SystemTheme.IsPreviewActive);
            DrawBtn(canvas, contentX + 148, row1Y, 134, btnH, previewOnlyMode ? "MODE: PREVIEW" : "MODE: DIRECT", previewOnlyMode);
            DrawBtn(canvas, contentX + 290, row1Y, 134, btnH, SystemTheme.EffectiveHighContrast ? "CONTRAST: HIGH" : "CONTRAST: STD", SystemTheme.EffectiveHighContrast);
            DrawBtn(canvas, contentX + 432, row1Y, 118, btnH, "CUSTOM RGB", activeAccent == SystemTheme.ThemeCustom);

            // Action Buttons Row 2
            int row2Y = contentY + 330;
            DrawBtn(canvas, contentX + 14, row2Y, 126, btnH, "EXPORT .ZTHEME", false);
            DrawBtn(canvas, contentX + 148, row2Y, 134, btnH, "IMPORT .ZTHEME", false);
            DrawBtn(canvas, contentX + 290, row2Y, 150, btnH, "RESTORE DEFAULTS", false);

            // Status & Footer
            SmallTextRenderer.DrawClipped(canvas, statusLine, contentX + 14, contentY + 372, contentWidth - 28, SystemTheme.Accent);
            SmallTextRenderer.Draw(canvas, "Shortcuts: Tab = Cycle Theme  |  B = Cycle Wallpaper  |  Enter = Apply Preview",
                contentX + 14, contentY + 392, mutedColor);
        }

        private static void DrawBtn(Canvas canvas, int x, int y, int w, int h, string label, bool highlighted)
        {
            Color bg = highlighted ? SystemTheme.AccentSoft : SystemTheme.PanelSurface;
            Color border = highlighted ? SystemTheme.AccentBorder : SystemTheme.Border;
            canvas.DrawFilledRectangle(bg, x, y, w, h);
            canvas.DrawRectangle(border, x, y, w, h);
            SmallTextRenderer.DrawCentered(canvas, label, x, y + 9, w, highlighted ? SystemTheme.Accent : SystemTheme.TextPrimary);
        }
    }
}
