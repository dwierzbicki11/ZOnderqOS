using System;
using System.Drawing;
using System.IO;
using System.Text;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// ZonderqOS Theme Engine 2.0.
    /// Central zero-allocation shell palette supporting 8 full system themes:
    ///   0: Zonderq Dark (Default modern slate + fluent blue)
    ///   1: Zonderq Light (Daylight high-legibility light surfaces)
    ///   2: OLED Midnight (Pitch-black OLED surfaces with gold/amber accents)
    ///   3: Cyberpunk Neon (Deep synthwave indigo with neon magenta & cyan)
    ///   4: Nordic Frost (Arctic slate with frost cyan highlights)
    ///   5: Retro Classic (Classic workstation teal/navy palette)
    ///   6: Emerald Forest (Deep forest charcoal with emerald green accents)
    ///   7: Custom (User-defined custom RGB accent, contrast & background)
    /// Supports live preview before applying, custom RGB accents, UI contrast/scale presets,
    /// and safe key=value (.ztheme) import/export.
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
        private static byte previewCustomR = 27;
        private static byte previewCustomG = 117;
        public static byte previewCustomB = 208;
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

        public static Color Accent
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(0, 103, 192);
                    case ThemeOledMidnight: return Color.FromArgb(240, 195, 45);
                    case ThemeCyberpunkNeon: return Color.FromArgb(245, 55, 150);
                    case ThemeNordicFrost: return Color.FromArgb(90, 205, 240);
                    case ThemeRetroClassic: return Color.FromArgb(0, 145, 145);
                    case ThemeEmeraldForest: return Color.FromArgb(62, 168, 118);
                    case ThemeCustom:
                        byte r = previewActive ? previewCustomR : (byte)global::ZonderqOS.SystemSettings.CustomAccentR;
                        byte g = previewActive ? previewCustomG : (byte)global::ZonderqOS.SystemSettings.CustomAccentG;
                        byte b = previewActive ? previewCustomB : (byte)global::ZonderqOS.SystemSettings.CustomAccentB;
                        return Color.FromArgb(r, g, b);
                    default: return Color.FromArgb(27, 117, 208); // Zonderq Dark Fluent Blue
                }
            }
        }

        public static Color AccentSoft
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(214, 232, 250);
                    case ThemeOledMidnight: return Color.FromArgb(65, 55, 20);
                    case ThemeCyberpunkNeon: return Color.FromArgb(70, 24, 52);
                    case ThemeNordicFrost: return Color.FromArgb(32, 60, 75);
                    case ThemeRetroClassic: return Color.FromArgb(32, 68, 72);
                    case ThemeEmeraldForest: return Color.FromArgb(34, 68, 53);
                    case ThemeCustom:
                        Color a = Accent;
                        return Color.FromArgb(Math.Max(18, a.R / 3), Math.Max(18, a.G / 3), Math.Max(22, a.B / 3));
                    default: return Color.FromArgb(32, 58, 86);
                }
            }
        }

        public static Color AccentBorder
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(0, 82, 164);
                    case ThemeOledMidnight: return Color.FromArgb(250, 215, 80);
                    case ThemeCyberpunkNeon: return Color.FromArgb(255, 90, 180);
                    case ThemeNordicFrost: return Color.FromArgb(115, 220, 255);
                    case ThemeRetroClassic: return Color.FromArgb(60, 185, 185);
                    case ThemeEmeraldForest: return Color.FromArgb(78, 194, 140);
                    case ThemeCustom:
                        Color a = Accent;
                        return Color.FromArgb(Math.Min(255, a.R + 28), Math.Min(255, a.G + 28), Math.Min(255, a.B + 28));
                    default: return Color.FromArgb(48, 138, 224);
                }
            }
        }

        public static Color Surface
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(240, 244, 248);
                    case ThemeOledMidnight: return Color.FromArgb(6, 8, 12);
                    case ThemeCyberpunkNeon: return Color.FromArgb(18, 14, 30);
                    case ThemeNordicFrost: return Color.FromArgb(24, 32, 42);
                    case ThemeRetroClassic: return Color.FromArgb(22, 34, 44);
                    case ThemeEmeraldForest: return Color.FromArgb(18, 28, 24);
                    default: return Color.FromArgb(22, 28, 36);
                }
            }
        }

        public static Color SidebarSurface
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(228, 234, 241);
                    case ThemeOledMidnight: return Color.FromArgb(2, 4, 6);
                    case ThemeCyberpunkNeon: return Color.FromArgb(13, 10, 24);
                    case ThemeNordicFrost: return Color.FromArgb(20, 27, 36);
                    case ThemeRetroClassic: return Color.FromArgb(18, 28, 38);
                    case ThemeEmeraldForest: return Color.FromArgb(14, 23, 19);
                    default: return Color.FromArgb(18, 23, 30);
                }
            }
        }

        public static Color PanelSurface
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(252, 253, 255);
                    case ThemeOledMidnight: return Color.FromArgb(14, 18, 24);
                    case ThemeCyberpunkNeon: return Color.FromArgb(28, 20, 44);
                    case ThemeNordicFrost: return Color.FromArgb(31, 41, 53);
                    case ThemeRetroClassic: return Color.FromArgb(30, 44, 56);
                    case ThemeEmeraldForest: return Color.FromArgb(25, 38, 32);
                    default: return Color.FromArgb(29, 36, 45);
                }
            }
        }

        public static Color PanelHover
        {
            get
            {
                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(225, 235, 246);
                    case ThemeOledMidnight: return Color.FromArgb(24, 30, 38);
                    case ThemeCyberpunkNeon: return Color.FromArgb(44, 28, 66);
                    default: return Color.FromArgb(38, 49, 61);
                }
            }
        }

        public static Color Border
        {
            get
            {
                if (EffectiveHighContrast)
                    return IsLightTheme ? Color.FromArgb(20, 25, 30) : Color.FromArgb(220, 230, 240);

                switch (EffectiveThemeId)
                {
                    case ThemeZonderqLight: return Color.FromArgb(186, 198, 210);
                    case ThemeOledMidnight: return Color.FromArgb(44, 54, 66);
                    case ThemeCyberpunkNeon: return Color.FromArgb(88, 52, 120);
                    case ThemeEmeraldForest: return Color.FromArgb(48, 76, 62);
                    default: return Color.FromArgb(56, 70, 84);
                }
            }
        }

        public static Color TextPrimary
        {
            get
            {
                if (IsLightTheme)
                    return Color.FromArgb(20, 26, 34);
                return EffectiveHighContrast
                    ? Color.FromArgb(255, 255, 255)
                    : Color.FromArgb(236, 242, 248);
            }
        }

        public static Color TextMuted
        {
            get
            {
                if (IsLightTheme)
                    return Color.FromArgb(88, 102, 118);
                return EffectiveHighContrast
                    ? Color.FromArgb(200, 212, 224)
                    : Color.FromArgb(142, 158, 174);
            }
        }

        public static Color StatusGood => Color.FromArgb(68, 194, 124);
        public static Color StatusWarning => Color.FromArgb(234, 178, 62);
        public static Color StatusDanger => Color.FromArgb(224, 78, 86);

        public static Color ChartCpu => Accent;
        public static Color ChartMemory => Color.FromArgb(116, 174, 219);
        public static Color ChartStorage => Color.FromArgb(82, 196, 140);
        public static Color ChartNetwork => Color.FromArgb(238, 172, 68);
        public static Color ChartGpu => Color.FromArgb(186, 112, 236);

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
