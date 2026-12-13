namespace ZonderqOS
{
    internal static class SystemSettings
    {
        public static int AccentTheme { get; private set; }
        public static int DesktopBackgroundMode { get; private set; }
        public static int UiScaleMode { get; private set; }
        public static bool HighContrast { get; private set; }
        public static int CustomAccentR { get; private set; }
        public static int CustomAccentG { get; private set; }
        public static int CustomAccentB { get; private set; }

        public static void SetAccentTheme(int value) => AccentTheme = value;
        public static void SetDesktopBackground(int value) => DesktopBackgroundMode = value;
        public static void SetUiScaleMode(int value) => UiScaleMode = value;
        public static void SetHighContrast(bool value) => HighContrast = value;
        public static void SetCustomAccentRgb(int r, int g, int b)
        {
            CustomAccentR = r;
            CustomAccentG = g;
            CustomAccentB = b;
        }
    }
}
