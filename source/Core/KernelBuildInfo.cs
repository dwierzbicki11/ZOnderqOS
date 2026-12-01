using System;

namespace ZonderqOS.SystemCore
{
    /// <summary>
    /// Single source of truth for ZonderqOS version, release channel, build number, and runtime slot.
    /// - DisplayVersion ("v2.1.1-alpha") is the ZonderqOS Alpha release line displayed across GUI/About/Sysinfo.
    /// - KernelVersion ("1.0.2") and KernelBuild (3120) preserve wire/manifest compatibility with existing
    ///   OTA manifests and historical update records without overwriting history.
    /// </summary>
    public static class KernelBuildInfo
    {
        public const string ProductName = "ZonderqOS";
        public const string ReleaseChannel = "Alpha";
        public const string DisplayVersion = "v2.1.1-alpha";
        public const string DisplayTitle = "ZonderqOS " + DisplayVersion;

        public const string KernelVersion = "1.0.2";
        public const int KernelBuild = 3120;
        #if ZONDERQ_ARCH_ARM64
        public const string Architecture = "arm64";
#else
        public const string Architecture = "x86_64";
#endif
        public const string CosmosVersion = "Cosmos 3.0.99 Native Core";
        public const string GitCommit = "3693a39a";
        public const string CompileTimestamp = "2026-11-23 15:45:00 UTC";
        public const string KernelBinaryName = "ZonderqOS.elf";

        /// <summary>
        /// Boot slot actively reported by the bootloader state manager:
        /// "A", "B", or "ISO_RECOVERY".
        /// </summary>
        public static string RunningSlot { get; internal set; } = "UNKNOWN";

        /// <summary>
        /// True filesystem path to the kernel executable being executed, if mounted.
        /// </summary>
        public static string RunningSlotPath { get; internal set; } = "boot():/boot/ZonderqOS.elf";

        /// <summary>
        /// Whether the current kernel boot has reached desktop/console stability
        /// and has been confirmed healthy by BootSlotManager.
        /// </summary>
        public static bool IsHealthyAndConfirmed { get; internal set; } = false;

        // Built once: these are drawn from render paths (Task Manager, desktop watermark).
        private static readonly string BuildBadge = DisplayTitle + " (Build " + KernelBuild + ")";
        private static readonly string KernelSubtitle = "Kernel " + KernelVersion + " - " + CosmosVersion + " [" + Architecture + "]";

        public static string GetBuildBadge()
        {
            return BuildBadge;
        }

        public static string GetKernelSubtitle()
        {
            return KernelSubtitle;
        }

        public static string GetSummary()
        {
            return $"{DisplayTitle} / Kernel {KernelVersion} (Build {KernelBuild}) [{Architecture}] - {CosmosVersion}";
        }
    }
}
