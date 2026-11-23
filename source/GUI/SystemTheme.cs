using System;
using System.Drawing;
using System.IO;
using System.Text;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// ZonderqOS Theme Engine 2.0 & Complete Design System Token Registry.
    /// Zero-allocation semantic color tokens supporting 8 full system themes:
    ///   0: Zonderq Dark   (Modern slate + refined Fluent blue)
    ///   1: Zonderq Light  (Clean daylight surfaces + deep ink typography)
    ///   2: OLED Midnight  (True pitch-black OLED + warm amber/gold)
    ///   3: Cyberpunk Neon (Refined deep violet/indigo + controlled magenta/cyan)
    ///   4: Nordic Frost   (Cool arctic slate + crisp ice cyan)
    ///   5: Retro Classic  (Classic workstation teal/slate)
    ///   6: Emerald Forest (Deep pine charcoal + emerald accent)
    ///   7: Custom         (User-defined custom RGB accent, contrast & background)
    /// </summary>
    public static class SystemTheme
    {
        public const int ThemeZonderqDark = 0;
        public const int ThemeZonderqLight = 1;
        public const int ThemeOledMidnight = 2;
        public const int ThemeCyberpunkNeon = 3;
        public const int ThemeNordicFrost = 4;
        public const int ThemeRetroClassic = 5;
        public const int ThemeEmeraldForest = 6;
        public const int ThemeCustom = 7;

        private static bool previewActive;
        private static int previewThemeId;
        private static int previewBackgroundId;
        private static byte previewCustomR = 38;
        private static byte previewCustomG = 132;
        public static byte previewCustomB = 228;
        private static bool previewHighContrast;

        public static bool IsPreviewActive => previewActive;

        public static int EffectiveThemeId =>
            previewActive ? previewThemeId : global::ZonderqOS.SystemSettings.AccentTheme;

        public static int EffectiveBackgroundId =>
            previewActive ? previewBackgroundId : global::ZonderqOS.SystemSettings.DesktopBackgroundMode;

        public static bool EffectiveHighContrast =>
            previewActive ? previewHighContrast : global::ZonderqOS.SystemSettings.HighContrast;

        public static bool IsLightTheme => EffectiveThemeId == ThemeZonderqLight;

        public static string GetThemePresetDisplayName(int themeId)
        {
            switch (themeId)
            {
                case 0: return "Zonderq Dark";
                case 1: return "Zonderq Light";
                case 2: return "OLED Midnight";
                case 3: return "Cyberpunk Neon";
                case 4: return "Nordic Frost";
                case 5: return "Retro Classic";
                case 6: return "Emerald Forest";
                case 7: return "Custom";
                default: return "Zonderq Dark";
            }
        }

        public static void BeginPreview(int themeId, int backgroundId, byte customR, byte customG, byte customB, bool highContrast)
        {
            previewThemeId = Math.Max(0, Math.Min(7, themeId));
            previewBackgroundId = Math.Max(0, Math.Min(6, backgroundId));
            previewCustomR = customR;
            previewCustomG = customG;
            previewCustomB = customB;
            previewHighContrast = highContrast;
            previewActive = true;
        }

        public static void BeginPreview(int themeId, int backgroundId)
        {
            BeginPreview(
                themeId,
                backgroundId,
                (byte)global::ZonderqOS.SystemSettings.CustomAccentR,
                (byte)global::ZonderqOS.SystemSettings.CustomAccentG,
                (byte)global::ZonderqOS.SystemSettings.CustomAccentB,
                global::ZonderqOS.SystemSettings.HighContrast);
        }

        public static void ApplyPreview()
        {
            if (!previewActive)
                return;

            int t = previewThemeId;
            int bg = previewBackgroundId;
            byte r = previewCustomR;
            byte g = previewCustomG;
            byte b = previewCustomB;
            bool hc = previewHighContrast;
            previewActive = false;

            global::ZonderqOS.SystemSettings.SetCustomAccentRgb(r, g, b);
            global::ZonderqOS.SystemSettings.SetHighContrast(hc);
            global::ZonderqOS.SystemSettings.SetDesktopBackground(bg);
            global::ZonderqOS.SystemSettings.SetAccentTheme(t);
        }

        public static void CancelPreview()
        {
            previewActive = false;
        }

        // =========================================================================
        // 1. Accent & Interactive Tokens
        // =========================================================================

        public static Color Accent
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(0, 103, 192);
                    case ThemeOledMidnight: return Color.FromArgb(236, 186, 48);
                    case ThemeCyberpunkNeon: return Color.FromArgb(216, 66, 152); // Refined rose-magenta
                    case ThemeNordicFrost: return Color.FromArgb(78, 194, 232);
                    case ThemeRetroClassic: return Color.FromArgb(14, 152, 152);
                    case ThemeEmeraldForest: return Color.FromArgb(56, 174, 122);
                    case ThemeCustom:
                        byte r = previewActive ? previewCustomR : (byte)global::ZonderqOS.SystemSettings.CustomAccentR;
                        byte g = previewActive ? previewCustomG : (byte)global::ZonderqOS.SystemSettings.CustomAccentG;
                        byte b = previewActive ? previewCustomB : (byte)global::ZonderqOS.SystemSettings.CustomAccentB;
                        return Color.FromArgb(r, g, b);
                    default: return Color.FromArgb(42, 134, 232); // Zonderq Dark Fluent Blue
                }
            }
        }

        public static Color AccentHover
        {
            get
            {
                Color a = Accent;
                if (IsLightTheme)
                    return Color.FromArgb(Math.Max(0, a.R - 14), Math.Max(0, a.G - 14), Math.Max(0, a.B - 14));
                return Color.FromArgb(Math.Min(255, a.R + 22), Math.Min(255, a.G + 22), Math.Min(255, a.B + 22));
            }
        }

        public static Color AccentSoft
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(214, 233, 250);
                    case ThemeOledMidnight: return Color.FromArgb(52, 43, 16);
                    case ThemeCyberpunkNeon: return Color.FromArgb(58, 26, 56);
                    case ThemeNordicFrost: return Color.FromArgb(30, 56, 72);
                    case ThemeRetroClassic: return Color.FromArgb(26, 60, 64);
                    case ThemeEmeraldForest: return Color.FromArgb(28, 60, 47);
                    case ThemeCustom:
                        Color a = Accent;
                        return Color.FromArgb(Math.Max(20, a.R / 3), Math.Max(20, a.G / 3), Math.Max(26, a.B / 3));
                    default: return Color.FromArgb(29, 54, 82);
                }
            }
        }

        public static Color AccentBorder
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(0, 92, 174);
                    case ThemeOledMidnight: return Color.FromArgb(245, 204, 78);
                    case ThemeCyberpunkNeon: return Color.FromArgb(232, 92, 172);
                    case ThemeNordicFrost: return Color.FromArgb(108, 212, 245);
                    case ThemeRetroClassic: return Color.FromArgb(46, 178, 178);
                    case ThemeEmeraldForest: return Color.FromArgb(74, 196, 142);
                    case ThemeCustom:
                        Color a = Accent;
                        return Color.FromArgb(Math.Min(255, a.R + 24), Math.Min(255, a.G + 24), Math.Min(255, a.B + 24));
                    default: return Color.FromArgb(66, 152, 238);
                }
            }
        }

        // =========================================================================
        // 2. Window, Surface & Elevation Tokens
        // =========================================================================

        public static Color WindowBackground => Surface;

        public static Color WindowBorder => Border;

        public static Color WindowTitlebar
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(232, 238, 246);
                    case ThemeOledMidnight: return Color.FromArgb(10, 12, 16);
                    case ThemeCyberpunkNeon: return Color.FromArgb(24, 18, 38);
                    case ThemeNordicFrost: return Color.FromArgb(28, 37, 48);
                    case ThemeRetroClassic: return Color.FromArgb(26, 40, 52);
                    case ThemeEmeraldForest: return Color.FromArgb(21, 33, 28);
                    default: return Color.FromArgb(26, 33, 42);
                }
            }
        }

        public static Color Surface
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(243, 246, 250);
                    case ThemeOledMidnight: return Color.FromArgb(5, 7, 10);
                    case ThemeCyberpunkNeon: return Color.FromArgb(18, 14, 29);
                    case ThemeNordicFrost: return Color.FromArgb(23, 31, 41);
                    case ThemeRetroClassic: return Color.FromArgb(22, 34, 44);
                    case ThemeEmeraldForest: return Color.FromArgb(17, 27, 23);
                    default: return Color.FromArgb(21, 27, 35);
                }
            }
        }

        public static Color SidebarSurface
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(232, 238, 245);
                    case ThemeOledMidnight: return Color.FromArgb(2, 3, 5);
                    case ThemeCyberpunkNeon: return Color.FromArgb(14, 11, 24);
                    case ThemeNordicFrost: return Color.FromArgb(19, 26, 35);
                    case ThemeRetroClassic: return Color.FromArgb(18, 28, 37);
                    case ThemeEmeraldForest: return Color.FromArgb(13, 22, 18);
                    default: return Color.FromArgb(17, 22, 29);
                }
            }
        }

        public static Color SurfaceElevated => PanelSurface;

        public static Color PanelSurface
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(254, 255, 255);
                    case ThemeOledMidnight: return Color.FromArgb(14, 17, 23);
                    case ThemeCyberpunkNeon: return Color.FromArgb(27, 21, 42);
                    case ThemeNordicFrost: return Color.FromArgb(30, 40, 52);
                    case ThemeRetroClassic: return Color.FromArgb(29, 43, 55);
                    case ThemeEmeraldForest: return Color.FromArgb(24, 37, 31);
                    default: return Color.FromArgb(28, 36, 46);
                }
            }
        }

        public static Color SurfaceHover => PanelHover;

        public static Color PanelHover
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(226, 236, 247);
                    case ThemeOledMidnight: return Color.FromArgb(24, 29, 38);
                    case ThemeCyberpunkNeon: return Color.FromArgb(40, 29, 60);
                    case ThemeNordicFrost: return Color.FromArgb(39, 52, 67);
                    case ThemeRetroClassic: return Color.FromArgb(37, 54, 68);
                    case ThemeEmeraldForest: return Color.FromArgb(33, 50, 42);
                    default: return Color.FromArgb(37, 48, 61);
                }
            }
        }

        public static Color SurfaceSelected => AccentSoft;

        public static Color InputBackground
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(255, 255, 255);
                    case ThemeOledMidnight: return Color.FromArgb(8, 10, 14);
                    case ThemeCyberpunkNeon: return Color.FromArgb(15, 11, 25);
                    case ThemeNordicFrost: return Color.FromArgb(18, 25, 34);
                    case ThemeEmeraldForest: return Color.FromArgb(13, 21, 18);
                    default: return Color.FromArgb(16, 21, 28);
                }
            }
        }

        public static Color ButtonBackground
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(245, 248, 252);
                    case ThemeOledMidnight: return Color.FromArgb(18, 22, 29);
                    case ThemeCyberpunkNeon: return Color.FromArgb(34, 25, 52);
                    case ThemeNordicFrost: return Color.FromArgb(35, 47, 61);
                    case ThemeEmeraldForest: return Color.FromArgb(29, 44, 37);
                    default: return Color.FromArgb(34, 43, 55);
                }
            }
        }

        public static Color TaskbarBackground
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(236, 241, 248);
                    case ThemeOledMidnight: return Color.FromArgb(4, 5, 8);
                    case ThemeCyberpunkNeon: return Color.FromArgb(15, 11, 26);
                    case ThemeNordicFrost: return Color.FromArgb(19, 27, 36);
                    case ThemeRetroClassic: return Color.FromArgb(19, 30, 40);
                    case ThemeEmeraldForest: return Color.FromArgb(14, 23, 19);
                    default: return Color.FromArgb(16, 21, 28);
                }
            }
        }

        public static Color NotificationBackground
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(250, 252, 255);
                    case ThemeOledMidnight: return Color.FromArgb(10, 13, 18);
                    case ThemeCyberpunkNeon: return Color.FromArgb(24, 18, 38);
                    case ThemeNordicFrost: return Color.FromArgb(26, 35, 46);
                    case ThemeEmeraldForest: return Color.FromArgb(20, 31, 26);
                    default: return Color.FromArgb(23, 30, 39);
                }
            }
        }

        /// <summary>
        /// High-contrast plate behind PNG desktop/app icons so dark glyphs stay crisp on dark themes.
        /// </summary>
        public static Color IconPlate =>
            IsLightTheme ? Color.FromArgb(232, 239, 248) : Color.FromArgb(214, 224, 236);

        public static Color IconPlateBorder =>
            IsLightTheme ? Color.FromArgb(182, 198, 216) : Color.FromArgb(118, 138, 160);

        public static Color Border
        {
            get
            {
                if (EffectiveHighContrast)
                    return IsLightTheme ? Color.FromArgb(20, 25, 30) : Color.FromArgb(220, 230, 240);

                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(198, 209, 222);
                    case ThemeOledMidnight: return Color.FromArgb(42, 52, 64);
                    case ThemeCyberpunkNeon: return Color.FromArgb(74, 48, 102);
                    case ThemeNordicFrost: return Color.FromArgb(52, 68, 84);
                    case ThemeEmeraldForest: return Color.FromArgb(45, 74, 60);
                    default: return Color.FromArgb(50, 63, 77);
                }
            }
        }

        // =========================================================================
        // 3. Typography & Semantic Status Tokens
        // =========================================================================

        public static Color PrimaryText => TextPrimary;

        public static Color TextPrimary
        {
            get
            {
                if (IsLightTheme)
                    return Color.FromArgb(18, 24, 33);
                return EffectiveHighContrast
                    ? Color.FromArgb(255, 255, 255)
                    : Color.FromArgb(238, 243, 249);
            }
        }

        public static Color SecondaryText
        {
            get
            {
                if (IsLightTheme)
                    return Color.FromArgb(58, 72, 88);
                return EffectiveHighContrast
                    ? Color.FromArgb(228, 236, 244)
                    : Color.FromArgb(192, 204, 218);
            }
        }

        public static Color MutedText => TextMuted;

        public static Color TextMuted
        {
            get
            {
                if (IsLightTheme)
                    return Color.FromArgb(92, 106, 122);
                return EffectiveHighContrast
                    ? Color.FromArgb(196, 208, 220)
                    : Color.FromArgb(136, 152, 170);
            }
        }

        public static Color Success => StatusGood;
        public static Color Warning => StatusWarning;
        public static Color Error => StatusDanger;

        public static Color StatusGood =>
            IsLightTheme ? Color.FromArgb(22, 138, 76) : Color.FromArgb(72, 202, 132);

        public static Color StatusWarning =>
            IsLightTheme ? Color.FromArgb(178, 118, 12) : Color.FromArgb(236, 182, 66);

        public static Color StatusDanger =>
            IsLightTheme ? Color.FromArgb(194, 46, 56) : Color.FromArgb(232, 86, 94);

        // =========================================================================
        // 4. Chart Tokens
        // =========================================================================

        public static Color ChartBackground
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(247, 250, 254);
                    case ThemeOledMidnight: return Color.FromArgb(6, 8, 12);
                    case ThemeCyberpunkNeon: return Color.FromArgb(14, 11, 24);
                    case ThemeEmeraldForest: return Color.FromArgb(13, 21, 18);
                    default: return Color.FromArgb(15, 20, 27);
                }
            }
        }

        public static Color ChartGrid
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(218, 228, 238);
                    case ThemeOledMidnight: return Color.FromArgb(26, 32, 40);
                    case ThemeCyberpunkNeon: return Color.FromArgb(44, 30, 62);
                    case ThemeEmeraldForest: return Color.FromArgb(28, 46, 38);
                    default: return Color.FromArgb(32, 42, 54);
                }
            }
        }

        public static Color ChartCpu => Accent;
        public static Color ChartMemory => IsLightTheme ? Color.FromArgb(28, 116, 186) : Color.FromArgb(108, 178, 232);
        public static Color ChartStorage => IsLightTheme ? Color.FromArgb(24, 146, 92) : Color.FromArgb(78, 202, 142);
        public static Color ChartNetwork => IsLightTheme ? Color.FromArgb(196, 124, 18) : Color.FromArgb(242, 176, 68);
        public static Color ChartGpu => IsLightTheme ? Color.FromArgb(132, 64, 198) : Color.FromArgb(182, 116, 242);

        public static string SerializeCurrentThemeConfig()
        {
            var sb = new StringBuilder(256);
            sb.AppendLine("# ZonderqOS Theme Engine 2.0 Profile (.ztheme)");
            sb.AppendLine("format=2");
            sb.AppendLine("theme_id=" + EffectiveThemeId);
            sb.AppendLine("theme_name=" + GetThemePresetDisplayName(EffectiveThemeId));
            sb.AppendLine("background_id=" + EffectiveBackgroundId);
            sb.AppendLine("custom_r=" + (previewActive ? previewCustomR : global::ZonderqOS.SystemSettings.CustomAccentR));
            sb.AppendLine("custom_g=" + (previewActive ? previewCustomG : global::ZonderqOS.SystemSettings.CustomAccentG));
            sb.AppendLine("custom_b=" + (previewActive ? previewCustomB : global::ZonderqOS.SystemSettings.CustomAccentB));
            sb.AppendLine("high_contrast=" + (EffectiveHighContrast ? "true" : "false"));
            sb.AppendLine("ui_scale=" + global::ZonderqOS.SystemSettings.UiScaleMode);
            return sb.ToString();
        }

        public static bool TryParseAndApplyThemeConfig(string content, bool previewOnly, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(content) || content.Length > 4096)
            {
                error = "Theme file is empty or exceeds 4 KiB safety limit.";
                return false;
            }

            int themeId = EffectiveThemeId;
            int bgId = EffectiveBackgroundId;
            int r = global::ZonderqOS.SystemSettings.CustomAccentR;
            int g = global::ZonderqOS.SystemSettings.CustomAccentG;
            int b = global::ZonderqOS.SystemSettings.CustomAccentB;
            bool hc = EffectiveHighContrast;
            int scale = global::ZonderqOS.SystemSettings.UiScaleMode;
            int parsedFields = 0;

            string[] lines = content.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line[0] == '#')
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0 || eq >= line.Length - 1)
                    continue;

                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = line.Substring(eq + 1).Trim();
                int num;

                switch (key)
                {
                    case "format":
                        if (!int.TryParse(val, out num) || (num != 1 && num != 2))
                        {
                            error = "Unsupported .ztheme format version.";
                            return false;
                        }
                        parsedFields++;
                        break;
                    case "theme_id":
                        if (!int.TryParse(val, out num) || num < 0 || num > 7)
                        {
                            error = "Invalid theme_id in .ztheme file.";
                            return false;
                        }
                        themeId = num;
                        parsedFields++;
                        break;
                    case "background_id":
                        if (!int.TryParse(val, out num) || num < 0 || num > 6)
                        {
                            error = "Invalid background_id in .ztheme file.";
                            return false;
                        }
                        bgId = num;
                        parsedFields++;
                        break;
                    case "custom_r":
                        if (!int.TryParse(val, out num) || num < 0 || num > 255) return false;
                        r = num;
                        parsedFields++;
                        break;
                    case "custom_g":
                        if (!int.TryParse(val, out num) || num < 0 || num > 255) return false;
                        g = num;
                        parsedFields++;
                        break;
                    case "custom_b":
                        if (!int.TryParse(val, out num) || num < 0 || num > 255) return false;
                        b = num;
                        parsedFields++;
                        break;
                    case "high_contrast":
                        hc = val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase);
                        parsedFields++;
                        break;
                    case "ui_scale":
                        if (int.TryParse(val, out num) && (num == 0 || num == 1))
                            scale = num;
                        break;
                }
            }

            if (parsedFields == 0)
            {
                error = "No valid theme tokens found in .ztheme file.";
                return false;
            }

            if (previewOnly)
            {
                BeginPreview(themeId, bgId, (byte)r, (byte)g, (byte)b, hc);
            }
            else
            {
                previewActive = false;
                global::ZonderqOS.SystemSettings.SetCustomAccentRgb(r, g, b);
                global::ZonderqOS.SystemSettings.SetHighContrast(hc);
                global::ZonderqOS.SystemSettings.SetUiScaleMode(scale);
                global::ZonderqOS.SystemSettings.SetDesktopBackground(bgId);
                global::ZonderqOS.SystemSettings.SetAccentTheme(themeId);
            }
            return true;
        }

        public static bool ExportThemeToFile(string path, out string error)
        {
            error = string.Empty;
            try
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    error = "Export path is empty.";
                    return false;
                }
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                File.WriteAllText(path, SerializeCurrentThemeConfig());
                return true;
            }
            catch (Exception ex)
            {
                error = "Theme export failed: " + ex.Message;
                return false;
            }
        }

        public static bool ImportThemeFromFile(string path, bool previewOnly, out string error)
        {
            error = string.Empty;
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    error = "Theme file not found: " + path;
                    return false;
                }
                var fi = new FileInfo(path);
                if (fi.Length <= 0 || fi.Length > 4096)
                {
                    error = "Theme file size is outside the 4 KiB safety bound.";
                    return false;
                }
                string content = File.ReadAllText(path);
                return TryParseAndApplyThemeConfig(content, previewOnly, out error);
            }
            catch (Exception ex)
            {
                error = "Theme import failed: " + ex.Message;
                return false;
            }
        }
    }
}
