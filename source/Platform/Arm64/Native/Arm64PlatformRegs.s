// ZonderqOS ARM64 native system register, cache maintenance, and PSCI helpers.
// Compiled automatically by Cosmos.Build.Asm.targets when CosmosArch == arm64.

.section .text
.balign 4

.global _zonderq_arm64_read_midr_el1
_zonderq_arm64_read_midr_el1:
    mrs     x0, midr_el1
    ret

.global _zonderq_arm64_read_mpidr_el1
_zonderq_arm64_read_mpidr_el1:
    mrs     x0, mpidr_el1
    ret

.global _zonderq_arm64_read_revidr_el1
_zonderq_arm64_read_revidr_el1:
    mrs     x0, revidr_el1
    ret

.global _zonderq_arm64_read_id_aa64pfr0_el1
_zonderq_arm64_read_id_aa64pfr0_el1:
    mrs     x0, id_aa64pfr0_el1
    ret

.global _zonderq_arm64_read_id_aa64isar0_el1
_zonderq_arm64_read_id_aa64isar0_el1:
    mrs     x0, id_aa64isar0_el1
    ret

.global _zonderq_arm64_read_id_aa64isar1_el1
_zonderq_arm64_read_id_aa64isar1_el1:
    mrs     x0, id_aa64isar1_el1
    ret

.global _zonderq_arm64_read_id_aa64mmfr0_el1
_zonderq_arm64_read_id_aa64mmfr0_el1:
    mrs     x0, id_aa64mmfr0_el1
    ret

.global _zonderq_arm64_read_id_aa64mmfr1_el1
_zonderq_arm64_read_id_aa64mmfr1_el1:
    mrs     x0, id_aa64mmfr1_el1
    ret

.global _zonderq_arm64_read_id_aa64mmfr2_el1
_zonderq_arm64_read_id_aa64mmfr2_el1:
    mrs     x0, s3_0_c0_c7_2
    ret

.global _zonderq_arm64_read_ctr_el0
_zonderq_arm64_read_ctr_el0:
    mrs     x0, ctr_el0
    ret

.global _zonderq_arm64_read_clidr_el1
_zonderq_arm64_read_clidr_el1:
    mrs     x0, clidr_el1
    ret

// uint64_t _zonderq_arm64_read_ccsidr_el1(uint32_t csselr)
// Masks IRQ while switching CSSELR_EL1 so an interrupt cannot observe a clobbered selection.
.global _zonderq_arm64_read_ccsidr_el1
_zonderq_arm64_read_ccsidr_el1:
    mrs     x2, daif
    msr     daifset, #2
    msr     csselr_el1, x0
    isb
    mrs     x0, ccsidr_el1
    msr     daif, x2
    ret

.global _zonderq_arm64_read_current_el
_zonderq_arm64_read_current_el:
    mrs     x0, CurrentEL
    ret

.global _zonderq_arm64_read_spsel
_zonderq_arm64_read_spsel:
    mrs     x0, SPSel
    ret

.global _zonderq_arm64_read_daif
_zonderq_arm64_read_daif:
    mrs     x0, daif
    ret

.global _zonderq_arm64_read_sctlr_el1
_zonderq_arm64_read_sctlr_el1:
    mrs     x0, sctlr_el1
    ret

.global _zonderq_arm64_read_tcr_el1
_zonderq_arm64_read_tcr_el1:
    mrs     x0, tcr_el1
    ret

.global _zonderq_arm64_read_vbar_el1
_zonderq_arm64_read_vbar_el1:
    mrs     x0, vbar_el1
    ret

.global _zonderq_arm64_read_cntfrq_el0
_zonderq_arm64_read_cntfrq_el0:
    mrs     x0, cntfrq_el0
    ret

.global _zonderq_arm64_read_cntpct_el0
_zonderq_arm64_read_cntpct_el0:
    isb
    mrs     x0, cntpct_el0
    ret

.global _zonderq_arm64_read_cntp_ctl_el0
_zonderq_arm64_read_cntp_ctl_el0:
    mrs     x0, cntp_ctl_el0
    ret

.global _zonderq_arm64_write_mair_el1
_zonderq_arm64_write_mair_el1:
    dsb     sy
    msr     mair_el1, x0
    isb
    tlbi    vmalle1is
    dsb     sy
    isb
    ret

.global _zonderq_arm64_dc_cvac
_zonderq_arm64_dc_cvac:
    dc      cvac, x0
    ret

.global _zonderq_arm64_dc_civac
_zonderq_arm64_dc_civac:
    dc      civac, x0
    ret

.global _zonderq_arm64_dsb_ish
_zonderq_arm64_dsb_ish:
    dsb     ish
    ret

.global _zonderq_arm64_dsb_ishst
_zonderq_arm64_dsb_ishst:
    dsb     ishst
    ret

.global _zonderq_arm64_dsb_sy
_zonderq_arm64_dsb_sy:
    dsb     sy
    ret

.global _zonderq_arm64_disable_irq_fiq
_zonderq_arm64_disable_irq_fiq:
    msr     daifset, #3
    isb
    ret

.global _zonderq_arm64_wfi
_zonderq_arm64_wfi:
    wfi
    ret

// uint64_t _zonderq_arm64_psci_smc(uint64_t fid, uint64_t a1, uint64_t a2, uint64_t a3)
.global _zonderq_arm64_psci_smc
_zonderq_arm64_psci_smc:
    smc     #0
    ret

// uint64_t _zonderq_arm64_psci_hvc(uint64_t fid, uint64_t a1, uint64_t a2, uint64_t a3)
.global _zonderq_arm64_psci_hvc
_zonderq_arm64_psci_hvc:
    hvc     #0
    ret
