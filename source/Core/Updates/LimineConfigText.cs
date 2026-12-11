using System;
using System.Text;

namespace ZonderqOS.SystemCore.Updates
{
    /// <summary>
    /// The one place that writes ZonderqOS's Limine menu. The menu shows a single
    /// "ZonderqOS" entry: the A/B slot it boots is the <c>${ZQ_SLOT}</c> macro, which
    /// BootSlotManager sets to the confirmed slot and EFI BootGuard flips to the
    /// pending slot for a probation boot (a one-character write). The previous
    /// version and the recovery kernel stay reachable in a collapsed
    /// "Advanced options" directory, for a kernel that cannot start at all.
    /// </summary>
    public static class LimineConfigText
    {
        public const string SlotMacroLine = "${ZQ_SLOT}=";
        public const string MainEntryTitle = "/ZonderqOS";
        public const string MainEntryPath = "fslabel(ZONDERQDATA):/boot/slot_${ZQ_SLOT}/ZonderqOS.elf";
        private const string Resolution = "    resolution: 1366x768x32\n";

        /// <param name="bootSlot">"A" or "B": the slot the ZonderqOS entry boots.</param>
        /// <param name="previousSlot">The other slot when it holds a kernel, else null.</param>
        /// <param name="dualBootSection">Other operating systems (Kali, Windows...), may be empty.</param>
        public static string Build(string bootSlot, string previousSlot, string dualBootSection)
        {
            string slot = SlotLetter(bootSlot);
            var sb = new StringBuilder(1024);
            sb.Append("# ZonderqOS boot menu. ${ZQ_SLOT} is the A/B slot ZonderqOS boots;\n");
            sb.Append("# the system and EFI BootGuard set it, do not edit by hand.\n");
            sb.Append(SlotMacroLine).Append(slot).Append('\n');
            sb.Append("timeout: 5\n");
            sb.Append("default_entry: 1\n");
            sb.Append("remember_last_entry: no\n\n");

            sb.Append(MainEntryTitle).Append('\n');
            sb.Append("    protocol: limine\n").Append(Resolution);
            sb.Append("    path: ").Append(MainEntryPath).Append("\n\n");

            sb.Append("/Advanced options\n");
            sb.Append("    comment: Previous ZonderqOS version and recovery\n");
            if (!string.IsNullOrEmpty(previousSlot))
            {
                sb.Append("//ZonderqOS (previous version)\n");
                sb.Append("    protocol: limine\n").Append(Resolution);
                sb.Append("    path: fslabel(ZONDERQDATA):/boot/slot_").Append(SlotLetter(previousSlot))
                  .Append("/ZonderqOS.elf\n");
            }
            sb.Append("//ZonderqOS Recovery\n");
            sb.Append("    protocol: limine\n").Append(Resolution);
            sb.Append("    path: boot():/boot/ZonderqOS.elf\n");

            if (!string.IsNullOrEmpty(dualBootSection))
                sb.Append('\n').Append(dualBootSection);
            return sb.ToString();
        }

        /// <summary>True for a config this class wrote (any slot).</summary>
        public static bool IsCurrentFormat(string text)
        {
            return !string.IsNullOrEmpty(text) &&
                   text.IndexOf("\n" + SlotMacroLine, StringComparison.Ordinal) >= 0 &&
                   text.IndexOf(MainEntryPath, StringComparison.Ordinal) >= 0;
        }

        /// <summary>A config that can boot an installed system: this format or the old per-slot menu.</summary>
        public static bool IsBootableInstallConfig(string text)
        {
            if (string.IsNullOrEmpty(text))
                return false;
            return IsCurrentFormat(text) ||
                   (text.IndexOf("/ZonderqOS Slot A", StringComparison.Ordinal) >= 0 &&
                    text.IndexOf("fslabel(ZONDERQDATA):/boot/slot_a/ZonderqOS.elf", StringComparison.Ordinal) >= 0);
        }

        private static string SlotLetter(string slot)
        {
            return string.Equals(slot, "B", StringComparison.OrdinalIgnoreCase) ? "b" : "a";
        }
    }
}
