using System;

namespace ZonderqOS.SystemCore
{
    /// <summary>
    /// Single source of truth for ZonderqOS version, release channel, build number, and runtime slot.
    /// - DisplayVersion ("v2.1.1-alpha") is the ZonderqOS Alpha release line displayed across GUI/About/Sysinfo.
    /// - KernelVersion ("1.0.2") preserves wire/manifest compatibility with existing OTA manifests and
    ///   historical update records. KernelBuild is raised for every release (3120 = v2.0.0/v2.1.0,
    ///   3121 = v2.1.1-alpha, 3122 = first OTA package over GitHub, 3123 = single-entry boot menu and automatic online check) because UpdateManager.IsNewerVersion compares the build number when
    ///   KernelVersion is equal.
    /// </summary>
    public static class KernelBuildInfo
    {
        public const string ProductName = "ZonderqOS";
        public const string ReleaseChannel = "Alpha";
#if ZONDERQ_RPI4
        // Raspberry Pi 4 (ARM64) preview line, built by tools/build-rpi4-diag.sh.
        public const string DisplayVersion = "v2.2.0-alpha-rpi4";
#else
        public const string DisplayVersion = "v2.1.1-alpha";
#endif
        public const string DisplayTitle = "ZonderqOS " + DisplayVersion;

        public const string KernelVersion = "1.0.2";
        public const int KernelBuild = 3123;
        #if ZONDERQ_ARCH_ARM64
        public const string Architecture = "arm64";
#else
        public const string Architecture = "x86_64";
#endif
        /// <summary>The stock Cosmos SDK release this kernel is built on (must match ZonderqOS.csproj).</summary>
        public const string CosmosSdkVersion = "3.0.100";
        public const string CosmosVersion = "Cosmos " + CosmosSdkVersion + " Native Core";
#if ZONDERQ_BUILD_STAMP
        // Generated at build time by ZonderqOS.csproj (ZonderqGenerateBuildStamp).
        public const string GitCommit = KernelBuildStamp.GitCommit;
        public const string CompileTimestamp = KernelBuildStamp.CompileTimestamp;
#else
        // Host-side test builds that link this file without the kernel project.
        public const string GitCommit = "unknown";
        public const string CompileTimestamp = "unknown";
#endif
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
