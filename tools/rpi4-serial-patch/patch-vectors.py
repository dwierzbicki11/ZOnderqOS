#!/usr/bin/env python3
"""Patch a COPY of the Cosmos ARM64 exception vector table (CPU/Interrupts.s)
inside obj/ (the NuGet package itself is never modified).

Modes:
  patch-vectors.py generic <Interrupts.s>
      Applies ONLY the EL1t -> EL1h (SP_EL1) boot-thread stack fix in
      _native_arm64_init_exception_vectors. Safe for every ARM64 target
      (QEMU virt, generic UEFI ARM64, Raspberry Pi 4) because it performs no
      board-specific MMIO writes.

  patch-vectors.py rpi4 <Interrupts.s> [trace]
  patch-vectors.py <Interrupts.s> [trace]     (legacy alias for rpi4 mode)
      Applies the SP_EL1 fix plus Raspberry Pi 4 early synchronous fault dump
      (ESR/EC/ISS/ELR/FAR/SPSR/SP/SP_EL0 over PL011 0xFE201000), GPIO 42 ACT LED
      4-pulse fault blink pattern, _zonderq_rpi4_write_mair, and optional
      per-vector character probes ("trace").
"""
import re
import sys

SPSEL_MARKER = "ZONDERQ_EL1H_SP_FIX"

MACRO = """
// ZONDERQ_EL1H_SP_FIX
.macro RPI4_PROBE ch
    msr     contextidr_el1, x0
    msr     tpidrro_el0, x1
    movz    x0, #0x1000
    movk    x0, #0xFE20, lsl #16
    movk    x0, #0xFFFF, lsl #48
    mov     w1, #\\ch
    str     w1, [x0]
    mrs     x1, tpidrro_el0
    mrs     x0, contextidr_el1
.endm
"""

RECURSION_GUARD = """    msr     contextidr_el1, x0
    msr     tpidrro_el0, x1
    mrs     x0, elr_el1
    adr     x1, _native_arm64_exception_vectors
    sub     x0, x0, x1
    cmp     x0, #0x800
    b.lo    __rpi4_sync_dump
    mrs     x1, tpidrro_el0
    mrs     x0, contextidr_el1
"""

CHARS = "s.feS.FE0.23wxyz"   # "." = no probe (IRQ vectors fire 100x/s)

DUMP = r"""
// ---- Raspberry Pi 4: MAIR_EL1 writer (adds Normal Non-Cacheable for DMA) ----
.global _zonderq_rpi4_write_mair
.section .text
.balign 4
_zonderq_rpi4_write_mair:
    dsb     sy
    msr     mair_el1, x0
    isb
    tlbi    vmalle1is
    dsb     sy
    isb
    ret

// ---- Raspberry Pi 4 diagnostic: dump synchronous fault + blink GPIO 42 ACT LED ----
.section .text
.balign 4
__rpi4_sync_dump:
    movz    x0, #0x1000
    movk    x0, #0xFE20, lsl #16
    movk    x0, #0xFFFF, lsl #48
    adr     x1, __rpi4_s_esr
    bl      __rpi4_puts
    mrs     x3, esr_el1
    bl      __rpi4_puthex
    adr     x1, __rpi4_s_ec
    bl      __rpi4_puts
    mrs     x3, esr_el1
    lsr     x3, x3, #26
    and     x3, x3, #0x3F
    bl      __rpi4_puthex8
    adr     x1, __rpi4_s_iss
    bl      __rpi4_puts
    mrs     x3, esr_el1
    and     x3, x3, #0x1FFFFFF
    bl      __rpi4_puthex32
    adr     x1, __rpi4_s_elr
    bl      __rpi4_puts
    mrs     x3, elr_el1
    bl      __rpi4_puthex
    adr     x1, __rpi4_s_far
    bl      __rpi4_puts
    mrs     x3, far_el1
    bl      __rpi4_puthex
    adr     x1, __rpi4_s_spsr
    bl      __rpi4_puts
    mrs     x3, spsr_el1
    bl      __rpi4_puthex
    adr     x1, __rpi4_s_sp
    bl      __rpi4_puts
    mov     x3, sp
    bl      __rpi4_puthex
    adr     x1, __rpi4_s_sp0
    bl      __rpi4_puts
    mrs     x3, sp_el0
    bl      __rpi4_puthex
    adr     x1, __rpi4_s_end
    bl      __rpi4_puts

    // Configure BCM2711 GPIO 42 (ACT LED) as output: GPFSEL4 (0xFE200010) bits [8:6] = 001.
    movz    x0, #0x0000
    movk    x0, #0xFE20, lsl #16
    movk    x0, #0xFFFF, lsl #48
    ldr     w1, [x0, #0x10]
    bic     w1, w1, #(7 << 6)
    orr     w1, w1, #(1 << 6)
    str     w1, [x0, #0x10]
    dsb     sy
    mov     w2, #(1 << 10)          // GPIO 42 = bit 10 of GPSET1 (+0x20) / GPCLR1 (+0x2C)

__rpi4_led_panic_loop:
    mov     w6, #4                  // 4 short pulses = ARM64 synchronous exception fault
__rpi4_led_pulse:
    str     w2, [x0, #0x20]         // LED on
    movz    x7, #0x0000
    movk    x7, #0x0080, lsl #16
1:  subs    x7, x7, #1
    b.ne    1b
    str     w2, [x0, #0x2C]         // LED off
    movz    x7, #0x0000
    movk    x7, #0x0080, lsl #16
2:  subs    x7, x7, #1
    b.ne    2b
    subs    w6, w6, #1
    b.ne    __rpi4_led_pulse
    // Long pause between 4-blink bursts
    movz    x7, #0x0000
    movk    x7, #0x0300, lsl #16
3:  subs    x7, x7, #1
    b.ne    3b
    b       __rpi4_led_panic_loop

// w2 = char, x0 = PL011 UART base; bounded wait so headless/uninit UART never hangs LED blink
__rpi4_putc:
    movz    w8, #0xFFFF
__rpi4_putc_wait:
    ldr     w5, [x0, #0x18]
    tbz     w5, #5, __rpi4_putc_send
    subs    w8, w8, #1
    b.ne    __rpi4_putc_wait
    ret
__rpi4_putc_send:
    str     w2, [x0]
    ret

// x1 = NUL-terminated string; clobbers x1, x2, x5, x8, x10
__rpi4_puts:
    mov     x10, x30
__rpi4_puts_loop:
    ldrb    w2, [x1], #1
    cbz     w2, __rpi4_puts_done
    bl      __rpi4_putc
    b       __rpi4_puts_loop
__rpi4_puts_done:
    mov     x30, x10
    ret

// x3 = value (16 hex digits)
__rpi4_puthex:
    mov     x11, x30
    mov     x4, #60
    b       __rpi4_puthex_loop

// x3 = value (8 hex digits)
__rpi4_puthex32:
    mov     x11, x30
    mov     x4, #28
    b       __rpi4_puthex_loop

// x3 = value (2 hex digits)
__rpi4_puthex8:
    mov     x11, x30
    mov     x4, #4

__rpi4_puthex_loop:
    lsr     x2, x3, x4
    and     x2, x2, #0xF
    cmp     x2, #10
    b.lt    __rpi4_puthex_digit
    add     x2, x2, #55
    b       __rpi4_puthex_emit
__rpi4_puthex_digit:
    add     x2, x2, #48
__rpi4_puthex_emit:
    bl      __rpi4_putc
    subs    x4, x4, #4
    b.ge    __rpi4_puthex_loop
    mov     x30, x11
    ret

__rpi4_s_esr:  .asciz "\n[RPI4-SYNC] ESR=0x"
__rpi4_s_ec:   .asciz " EC=0x"
__rpi4_s_iss:  .asciz " ISS=0x"
__rpi4_s_elr:  .asciz " ELR=0x"
__rpi4_s_far:  .asciz " FAR=0x"
__rpi4_s_spsr: .asciz " SPSR=0x"
__rpi4_s_sp:   .asciz " SP=0x"
__rpi4_s_sp0:  .asciz " SP_EL0=0x"
__rpi4_s_end:  .asciz " (halted, ACT LED 4-blink fault code)\n"
.balign 4
"""


