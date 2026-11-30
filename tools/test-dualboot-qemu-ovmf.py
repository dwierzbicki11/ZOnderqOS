#!/usr/bin/env python3
"""
ZonderqOS Gen3 — Real QEMU/OVMF Single-Disk Non-Destructive Dual-Boot E2E Verification.
Creates a disposable 220 MiB virtual disk with:
  - Partition 1 (0xEF, 64 MiB FAT32 ESP): pre-seeded /EFI/kali/grubx64.efi,
    /EFI/Microsoft/Boot/bootmgfw.efi, and foreign /EFI/BOOT/BOOTX64.EFI
  - Partition 2 (0x83, 40 MiB Kali Linux EXT4): deterministic payload + 0xEF53 superblock
  - ~115 MiB unallocated tail space on the SAME physical disk

Then boots output-x64/ZonderqOS.iso in real QEMU, runs ZonderqInstallerApp in
'Dual-Boot Alongside Existing OS' mode via QMP, and verifies:
  1. Partition 2 (Kali Linux EXT4) SHA-256 is 100% bit-for-bit identical after install.
  2. Partition 1 (shared ESP) preserves Kali GRUB, Windows Boot Manager, backs up
     foreign BOOTX64.EFI -> BOOTX64_PREV.EFI, and installs BootGuard + LIMINE.EFI.
  3. Partition 3 (0x0C ZONDERQDATA) is created in unallocated space with valid
     /boot/dualboot_entries.cfg and /boot/limine/limine.conf chainload entries.
  4. Disconnecting the ISO and booting the single disk directly in real OVMF UEFI
     executes BootGuard -> LIMINE.EFI -> ZonderqOS.elf ([Kernel] Calling Run()).
"""
import hashlib
import json
import os
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from pyfatfs.PyFatFS import PyFatFS

ROOT = Path(__file__).resolve().parent.parent
ISO = ROOT / "output-x64/ZonderqOS.iso"
OVMF_CODE = Path("/usr/share/OVMF/OVMF_CODE_4M.fd")
OVMF_VARS = Path("/usr/share/OVMF/OVMF_VARS_4M.fd")

CHAR_TO_QCODE = {
    " ": ("spc",),
    "-": ("minus",),
    "_": ("shift", "minus"),
    ".": ("dot",),
    "/": ("slash",),
}
for _c in "abcdefghijklmnopqrstuvwxyz0123456789":
    CHAR_TO_QCODE[_c] = (_c,)
for _c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ":
    CHAR_TO_QCODE[_c] = ("shift", _c.lower())


def qmp_connect(sock_path: Path):
    conn = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    conn.settimeout(15)
    conn.connect(str(sock_path))
    ch = conn.makefile("rwb", buffering=0)
    greeting = json.loads(ch.readline())
    assert "QMP" in greeting, f"Missing QMP greeting: {greeting}"
    qmp_cmd(ch, {"execute": "qmp_capabilities"})
    return conn, ch


def qmp_cmd(ch, cmd):
    ch.write((json.dumps(cmd) + "\r\n").encode("ascii"))
    while True:
        line = ch.readline()
        if not line:
            raise RuntimeError("QMP connection closed unexpectedly")
        reply = json.loads(line)
        if "error" in reply:
            raise RuntimeError(f"QMP error: {reply['error']}")
        if "return" in reply:
            return reply["return"]


def send_keys(ch, *keys, delay=0.14):
    qmp_cmd(
        ch,
        {
            "execute": "send-key",
            "arguments": {
                "keys": [{"type": "qcode", "data": k} for k in keys],
                "hold-time": 70,
            },
        },
    )
    time.sleep(delay)


def type_string(ch, text: str, enter=False, pause=0.35):
    for c in text:
        send_keys(ch, *CHAR_TO_QCODE[c], delay=0.10)
    if enter:
        send_keys(ch, "ret", delay=0.25)
    time.sleep(pause)


