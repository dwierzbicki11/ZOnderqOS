#!/usr/bin/env bash
# Write ZonderqOS ARM64 + pftf UEFI firmware to a microSD card for Raspberry Pi 4B.
#
#   sudo ./make-rpi4-sd.sh /dev/sdX                      # dry run (default 1-partition Live layout)
#   sudo ./make-rpi4-sd.sh /dev/sdX --apply              # ERASES card, 1-partition Live layout (ZQRPI4)
#   sudo ./make-rpi4-sd.sh /dev/sdX --persistent --apply # ERASES card, 2-partition persistent layout:
#                                                        #   p1: 256 MiB FAT32 ZQRPI4 (UEFI/Limine/boot)
#                                                        #   p2: remaining FAT32 ZONDERQDATA (/boot/slot_a/ZonderqOS.elf)
#
# Files expected next to this script:
#   fw/                 pftf RPi4 UEFI firmware v1.53 (extracted, sha256-verified)
#   BOOTAA64.EFI        Limine (from the ZonderqOS ARM64 ISO)
#   ZonderqOS.elf       ZonderqOS ARM64 kernel
#   limine.conf         Boot entry
#
# Safety: refuses non-removable disks, disks over 256 GB, and any disk with a
# mounted system path (/, /boot, /boot/efi, /home). The internal laptop disk
# can never be selected.
set -euo pipefail

DEV="${1:?usage: sudo $0 /dev/sdX [--persistent] [--apply]}"
shift
APPLY=0
PERSISTENT=0
for arg in "$@"; do
  case "$arg" in
    --apply) APPLY=1 ;;
    --persistent) PERSISTENT=1 ;;
    *) echo "[RPI4-SD][ERROR] unknown option: $arg" >&2; exit 2 ;;
  esac
done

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
if [[ $PERSISTENT -eq 1 ]]; then
  (( size >= 512*1024*1024 )) || die "--persistent requires a microSD card >= 512 MiB"
fi
while read -r mp; do
  case "$mp" in
    /|/boot|/boot/efi|/home|/usr|/var) die "$DEV holds the mounted system path $mp" ;;
  esac
done < <(lsblk -lno MOUNTPOINT "$DEV" | sed '/^$/d')

say "target (layout=$([[ $PERSISTENT -eq 1 ]] && echo persistent-2part || echo live-1part)):"
lsblk -o NAME,SIZE,RM,TRAN,MODEL,LABEL,MOUNTPOINT "$DEV"
if [[ $APPLY -eq 0 ]]; then
  say "dry run: nothing written. If this is the right card, re-run with --apply (ALL DATA ON IT IS ERASED)."
  exit 0
fi

say "unmounting partitions of $DEV"
for p in $(lsblk -lnpo NAME "$DEV" | tail -n +2); do umount "$p" 2>/dev/null || true; done

wipefs -a -q "$DEV"
if [[ $PERSISTENT -eq 1 ]]; then
  say "creating MBR + 2 FAT32 partitions (p1=256 MiB ZQRPI4, p2=ZONDERQDATA)"
  printf 'label: dos\nunit: sectors\nstart=8192, size=524288, type=c, bootable\nstart=532480, type=c\n' | sfdisk -q "$DEV"
else
  say "creating MBR + one FAT32 partition (ZQRPI4)"
  printf 'label: dos\nunit: sectors\nstart=8192, type=c, bootable\n' | sfdisk -q "$DEV"
fi
partprobe "$DEV" 2>/dev/null || true
sleep 2

PART1="$(lsblk -lnpo NAME "$DEV" | sed -n 2p)"
[[ -b "$PART1" ]] || die "partition 1 did not appear"
mkfs.vfat -F 32 -n ZQRPI4 "$PART1" >/dev/null

MNT1="$(mktemp -d /tmp/zq-rpi4-p1-XXXX)"
MNT2=""
cleanup() {
  [[ -n "$MNT2" ]] && { umount "$MNT2" 2>/dev/null || true; rmdir "$MNT2" 2>/dev/null || true; }
  umount "$MNT1" 2>/dev/null || true
  rmdir "$MNT1" 2>/dev/null || true
}
trap cleanup EXIT

mount "$PART1" "$MNT1"
cp -r "$HERE/fw/." "$MNT1/"
rm -f "$MNT1/Readme.md"
mkdir -p "$MNT1/EFI/BOOT" "$MNT1/boot/limine"
cp "$HERE/BOOTAA64.EFI" "$MNT1/EFI/BOOT/BOOTAA64.EFI"
cp "$HERE/ZonderqOS.elf" "$MNT1/boot/ZonderqOS.elf"

if [[ $PERSISTENT -eq 1 ]]; then
  PART2="$(lsblk -lnpo NAME "$DEV" | sed -n 3p)"
  [[ -b "$PART2" ]] || die "partition 2 (ZONDERQDATA) did not appear"
  mkfs.vfat -F 32 -n ZONDERQDATA "$PART2" >/dev/null
  MNT2="$(mktemp -d /tmp/zq-rpi4-p2-XXXX)"
  mount "$PART2" "$MNT2"
  mkdir -p "$MNT2/boot/slot_a" "$MNT2/boot/slot_b" "$MNT2/boot/limine" "$MNT2/etc" "$MNT2/var/log" "$MNT2/home"
  cp "$HERE/ZonderqOS.elf" "$MNT2/boot/slot_a/ZonderqOS.elf"
  cat > "$MNT1/boot/limine/limine.conf" <<'EOF'
timeout: 3
default_entry: 1
graphics: yes
interface_resolution: 1280x720

/ZonderqOS ARM64 (Persistent microSD Slot A)
    protocol: limine
    path: fslabel(ZONDERQDATA):/boot/slot_a/ZonderqOS.elf
    resolution: 1280x720x32

/ZonderqOS ARM64 (Live Fallback on ZQRPI4)
    protocol: limine
    path: boot():/boot/ZonderqOS.elf
    cmdline: zonderq.live=1
    resolution: 1280x720x32
EOF
  cp "$MNT1/boot/limine/limine.conf" "$MNT1/limine.conf"
  cp "$MNT1/boot/limine/limine.conf" "$MNT2/boot/limine/limine.conf"
  cmp -s "$HERE/ZonderqOS.elf" "$MNT2/boot/slot_a/ZonderqOS.elf" || die "ZONDERQDATA kernel copy verification failed"
else
  cp "$HERE/limine.conf" "$MNT1/boot/limine/limine.conf"
  cp "$HERE/limine.conf" "$MNT1/limine.conf"
fi
sync

cmp -s "$HERE/ZonderqOS.elf" "$MNT1/boot/ZonderqOS.elf" || die "kernel copy verification failed"
cmp -s "$HERE/fw/RPI_EFI.fd" "$MNT1/RPI_EFI.fd" || die "firmware copy verification failed"
say "card ready:"
find "$MNT1" -maxdepth 2 | sed "s#$MNT1#  [ZQRPI4]#" | sort
if [[ -n "$MNT2" ]]; then
  find "$MNT2" -maxdepth 3 | sed "s#$MNT2#  [ZONDERQDATA]#" | sort
fi
say "eject the card, put it in the Pi 4, connect HDMI-0 (and serial on GPIO 14/15 at 115200 8N1)."
