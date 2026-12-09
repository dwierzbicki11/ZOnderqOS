#!/usr/bin/env python3
"""Raspberry Pi 4 diagnostic builds only: instrument a COPY of the Cosmos
ARM64 exception vector table (CPU/Interrupts.s).

Each vector entry first writes one character straight to the Pi 4 PL011 data
register through its Device-mapped HHDM address (0xFFFF0000FE201000, mapped
by ZonderqOS.Rpi4Uart during Serial.ComInit), before touching the stack:
  current EL, SP0 : s i f e      current EL, SPx : S I F E
  lower EL AArch64: 0 1 2 3      lower EL AArch32: w x y z
(IRQ vectors are not probed: the timer fires 100 times a second).
A synchronous exception raised inside the vector table itself dumps
ESR/ELR/FAR/SPSR/SP/SP_EL0 as "[RPI4-SYNC] ..." and halts instead of looping.
FIX: _native_arm64_init_exception_vectors also moves the boot thread onto
SP_EL1 (EL1h); see the comment next to that patch.
x0/x1 are parked in CONTEXTIDR_EL1/TPIDRRO_EL0, which Cosmos does not use.

usage: patch-vectors.py <Interrupts.s> [trace]   (edited in place)
Without "trace" only the SP_EL1 fix and the vector-recursion dump are applied;
the per-vector character probes are diagnostic and opt-in.
"""
import re
import sys

MACRO = """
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

path = sys.argv[1]
TRACE = len(sys.argv) > 2 and sys.argv[2] == "trace"
src = open(path).read()
if "RPI4_PROBE" in src:
    print("[RPI4-VECTORS] already instrumented")
    sys.exit(0)

head, sep, rest = src.partition("_native_arm64_exception_vectors:\n")
if not sep:
    sys.exit("[RPI4-VECTORS] vector table label not found")
table, sep2, tail = rest.partition("__exception_common:\n")
if not sep2:
    sys.exit("[RPI4-VECTORS] __exception_common not found")

parts = table.split(".balign 0x80\n")
if len(parts) != 17:
    sys.exit("[RPI4-VECTORS] expected 16 vector entries, found %d" % (len(parts) - 1))
out = [parts[0]]
for i, body in enumerate(parts[1:]):
    probe = "" if (CHARS[i] == "." or not TRACE) else "    RPI4_PROBE %d\n" % ord(CHARS[i])
    if i == 4:   # current EL, SPx, synchronous: a fault inside the vector table itself is unrecoverable
        probe = RECURSION_GUARD + probe
    out.append(".balign 0x80\n%s%s" % (probe, body))
table = "".join(out)

# Real fix (not a probe): run the boot thread on SP_EL1 (EL1h) like every
# thread Cosmos creates (SPSR 0x3C5). Limine enters the kernel in EL1t on the
# Pi 4 (via its EL2->EL1 drop), leaving SP_EL1 = 0, so the first interrupt
# faulted pushing x0/x1 at 0 - 16 and looped in the vector forever.
tail, n = re.subn(r"(_native_arm64_init_exception_vectors:\n)",
                  r"\1    mov     x1, sp\n    msr     spsel, #1\n    mov     sp, x1\n", tail, count=1)
if n != 1:
    sys.exit("[RPI4-VECTORS] _native_arm64_init_exception_vectors not found")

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

// ---- Raspberry Pi 4 diagnostic: dump the first synchronous exception ----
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
__rpi4_halt:
    wfe
    b       __rpi4_halt

// w2 = char, x0 = UART base; clobbers w5
__rpi4_putc:
    ldr     w5, [x0, #0x18]
    tbnz    w5, #5, __rpi4_putc
    str     w2, [x0]
    ret

// x1 = NUL-terminated string; clobbers x1, x2, x5, x10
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

// x3 = value (16 hex digits); clobbers x2, x4, x5, x11
__rpi4_puthex:
    mov     x11, x30
    mov     x4, #60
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
__rpi4_s_elr:  .asciz " ELR=0x"
__rpi4_s_far:  .asciz " FAR=0x"
__rpi4_s_spsr: .asciz " SPSR=0x"
__rpi4_s_sp:   .asciz " SP=0x"
__rpi4_s_sp0:  .asciz " SP_EL0=0x"
__rpi4_s_end:  .asciz " (halted)\n"
.balign 4
"""
open(path, "w").write(MACRO + head + sep + table + sep2 + tail + DUMP)
print("[RPI4-VECTORS] boot thread -> SP_EL1 (EL1h); vector-recursion dump%s in %s" % (" + fault probes" if TRACE else "", path))
