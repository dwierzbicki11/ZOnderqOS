using System.Runtime.InteropServices;

namespace ZonderqOS.Platform.Arm64
{
    /// <summary>
    /// Direct P/Invoke bridge to ARMv8-A system register, cache maintenance,
    /// page-table, and PSCI assembly routines (both ZonderqOS Arm64PlatformRegs.s
    /// and stock Cosmos 3.0.100 PageTable.s / Timer.s).
    /// </summary>
    internal static class Arm64NativeRegs
    {
        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_midr_el1"), SuppressGCTransition]
        public static extern ulong ReadMidrEl1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_mpidr_el1"), SuppressGCTransition]
        public static extern ulong ReadMpidrEl1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_revidr_el1"), SuppressGCTransition]
        public static extern ulong ReadRevidrEl1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_id_aa64pfr0_el1"), SuppressGCTransition]
        public static extern ulong ReadIdAa64Pfr0El1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_id_aa64isar0_el1"), SuppressGCTransition]
        public static extern ulong ReadIdAa64Isar0El1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_id_aa64isar1_el1"), SuppressGCTransition]
        public static extern ulong ReadIdAa64Isar1El1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_id_aa64mmfr0_el1"), SuppressGCTransition]
        public static extern ulong ReadIdAa64Mmfr0El1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_id_aa64mmfr1_el1"), SuppressGCTransition]
        public static extern ulong ReadIdAa64Mmfr1El1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_id_aa64mmfr2_el1"), SuppressGCTransition]
        public static extern ulong ReadIdAa64Mmfr2El1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_ctr_el0"), SuppressGCTransition]
        public static extern ulong ReadCtrEl0();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_clidr_el1"), SuppressGCTransition]
        public static extern ulong ReadClidrEl1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_ccsidr_el1"), SuppressGCTransition]
        public static extern ulong ReadCcsidrEl1(uint csselr);

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_current_el"), SuppressGCTransition]
        public static extern ulong ReadCurrentEl();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_spsel"), SuppressGCTransition]
        public static extern ulong ReadSpSel();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_daif"), SuppressGCTransition]
        public static extern ulong ReadDaif();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_sctlr_el1"), SuppressGCTransition]
        public static extern ulong ReadSctlrEl1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_tcr_el1"), SuppressGCTransition]
        public static extern ulong ReadTcrEl1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_vbar_el1"), SuppressGCTransition]
        public static extern ulong ReadVbarEl1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_cntfrq_el0"), SuppressGCTransition]
        public static extern ulong ReadCntFrqEl0();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_cntpct_el0"), SuppressGCTransition]
        public static extern ulong ReadCntPctEl0();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_read_cntp_ctl_el0"), SuppressGCTransition]
        public static extern ulong ReadCntpCtlEl0();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_write_mair_el1"), SuppressGCTransition]
        public static extern void WriteMairEl1(ulong mair);

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_dc_cvac"), SuppressGCTransition]
        public static extern void DcCvac(ulong va);

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_dc_civac"), SuppressGCTransition]
        public static extern void DcCivac(ulong va);

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_dsb_ish"), SuppressGCTransition]
        public static extern void DsbIsh();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_dsb_ishst"), SuppressGCTransition]
        public static extern void DsbIshSt();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_dsb_sy"), SuppressGCTransition]
        public static extern void DsbSy();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_disable_irq_fiq"), SuppressGCTransition]
        public static extern void DisableIrqFiq();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_wfi"), SuppressGCTransition]
        public static extern void Wfi();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_psci_smc"), SuppressGCTransition]
        public static extern ulong PsciSmc(ulong fid, ulong a1, ulong a2, ulong a3);

        [DllImport("*", ExactSpelling = true, EntryPoint = "_zonderq_arm64_psci_hvc"), SuppressGCTransition]
        public static extern ulong PsciHvc(ulong fid, ulong a1, ulong a2, ulong a3);

        // Stock Cosmos 3.0.100 ARM64 PageTable.s exports
        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_read_ttbr1_el1"), SuppressGCTransition]
        public static extern ulong ReadTtbr1El1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_read_mair_el1"), SuppressGCTransition]
        public static extern ulong ReadMairEl1();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_va_to_pa"), SuppressGCTransition]
        public static extern ulong VaToPa(ulong va);

        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_tlbi_all"), SuppressGCTransition]
        public static extern void TlbiAll();

        [DllImport("*", ExactSpelling = true, EntryPoint = "_native_arm64_dsb_isb"), SuppressGCTransition]
        public static extern void DsbIsb();
    }
}
