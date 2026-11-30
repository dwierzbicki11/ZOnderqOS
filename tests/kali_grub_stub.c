/*
 * Test-only UEFI PE32+ executable simulating Kali Linux GRUB (/EFI/kali/grubx64.efi)
 * for real QEMU + OVMF cross-partition Limine chainload verification.
 * Emits KALI_GRUB_UEFI_CHAINLOAD_OK to UEFI console, COM1 (0x3F8), and QEMU debugcon (0xE9),
 * then shuts down cleanly so automated OVMF tests verify real execution.
 */
#include <efi.h>
#include <efilib.h>

static void outb_port(unsigned short port, unsigned char val) {
#if defined(__x86_64__)
    __asm__ __volatile__("outb %0, %1" : : "a"(val), "Nd"(port));
#endif
}

static unsigned char inb_port(unsigned short port) {
    unsigned char val = 0;
#if defined(__x86_64__)
    __asm__ __volatile__("inb %1, %0" : "=a"(val) : "Nd"(port));
#endif
    return val;
}

static void emit_serial_and_debugcon(const char *s) {
    for (; *s; s++) {
        outb_port(0x00e9, (unsigned char)*s);
        int spin = 10000;
        while ((inb_port(0x03fd) & 0x20) == 0 && --spin > 0) { }
        outb_port(0x03f8, (unsigned char)*s);
    }
}

EFI_STATUS efi_main(EFI_HANDLE image, EFI_SYSTEM_TABLE *table) {
    InitializeLib(image, table);
    Print(L"KALI_GRUB_UEFI_CHAINLOAD_OK\r\n");
    emit_serial_and_debugcon("KALI_GRUB_UEFI_CHAINLOAD_OK\n");
    uefi_call_wrapper(BS->Stall, 1, (UINTN)200000);
    uefi_call_wrapper(RT->ResetSystem, 4, EfiResetShutdown, EFI_SUCCESS, 0, NULL);
    for (;;) { }
}