def wait_for_serial_marker(proc, serial_log: Path, marker: str, timeout_sec: float = 75.0):
    t0 = time.time()
    while time.time() - t0 < timeout_sec:
        if proc.poll() is not None:
            tail = serial_log.read_text(errors="ignore")[-1500:] if serial_log.exists() else ""
            raise RuntimeError(f"QEMU exited early (code={proc.returncode}) waiting for '{marker}':\n{tail}")
        if serial_log.exists():
            text = serial_log.read_text(errors="ignore")
            if marker in text:
                return text
        time.sleep(0.5)
    tail = serial_log.read_text(errors="ignore")[-1500:] if serial_log.exists() else ""
    raise TimeoutError(f"Timed out after {timeout_sec}s waiting for '{marker}' in serial log:\n{tail}")


def sha256_slice(path: Path, offset: int, length: int) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        f.seek(offset)
        remaining = length
        while remaining > 0:
            chunk = f.read(min(remaining, 1024 * 1024))
            if not chunk:
                break
            h.update(chunk)
            remaining -= len(chunk)
    return h.hexdigest()


def parse_mbr_partitions(disk_path: Path):
    with open(disk_path, "rb") as f:
        mbr = f.read(512)
    assert len(mbr) == 512 and mbr[510] == 0x55 and mbr[511] == 0xAA, "Invalid MBR 0x55AA signature"
    parts = []
    for slot in range(4):
        entry = mbr[446 + slot * 16 : 446 + (slot + 1) * 16]
        sys_id = entry[4]
        start_lba, sector_count = struct.unpack("<II", entry[8:16])
        if sys_id != 0 and sector_count > 0:
            parts.append(
                {
                    "slot": slot,
                    "boot_flag": entry[0],
                    "sys_id": sys_id,
                    "start_lba": start_lba,
                    "sector_count": sector_count,
                }
            )
    return mbr, parts


