#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ISO_PATH="${1:-$ROOT_DIR/output-x64/ZonderqOS.iso}"
WORK_DIR="$(mktemp -d /tmp/zonderqos-real-bootguard-XXXXXX)"
trap 'rm -rf "$WORK_DIR"' EXIT

if [ ! -s "$ISO_PATH" ]; then
    echo "FAIL: ISO not found at $ISO_PATH"
    exit 1
fi

make -C "$ROOT_DIR/tools/bootguard" all >/dev/null

# Extract production Limine BOOTX64.EFI and ZonderqOS.elf from the built x64 ISO
mkdir -p "$WORK_DIR/iso_extract"
if command -v xorriso >/dev/null 2>&1; then
    if xorriso -osirrox on -indev "$ISO_PATH" -extract /EFI/BOOT/LIMINE.EFI "$WORK_DIR/iso_extract/limine_x64.efi" >/dev/null 2>&1; then
        true
    else
        xorriso -osirrox on -indev "$ISO_PATH" -extract /EFI/BOOT/BOOTX64.EFI "$WORK_DIR/iso_extract/limine_x64.efi" >/dev/null 2>&1
    fi
    xorriso -osirrox on -indev "$ISO_PATH" -extract /boot/ZonderqOS.elf "$WORK_DIR/iso_extract/ZonderqOS.elf" >/dev/null 2>&1
else
    echo "FAIL: xorriso required to extract production Limine and ELF from ISO"
    exit 1
fi

test -s "$WORK_DIR/iso_extract/limine_x64.efi"
test -s "$WORK_DIR/iso_extract/ZonderqOS.elf"

# Create disposable 192 MiB MBR-partitioned disk image with:
#   Part 1: 40 MiB EFI System Partition (0xEF, LBA 2048..83967) -> BOOTX64.EFI (BootGuard) + LIMINE.EFI
#   Part 2: 144 MiB ZONDERQDATA FAT32 (0x0C, LBA 83968..378879) -> /boot/slot_a/ZonderqOS.elf + boot_state.cfg + limine.conf
IMG="$WORK_DIR/bootguard_real.img"
truncate -s 192M "$IMG"
printf 'label: dos\nunit: sectors\nstart=2048, size=81920, type=ef\nstart=83968, size=294912, type=c, bootable\n' | sfdisk "$IMG" >/dev/null

ESP_OFF=$((2048 * 512))
DATA_OFF=$((83968 * 512))
mkfs.vfat -I -F 32 -s 1 -n ZQESP -h 2048 --offset 2048 "$IMG" 40960 >/dev/null
mkfs.vfat -I -F 32 -n ZONDERQDATA -h 83968 --offset 83968 "$IMG" 147456 >/dev/null

# Populate ESP (no shadowing limine.conf on ESP)
mmd -i "$IMG@@$ESP_OFF" ::/EFI ::/EFI/BOOT
mcopy -i "$IMG@@$ESP_OFF" "$ROOT_DIR/tools/bootguard/build/bootguard.efi" ::/EFI/BOOT/BOOTX64.EFI
mcopy -i "$IMG@@$ESP_OFF" "$WORK_DIR/iso_extract/limine_x64.efi" ::/EFI/BOOT/LIMINE.EFI

# Populate ZONDERQDATA with armed BootGuard state, authoritative limine.conf, and real kernel ELF
cat > "$WORK_DIR/boot_state.cfg" <<'STATE'
# ZonderqOS A/B Bootloader State Configuration
ACTIVE_SLOT=A
FALLBACK_SLOT=B
PENDING_SLOT=
BOOT_ATTEMPTS=0
BOOTGUARD_PREBOOT=1
BOOTGUARD_FALLBACK=0
MAX_BOOT_ATTEMPTS=3
SLOT_A_STATUS=HEALTHY
SLOT_A_VERSION=2.0.0-alfa
SLOT_A_BUILD=3120
SLOT_B_STATUS=EMPTY
SLOT_B_VERSION=
SLOT_B_BUILD=0
STATE

cat > "$WORK_DIR/limine.conf" <<'LIMINE'
timeout: 1
default_entry: 1
remember_last_entry: no

/ZonderqOS Slot A
    protocol: limine
    resolution: 1366x768x32
    path: fslabel(ZONDERQDATA):/boot/slot_a/ZonderqOS.elf

/ZonderqOS Slot B
    protocol: limine
    resolution: 1366x768x32
    path: fslabel(ZONDERQDATA):/boot/slot_b/ZonderqOS.elf
LIMINE

mmd -i "$IMG@@$DATA_OFF" ::/boot ::/boot/slot_a ::/boot/slot_b ::/boot/limine
mcopy -i "$IMG@@$DATA_OFF" "$WORK_DIR/iso_extract/ZonderqOS.elf" ::/boot/slot_a/ZonderqOS.elf
mcopy -i "$IMG@@$DATA_OFF" "$WORK_DIR/boot_state.cfg" ::/boot/boot_state.cfg
mcopy -i "$IMG@@$DATA_OFF" "$WORK_DIR/limine.conf" ::/boot/limine/limine.conf
mcopy -i "$IMG@@$DATA_OFF" "$WORK_DIR/limine.conf" ::/boot/limine.conf

OVMF_CODE="/usr/share/OVMF/OVMF_CODE_4M.fd"
OVMF_VARS="/usr/share/OVMF/OVMF_VARS_4M.fd"
cp "$OVMF_VARS" "$WORK_DIR/OVMF_VARS.fd"

SERIAL_LOG="$WORK_DIR/serial.log"
timeout 45 qemu-system-x86_64 \
    -machine q35 -accel tcg -cpu Nehalem,+rdrand,+rdseed \
    -m 2048M -smp 1 -vga std \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "if=pflash,format=raw,file=$WORK_DIR/OVMF_VARS.fd" \
    -device ich9-ahci,id=ahci0 \
    -drive "file=$IMG,if=none,id=ahcidisk0,format=raw,cache=directsync" \
    -device ide-hd,drive=ahcidisk0,bus=ahci0.0 \
    -serial "file:$SERIAL_LOG" \
    -display none \
    -no-reboot || true

echo "=== OVMF Real Chainload Serial Output ==="
cat "$SERIAL_LOG" | tail -n 45

if grep -q "BootGuard: choosing slot A" "$SERIAL_LOG" && grep -q "\[Kernel\] Calling Run()" "$SERIAL_LOG"; then
    echo "REAL BOOTGUARD CHAINLOAD OVMF PASS (BootGuard -> LIMINE.EFI -> ZonderqOS.elf [Kernel] Calling Run())"
    exit 0
else
    echo "FAIL: Missing real BootGuard slot selection or [Kernel] Calling Run() marker on COM1"
    exit 1
fi
