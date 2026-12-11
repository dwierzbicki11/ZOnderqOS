#!/usr/bin/env bash
# Safe, non-destructive Dual-Boot repair & ZonderqOS update script for an already-installed
# ZonderqOS alongside Kali Linux (e.g. ASUS X540LA: /dev/sda1 ESP, /dev/sda2 Kali EXT4, /dev/sda3 ZONDERQDATA).
#
# SAFETY POLICY:
#   - Dry-run by default! Pass --apply explicitly to perform any write.
#   - NEVER touches Kali EXT4 (/dev/sda2) or formats any partition.
#   - NEVER overwrites /EFI/BOOT/BOOTX64.EFI unless --overwrite-bootx64 is explicitly passed.
#   - Reads ESP PARTUUID dynamically via blkid (never hardcoded).
#   - Creates .bak backups before modifying dualboot_entries.cfg and limine.conf.
set -euo pipefail

APPLY=0
OVERWRITE_BOOTX64=0
ESP_MOUNT=""
DATA_MOUNT=""
ESP_DEV=""
KERNEL_ELF=""
BOOTGUARD_EFI=""
LIMINE_EFI=""

usage() {
    cat <<'EOF'
Usage: repair-installed-dualboot.sh --esp-dev <dev> --esp-mount <dir> --data-mount <dir> [options]

Required:
  --esp-dev <dev>          Block device of the EFI System Partition (e.g. /dev/sda1)
  --esp-mount <dir>        Mount point of the EFI System Partition (e.g. /boot/efi or /mnt/esp)
  --data-mount <dir>       Mount point of ZONDERQDATA partition (e.g. /mnt/zonderqdata)

Optional:
  --kernel-elf <file>      New ZonderqOS.elf to deploy to the active slot (ACTIVE_SLOT in boot_state.cfg)
  --bootguard-efi <file>   Updated bootguard.efi to deploy to /EFI/zonderq/BOOTX64.EFI
  --limine-efi <file>      Updated LIMINE.EFI to deploy to /EFI/zonderq/LIMINE.EFI
  --overwrite-bootx64      Explicit consent to update /EFI/BOOT/BOOTX64.EFI (only after verifying BOOTX64_PREV.EFI)
  --apply                  Actually write changes (without --apply, runs in DRY-RUN mode)
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --esp-dev) ESP_DEV="$2"; shift 2 ;;
        --esp-mount) ESP_MOUNT="$2"; shift 2 ;;
        --data-mount) DATA_MOUNT="$2"; shift 2 ;;
        --kernel-elf) KERNEL_ELF="$2"; shift 2 ;;
        --bootguard-efi) BOOTGUARD_EFI="$2"; shift 2 ;;
        --limine-efi) LIMINE_EFI="$2"; shift 2 ;;
        --overwrite-bootx64) OVERWRITE_BOOTX64=1; shift ;;
        --apply) APPLY=1; shift ;;
        -h|--help) usage; exit 0 ;;
        *) echo "Unknown option: $1" >&2; usage; exit 1 ;;
    esac
done

if [[ -z "$ESP_DEV" || -z "$ESP_MOUNT" || -z "$DATA_MOUNT" ]]; then
    echo "ERROR: --esp-dev, --esp-mount, and --data-mount are required." >&2
    usage
    exit 1
fi

if [[ ! -d "$ESP_MOUNT" || ! -d "$DATA_MOUNT" ]]; then
    echo "ERROR: ESP mount ($ESP_MOUNT) or ZONDERQDATA mount ($DATA_MOUNT) does not exist." >&2
    exit 1
fi

PARTUUID="$(blkid -s PARTUUID -o value "$ESP_DEV" 2>/dev/null | tr '[:upper:]' '[:lower:]' || true)"
if [[ -n "$PARTUUID" ]]; then
    SELECTOR="guid(${PARTUUID})"
else
    PARTNUM="$(cat "/sys/class/block/$(basename "$ESP_DEV")/partition" 2>/dev/null || echo "1")"
    SELECTOR="boot(${PARTNUM})"
fi

echo "=== ZonderqOS Dual-Boot Safe Repair & Update Plan ==="
echo "Mode                 : $([[ $APPLY -eq 1 ]] && echo 'APPLY' || echo 'DRY-RUN (no writes)')"
echo "ESP device           : $ESP_DEV"
echo "ESP mount            : $ESP_MOUNT"
echo "ZONDERQDATA mount    : $DATA_MOUNT"
echo "Resolved ESP selector: $SELECTOR"
echo "Preserve BOOTX64.EFI : $([[ $OVERWRITE_BOOTX64 -eq 1 ]] && echo 'NO (explicit --overwrite-bootx64 consent)' || echo 'YES (untouched)')"