def main():
    assert ISO.exists(), f"Missing ISO at {ISO}"
    assert OVMF_CODE.exists() and OVMF_VARS.exists(), "OVMF firmware files missing"

    work_dir = Path(tempfile.mkdtemp(prefix="zonderq-dualboot-qemu-"))
    ok = False
    try:
        disk = work_dir / "single_disk_dualboot_kali_win.img"
        esp_start = 2048
        esp_sectors = 131072      # 64 MiB ESP
        kali_start = esp_start + esp_sectors  # 133120
        kali_sectors = 81920      # 40 MiB Kali EXT4
        # Remaining ~115 MiB (sectors 215040..450559) stays unallocated for ZonderqOS!

        subprocess.run(["truncate", "-s", "220M", str(disk)], check=True)
        p = subprocess.Popen(
            ["sfdisk", str(disk)],
            stdin=subprocess.PIPE,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            text=True,
        )
        sfdisk_script = (
            "label: dos\n"
            "unit: sectors\n"
            f"start={esp_start}, size={esp_sectors}, type=ef\n"
            f"start={kali_start}, size={kali_sectors}, type=83\n"
        )
        p.communicate(sfdisk_script)
        assert p.returncode == 0, "sfdisk failed creating dual-boot base image"

        # Format Partition 1 (ESP) as FAT32 and seed Kali GRUB, Windows Boot Manager, and foreign BOOTX64.EFI
        esp_img = work_dir / "esp_seed.img"
        subprocess.run(["truncate", "-s", str(esp_sectors * 512), str(esp_img)], check=True)
        subprocess.run(["mkfs.vfat", "-F", "32", "-n", "SYSTEM_ESP", "-s", "1", str(esp_img)], check=True, stdout=subprocess.DEVNULL)

        kali_grub_bytes = b"KALI_LINUX_GRUBX64_EFI_BINARY_DUALBOOT_QEMU_TEST"
        win_boot_bytes = b"WINDOWS_BOOT_MANAGER_BOOTMGFW_EFI_DUALBOOT_QEMU_TEST"
        foreign_bootx64 = b"FOREIGN_EXISTING_FALLBACK_BOOTX64_EFI_DUALBOOT_TEST"

        for d in ("::/EFI", "::/EFI/kali", "::/EFI/Microsoft", "::/EFI/Microsoft/Boot", "::/EFI/BOOT"):
            subprocess.run(["mmd", "-i", str(esp_img), d], check=True)

        seed_files = [
            ("kali_grub.efi", "::/EFI/kali/grubx64.efi", kali_grub_bytes),
            ("win_boot.efi", "::/EFI/Microsoft/Boot/bootmgfw.efi", win_boot_bytes),
            ("foreign_boot.efi", "::/EFI/BOOT/BOOTX64.EFI", foreign_bootx64),
        ]
        for fname, dst, payload in seed_files:
            src = work_dir / fname
            src.write_bytes(payload)
            subprocess.run(["mcopy", "-i", str(esp_img), str(src), dst], check=True)

        # Write formatted ESP image into Partition 1 of the single disk
        with open(disk, "r+b") as df, open(esp_img, "rb") as ef:
            df.seek(esp_start * 512)
            shutil.copyfileobj(ef, df)

        # Populate Partition 2 (Kali Linux EXT4) with superblock magic 0xEF53 + deterministic payload
        kali_offset = kali_start * 512
        kali_len = kali_sectors * 512
        with open(disk, "r+b") as df:
            for pos in range(0, kali_len, 4096):
                df.seek(kali_offset + pos)
                df.write(b"KALI_LINUX_ROOTFS_SECTOR_DATA_DO_NOT_MODIFY_2026")
            df.seek(kali_offset + 1024 + 56)
            df.write(b"\x53\xEF")

        kali_sha_before = sha256_slice(disk, kali_offset, kali_len)
        print(f"[DUALBOOT-QEMU] Kali EXT4 Partition 2 SHA-256 BEFORE install: {kali_sha_before}", flush=True)

        # Step 1: Boot patched ISO in real QEMU with this single disk attached as DISK-0
        serial_install = work_dir / "serial_dualboot_install.log"
        qmp_sock = work_dir / "qmp_dualboot.sock"
        cmd_install = [
            "qemu-system-x86_64",
            "-M", "q35", "-accel", "tcg", "-cpu", "Nehalem,+rdrand,+rdseed", "-smp", "1", "-m", "2048M",
            "-vga", "std",
            "-device", "qemu-xhci,id=xhci",
            "-device", "usb-kbd,bus=xhci.0",
            "-device", "usb-tablet,bus=xhci.0",
            "-drive", f"file={ISO},if=none,id=cosmoscd,format=raw,readonly=on",
            "-device", "ide-cd,drive=cosmoscd,bootindex=0", "-boot", "d",
            "-device", "ich9-ahci,id=ahci0",
            "-drive", f"file={disk},if=none,id=ahcidisk0,format=raw,cache=directsync",
            "-device", "ide-hd,drive=ahcidisk0,bus=ahci0.0",
            "-display", "none", "-monitor", "none",
            "-serial", f"file:{serial_install}",
            "-qmp", f"unix:{qmp_sock},server=on,wait=off",
            "-no-reboot",
        ]

        proc = subprocess.Popen(cmd_install)
        try:
            wait_for_serial_marker(proc, serial_install, "[Kernel] Calling Run()", timeout_sec=75.0)
            time.sleep(5.0)

            conn, ch = qmp_connect(qmp_sock)
            try:
                # Screen 1 (Welcome) -> Enter -> Screen 2 (Requirements)
                send_keys(ch, "ret", delay=0.8)
                # Screen 2 (Requirements) -> Enter -> Screen 3 (Select Disk)
                send_keys(ch, "ret", delay=0.8)
                # Screen 3 (Select Disk): DownArrow selects DISK-0 -> Enter -> Screen 4 (Install Type)
                send_keys(ch, "down", delay=0.6)
                send_keys(ch, "ret", delay=0.8)
                # Screen 4 (Install Type): DownArrow x2 selects Mode 2 (Dual-Boot Alongside Existing OS)
                send_keys(ch, "down", delay=0.6)
                send_keys(ch, "down", delay=0.6)
                send_keys(ch, "ret", delay=0.8)
                # Dual-Boot Confirmation Modal: type DISK-0 + Enter -> Screen 5 (User Setup)
                type_string(ch, "DISK-0", enter=True, pause=0.8)
                # Screen 5 (User Setup):
                type_string(ch, "zonderq", enter=True, pause=0.5)
                send_keys(ch, "ret", delay=0.5)  # keep default hostname zonderq-pc
                type_string(ch, "DualBoot2026", enter=True, pause=0.5)
                type_string(ch, "DualBoot2026", enter=True, pause=1.0)

                print("[DUALBOOT-QEMU] Non-destructive Dual-Boot installation started on DISK-0...", flush=True)
                installed_ok = False
                t0 = time.time()
                while time.time() - t0 < 210.0:
                    time.sleep(2.0)
                    with open(disk, "rb") as df:
                        mbr_head = df.read(512)
                    if len(mbr_head) == 512 and mbr_head[218:222] == b"ZQOK":
                        installed_ok = True
                        break
                assert installed_ok, "Dual-Boot installation on DISK-0 timed out before ZQOK completion marker"
                print("[DUALBOOT-QEMU][PASS] Dual-Boot installation completed on single disk (ZQOK verified)!", flush=True)
            finally:
                conn.close()
        finally:
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    proc.kill()

        # Step 2: Verify Kali Linux EXT4 partition is 100% bit-for-bit untouched
        kali_sha_after = sha256_slice(disk, kali_offset, kali_len)
        print(f"[DUALBOOT-QEMU] Kali EXT4 Partition 2 SHA-256 AFTER  install: {kali_sha_after}", flush=True)
        assert kali_sha_before == kali_sha_after, "CRITICAL: Kali Linux EXT4 partition was modified during Dual-Boot!"

        # Step 3: Verify 3 MBR partitions: ESP (0xEF), Kali (0x83), ZONDERQDATA (0x0C)
        mbr, parts = parse_mbr_partitions(disk)
        assert len(parts) == 3, f"Expected 3 MBR partitions after Dual-Boot, found {parts}"
        assert parts[0]["sys_id"] == 0xEF and parts[0]["start_lba"] == esp_start, f"ESP altered: {parts[0]}"
        assert parts[1]["sys_id"] == 0x83 and parts[1]["start_lba"] == kali_start, f"Kali partition altered: {parts[1]}"
        assert parts[2]["sys_id"] == 0x0C and parts[2]["start_lba"] == kali_start + kali_sectors, f"ZONDERQDATA unexpected: {parts[2]}"
        print(f"[DUALBOOT-QEMU][PASS] Verified 3 partitions on single disk: ESP(0xEF) + Kali(0x83) + ZONDERQDATA(0x0C @ LBA {parts[2]['start_lba']}).", flush=True)

        # Step 4: Verify shared ESP files via mtools (case-insensitive FAT32, matching UEFI firmware)
        esp_img_ref = f"{disk}@@{parts[0]['start_lba'] * 512}"
        def mtype_bytes(img_ref: str, fat_path: str) -> bytes:
            res = subprocess.run(["mtype", "-i", img_ref, f"::{fat_path}"], check=True, capture_output=True)
            return res.stdout

        assert mtype_bytes(esp_img_ref, "/EFI/kali/grubx64.efi") == kali_grub_bytes, "Kali /EFI/kali/grubx64.efi corrupted!"
        assert mtype_bytes(esp_img_ref, "/EFI/Microsoft/Boot/bootmgfw.efi") == win_boot_bytes, "Windows /EFI/Microsoft/Boot/bootmgfw.efi corrupted!"
        assert mtype_bytes(esp_img_ref, "/EFI/BOOT/BOOTX64_PREV.EFI") == foreign_bootx64, "Backed up /EFI/BOOT/BOOTX64_PREV.EFI mismatch!"
        assert len(mtype_bytes(esp_img_ref, "/EFI/BOOT/BOOTX64.EFI")) > 1024, "Missing ZonderqOS BootGuard /EFI/BOOT/BOOTX64.EFI"
        assert len(mtype_bytes(esp_img_ref, "/EFI/BOOT/LIMINE.EFI")) > 1024, "Missing /EFI/BOOT/LIMINE.EFI"
        shadow_check = subprocess.run(["mdir", "-i", esp_img_ref, "::/boot/limine/limine.conf"], capture_output=True)
        assert shadow_check.returncode != 0, "Shadowing limine.conf must NOT exist on ESP"
        print("[DUALBOOT-QEMU][PASS] Shared ESP preserved Kali GRUB + Windows Boot Manager + BOOTX64_PREV.EFI alongside BootGuard/Limine.", flush=True)

        # Step 5: Verify ZONDERQDATA limine.conf and dualboot_entries.cfg
        sys_img_ref = f"{disk}@@{parts[2]['start_lba'] * 512}"
        limine_conf = mtype_bytes(sys_img_ref, "/boot/limine/limine.conf").decode("utf-8")
        db_cfg = mtype_bytes(sys_img_ref, "/boot/dualboot_entries.cfg").decode("utf-8")
        assert "/Kali Linux (GRUB UEFI)" in limine_conf and "boot(1):/EFI/kali/grubx64.efi" in limine_conf, "Missing Kali chainload entry boot(1):/EFI/kali/grubx64.efi in limine.conf"
        assert "/Windows Boot Manager" in limine_conf and "boot(1):/EFI/Microsoft/Boot/bootmgfw.efi" in limine_conf, "Missing Windows chainload entry boot(1):/EFI/Microsoft/Boot/bootmgfw.efi in limine.conf"
        assert "/Previous UEFI OS (Fallback Bootloader)" in limine_conf and "boot(1):/EFI/BOOT/BOOTX64_PREV.EFI" in limine_conf, "Missing BOOTX64_PREV.EFI chainload entry with boot(1):"
        assert "boot():/EFI/" not in limine_conf, "Broken empty boot():/EFI/ selector found in limine.conf!"
        print("[DUALBOOT-QEMU][PASS] Verified /boot/dualboot_entries.cfg and /boot/limine/limine.conf chainload entries:", flush=True)
        for line in db_cfg.strip().splitlines():
            print(f"    {line}", flush=True)

        # Step 6: Disconnect ISO completely and boot the single Dual-Boot disk in REAL OVMF UEFI!
        ovmf_vars_copy = work_dir / "OVMF_VARS.fd"
        shutil.copyfile(OVMF_VARS, ovmf_vars_copy)
        serial_uefi = work_dir / "serial_dualboot_ovmf_boot.log"
        cmd_ovmf = [
            "qemu-system-x86_64",
            "-M", "q35", "-accel", "tcg", "-cpu", "Nehalem,+rdrand,+rdseed", "-smp", "1", "-m", "2048M",
            "-drive", f"if=pflash,format=raw,readonly=on,file={OVMF_CODE}",
            "-drive", f"if=pflash,format=raw,file={ovmf_vars_copy}",
            "-vga", "std",
            "-device", "ich9-ahci,id=ahci0",
            "-drive", f"file={disk},if=none,id=ahcidisk0,format=raw,cache=directsync",
            "-device", "ide-hd,drive=ahcidisk0,bus=ahci0.0",
            "-display", "none", "-monitor", "none",
            "-serial", f"file:{serial_uefi}",
            "-no-reboot",
        ]
        proc_ovmf = subprocess.Popen(cmd_ovmf)
        try:
            serial_text = wait_for_serial_marker(proc_ovmf, serial_uefi, "[Kernel] Calling Run()", timeout_sec=75.0)
            assert "Kernel CSPRNG seeded:" in serial_text, "Missing hardware CSPRNG seed line in OVMF Dual-Boot serial log"
            print("[DUALBOOT-QEMU][PASS] Single-Disk Dual-Boot image booted standalone WITHOUT ISO in OVMF UEFI (BootGuard -> LIMINE.EFI -> ZonderqOS.elf + CSPRNG verified)!", flush=True)
        finally:
            if proc_ovmf.poll() is None:
                proc_ovmf.terminate()
                proc_ovmf.wait(timeout=10)

        ok = True
        print("\n======================================================================", flush=True)
        print("REAL QEMU/OVMF SINGLE-DISK DUAL-BOOT E2E TEST PASSED! [100% OK]", flush=True)
        print("======================================================================", flush=True)
    finally:
        if ok and not os.environ.get("ZQ_KEEP_WORKDIR"):
            shutil.rmtree(work_dir, ignore_errors=True)
        else:
            print(f"[DUALBOOT-QEMU] Work directory preserved: {work_dir}", flush=True)


if __name__ == "__main__":
    main()