def patch_spsel_only(src: str) -> str:
    patched, n = re.subn(
        r"(_native_arm64_init_exception_vectors:\n)",
        r"\1    mov     x1, sp\n    msr     spsel, #1\n    mov     sp, x1\n",
        src,
        count=1,
    )
    if n != 1:
        sys.exit("[ARM64-VECTORS] _native_arm64_init_exception_vectors not found")
    return "// " + SPSEL_MARKER + "\n" + patched


def main() -> None:
    if len(sys.argv) < 2:
        sys.exit("usage: patch-vectors.py [generic|rpi4] <Interrupts.s> [trace]")

    if sys.argv[1] in ("generic", "rpi4"):
        mode = sys.argv[1]
        if len(sys.argv) < 3:
            sys.exit("usage: patch-vectors.py [generic|rpi4] <Interrupts.s> [trace]")
        path = sys.argv[2]
        trace = len(sys.argv) > 3 and sys.argv[3] == "trace"
    else:
        mode = "rpi4"
        path = sys.argv[1]
        trace = len(sys.argv) > 2 and sys.argv[2] == "trace"

    src = open(path, "r", encoding="utf-8").read()
    if SPSEL_MARKER in src or "RPI4_PROBE" in src:
        print(f"[ARM64-VECTORS] already patched ({mode}): {path}")
        return

    if mode == "generic":
        out = patch_spsel_only(src)
        open(path, "w", encoding="utf-8").write(out)
        print(f"[ARM64-VECTORS] generic mode: boot thread -> SP_EL1 (EL1h) in {path}")
        return

    head, sep, rest = src.partition("_native_arm64_exception_vectors:\n")
    if not sep:
        sys.exit("[RPI4-VECTORS] vector table label not found")
    table, sep2, tail = rest.partition("__exception_common:\n")
    if not sep2:
        sys.exit("[RPI4-VECTORS] __exception_common not found")

    parts = table.split(".balign 0x80\n")
    if len(parts) != 17:
        sys.exit(f"[RPI4-VECTORS] expected 16 vector entries, found {len(parts) - 1}")
    out = [parts[0]]
    for i, body in enumerate(parts[1:]):
        probe = "" if (CHARS[i] == "." or not trace) else f"    RPI4_PROBE {ord(CHARS[i])}\n"
        if i == 4:
            probe = RECURSION_GUARD + probe
        out.append(f".balign 0x80\n{probe}{body}")
    table = "".join(out)

    tail, n = re.subn(
        r"(_native_arm64_init_exception_vectors:\n)",
        r"\1    mov     x1, sp\n    msr     spsel, #1\n    mov     sp, x1\n",
        tail,
        count=1,
    )
    if n != 1:
        sys.exit("[RPI4-VECTORS] _native_arm64_init_exception_vectors not found")

    open(path, "w", encoding="utf-8").write(MACRO + head + sep + table + sep2 + tail + DUMP)
    print(
        "[RPI4-VECTORS] rpi4 mode: boot thread -> SP_EL1 (EL1h); sync dump + ACT LED fault%s in %s"
        % (" + fault probes" if trace else "", path)
    )


if __name__ == "__main__":
    main()