ENTRIES_CFG="# ZonderqOS Dual-Boot Chainloader Entries
# Format: PROTOCOL|TITLE|PATH_OR_DRIVE|PARTITION_INDEX|COMMENT|ESP_PARTUUID
"
DUAL_LIMINE=""

add_efi_if_exists() {
    local rel="$1"
    local title="$2"
    local comment="$3"
    if [[ -f "${ESP_MOUNT}${rel}" ]]; then
        local uri="${SELECTOR}:${rel}"
        echo "  [DETECTED] ${title} -> ${uri}"
        ENTRIES_CFG+="efi|${title}|${uri}|1|${comment}|${PARTUUID}
"
        DUAL_LIMINE+="
/${title}
    comment: ${comment}
    protocol: efi
    path: ${uri}
    image_path: ${uri}
"
    fi
}

add_efi_if_exists "/EFI/kali/grubx64.efi" "Kali Linux (GRUB UEFI)" "Chainload Kali Linux via UEFI GRUB"
add_efi_if_exists "/EFI/kali/shimx64.efi" "Kali Linux (Shim UEFI)" "Chainload Kali Linux via UEFI Shim"
add_efi_if_exists "/EFI/Microsoft/Boot/bootmgfw.efi" "Windows Boot Manager" "Chainload Microsoft Windows Boot Manager"
add_efi_if_exists "/EFI/ubuntu/grubx64.efi" "Ubuntu Linux (GRUB UEFI)" "Chainload Ubuntu Linux via UEFI GRUB"
add_efi_if_exists "/EFI/debian/grubx64.efi" "Debian GNU/Linux (GRUB UEFI)" "Chainload Debian GNU/Linux via UEFI GRUB"
add_efi_if_exists "/EFI/BOOT/BOOTX64_PREV.EFI" "Previous UEFI OS (Fallback Bootloader)" "Chainload backed-up pre-existing /EFI/BOOT/BOOTX64_PREV.EFI"

# The slot ZonderqOS boots comes from boot_state.cfg (ACTIVE_SLOT); --kernel-elf goes there.
BOOT_STATE="${DATA_MOUNT}/boot/boot_state.cfg"
ACTIVE_SLOT="A"
if [[ -f "$BOOT_STATE" ]]; then
    v="$(sed -n 's/^ACTIVE_SLOT=\([AB]\)\r\{0,1\}$/\1/p' "$BOOT_STATE" | head -n1)"
    [[ -n "$v" ]] && ACTIVE_SLOT="$v"
fi
if [[ "$ACTIVE_SLOT" == "B" ]]; then SLOT_LETTER=b; OTHER_SLOT=A; OTHER_LETTER=a; else SLOT_LETTER=a; OTHER_SLOT=B; OTHER_LETTER=b; fi
PREVIOUS_ENTRY=""
if [[ -f "$BOOT_STATE" ]] && grep -qiE "^SLOT_${OTHER_SLOT}_STATUS=healthy" "$BOOT_STATE" \
   && [[ -f "${DATA_MOUNT}/boot/slot_${OTHER_LETTER}/ZonderqOS.elf" ]]; then
    PREVIOUS_ENTRY="//ZonderqOS (previous version)
    protocol: limine
    resolution: 1366x768x32
    path: fslabel(ZONDERQDATA):/boot/slot_${OTHER_LETTER}/ZonderqOS.elf
"
fi

# Same layout as source/Core/Updates/LimineConfigText.cs: one ZonderqOS entry; the slot is
# the \${ZQ_SLOT} macro (EFI BootGuard flips it for a trial boot of a new version).
LIMINE_CONF="# ZonderqOS boot menu. \${ZQ_SLOT} is the A/B slot ZonderqOS boots;
# the system and EFI BootGuard set it, do not edit by hand.
\${ZQ_SLOT}=${SLOT_LETTER}
timeout: 5
default_entry: 1
remember_last_entry: no

/ZonderqOS
    protocol: limine
    resolution: 1366x768x32
    path: fslabel(ZONDERQDATA):/boot/slot_\${ZQ_SLOT}/ZonderqOS.elf

/Advanced options
    comment: Previous ZonderqOS version and recovery
