#!/usr/bin/env bash
# Write ZonderqOS ARM64 (Live, experimental) + pftf UEFI firmware to a microSD card
# for a Raspberry Pi 4.
#
#   sudo ./make-rpi4-sd.sh /dev/sdX            # dry run: shows the card, writes nothing
#   sudo ./make-rpi4-sd.sh /dev/sdX --apply    # ERASES the card and writes it
#
# Files expected next to this script:
#   fw/                 pftf RPi4 UEFI firmware v1.53 (extracted, sha256-verified)
#   BOOTAA64.EFI        Limine (from the ZonderqOS ARM64 ISO)
#   ZonderqOS.elf       ZonderqOS ARM64 kernel
#   limine.conf         Live boot entry
#
# Safety: refuses non-removable disks, disks over 256 GB, and any disk with a
# mounted system path (/, /boot, /boot/efi, /home). The internal laptop disk
# can never be selected.
set -euo pipefail

DEV="${1:?usage: sudo $0 /dev/sdX [--apply]}"
APPLY=0; [[ "${2:-}" == "--apply" ]] && APPLY=1
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
die() { echo "[RPI4-SD][ERROR] $*" >&2; exit 1; }
say() { echo "[RPI4-SD] $*"; }

[[ $EUID -eq 0 ]] || die "run with sudo"
for f in fw/RPI_EFI.fd fw/start4.elf fw/fixup4.dat fw/config.txt fw/bcm2711-rpi-4-b.dtb BOOTAA64.EFI ZonderqOS.elf limine.conf; do
  [[ -s "$HERE/$f" ]] || die "missing $HERE/$f"
done
[[ -b "$DEV" ]] || die "$DEV is not a block device"
[[ "$(lsblk -dno TYPE "$DEV")" == disk ]] || die "$DEV is not a whole disk (give /dev/sdX or /dev/mmcblkN, not a partition)"

rm_flag="$(lsblk -dno RM "$DEV" | tr -d ' ')"
tran="$(lsblk -dno TRAN "$DEV" | tr -d ' ')"
size="$(lsblk -dbno SIZE "$DEV")"
[[ "$rm_flag" == 1 || "$tran" == usb || "$DEV" == /dev/mmcblk* ]] || die "$DEV is not removable (RM=$rm_flag TRAN=$tran)"
(( size > 0 && size <= 256*1024*1024*1024 )) || die "$DEV size $size bytes is outside 1 B..256 GB"
while read -r mp; do
  case "$mp" in
    /|/boot|/boot/efi|/home|/usr|/var) die "$DEV holds the mounted system path $mp" ;;
  esac
done < <(lsblk -lno MOUNTPOINT "$DEV" | sed '/^$/d')

say "target:"
lsblk -o NAME,SIZE,RM,TRAN,MODEL,LABEL,MOUNTPOINT "$DEV"
if [[ $APPLY -eq 0 ]]; then
  say "dry run: nothing written. If this is the right card, re-run with --apply (ALL DATA ON IT IS ERASED)."
  exit 0
fi

say "unmounting partitions of $DEV"
for p in $(lsblk -lnpo NAME "$DEV" | tail -n +2); do umount "$p" 2>/dev/null || true; done

say "creating MBR + one FAT32 partition"
wipefs -a -q "$DEV"
printf 'label: dos\nunit: sectors\nstart=8192, type=c, bootable\n' | sfdisk -q "$DEV"
partprobe "$DEV" 2>/dev/null || true
sleep 2
PART="$(lsblk -lnpo NAME "$DEV" | sed -n 2p)"
[[ -b "$PART" ]] || die "partition did not appear"
mkfs.vfat -F 32 -n ZQRPI4 "$PART" >/dev/null

MNT="$(mktemp -d /tmp/zq-rpi4-XXXX)"
mount "$PART" "$MNT"
trap 'umount "$MNT" 2>/dev/null; rmdir "$MNT" 2>/dev/null' EXIT
cp -r "$HERE/fw/." "$MNT/"
rm -f "$MNT/Readme.md"
mkdir -p "$MNT/EFI/BOOT" "$MNT/boot/limine"
cp "$HERE/BOOTAA64.EFI" "$MNT/EFI/BOOT/BOOTAA64.EFI"
cp "$HERE/ZonderqOS.elf" "$MNT/boot/ZonderqOS.elf"
cp "$HERE/limine.conf" "$MNT/boot/limine/limine.conf"
cp "$HERE/limine.conf" "$MNT/limine.conf"
sync

cmp -s "$HERE/ZonderqOS.elf" "$MNT/boot/ZonderqOS.elf" || die "kernel copy verification failed"
cmp -s "$HERE/fw/RPI_EFI.fd" "$MNT/RPI_EFI.fd" || die "firmware copy verification failed"
say "card ready:"
find "$MNT" -maxdepth 2 | sed "s#$MNT#  #" | sort
say "eject the card, put it in the Pi 4, connect HDMI (and serial on GPIO 14/15 at 115200)."