${PREVIOUS_ENTRY}//ZonderqOS Recovery
    protocol: limine
    resolution: 1366x768x32
    path: boot():/boot/ZonderqOS.elf
${DUAL_LIMINE}"

if [[ $APPLY -ne 1 ]]; then
    echo
    echo "--- Planned limine.conf ---"
    printf '%s\n' "$LIMINE_CONF"
    echo "[DRY-RUN] No files were modified. Re-run with --apply to write."
    exit 0
fi

atomic_write() {
    local dst="$1"
    local content="$2"
    mkdir -p "$(dirname "$dst")"
    printf '%s' "$content" > "${dst}.tmp"
    sync
    if [[ -f "$dst" ]]; then
        cp -f "$dst" "${dst}.bak"
    fi
    mv -f "${dst}.tmp" "$dst"
}

atomic_write "${DATA_MOUNT}/boot/dualboot_entries.cfg" "$ENTRIES_CFG"
atomic_write "${DATA_MOUNT}/boot/limine/limine.conf" "$LIMINE_CONF"
atomic_write "${DATA_MOUNT}/boot/limine.conf" "$LIMINE_CONF"
atomic_write "${DATA_MOUNT}/limine.conf" "$LIMINE_CONF"

if [[ -n "$KERNEL_ELF" && -f "$KERNEL_ELF" ]]; then
    mkdir -p "${DATA_MOUNT}/boot/slot_${SLOT_LETTER}"
    cp -f "$KERNEL_ELF" "${DATA_MOUNT}/boot/slot_${SLOT_LETTER}/ZonderqOS.elf.tmp"
    mv -f "${DATA_MOUNT}/boot/slot_${SLOT_LETTER}/ZonderqOS.elf.tmp" "${DATA_MOUNT}/boot/slot_${SLOT_LETTER}/ZonderqOS.elf"
    cp -f "$KERNEL_ELF" "${DATA_MOUNT}/boot/ZonderqOS.elf.tmp"
    mv -f "${DATA_MOUNT}/boot/ZonderqOS.elf.tmp" "${DATA_MOUNT}/boot/ZonderqOS.elf"
    sha256sum "$KERNEL_ELF" | awk '{print $1}' > "${DATA_MOUNT}/boot/slot_${SLOT_LETTER}/kernel.sha256"
    echo "[OK] Updated the ZonderqOS kernel ELF and SHA-256 in the active slot ${ACTIVE_SLOT}."
fi

if [[ -n "$BOOTGUARD_EFI" && -f "$BOOTGUARD_EFI" ]]; then
    mkdir -p "${ESP_MOUNT}/EFI/zonderq"
    cp -f "$BOOTGUARD_EFI" "${ESP_MOUNT}/EFI/zonderq/BOOTX64.EFI"
    echo "[OK] Updated ${ESP_MOUNT}/EFI/zonderq/BOOTX64.EFI."
    if [[ $OVERWRITE_BOOTX64 -eq 1 ]]; then
        if [[ -f "${ESP_MOUNT}/EFI/BOOT/BOOTX64.EFI" && ! -f "${ESP_MOUNT}/EFI/BOOT/BOOTX64_PREV.EFI" ]]; then
            cp -f "${ESP_MOUNT}/EFI/BOOT/BOOTX64.EFI" "${ESP_MOUNT}/EFI/BOOT/BOOTX64_PREV.EFI"
        fi
        cp -f "$BOOTGUARD_EFI" "${ESP_MOUNT}/EFI/BOOT/BOOTX64.EFI"
        echo "[OK] Updated ${ESP_MOUNT}/EFI/BOOT/BOOTX64.EFI (with explicit --overwrite-bootx64 consent)."
    fi
fi

if [[ -n "$LIMINE_EFI" && -f "$LIMINE_EFI" ]]; then
    mkdir -p "${ESP_MOUNT}/EFI/zonderq"
    cp -f "$LIMINE_EFI" "${ESP_MOUNT}/EFI/zonderq/LIMINE.EFI"
    echo "[OK] Updated ${ESP_MOUNT}/EFI/zonderq/LIMINE.EFI."
    if [[ $OVERWRITE_BOOTX64 -eq 1 ]]; then
        cp -f "$LIMINE_EFI" "${ESP_MOUNT}/EFI/BOOT/LIMINE.EFI"
    fi
fi

sync
echo "[OK] Dual-Boot repair & update complete (.bak backups preserved; Kali EXT4 untouched)."
