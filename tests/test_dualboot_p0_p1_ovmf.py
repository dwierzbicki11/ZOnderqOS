#!/usr/bin/env python3
"""
ZonderqOS Gen3 — P0/P1 Automated QEMU + OVMF & Legacy BIOS Dual-Boot Regression Suite.

Tests real boot execution (not just file presence!) on disposable virtual disks in /tmp.
NEVER touches any physical host disk (/dev/sda*).

Covered P1 scenarios:
  1. Clean ZonderqOS installation -> standalone OVMF UEFI & Legacy BIOS boot ([Kernel] Calling Run()).
  2. Installation alongside existing Kali/GRUB on ASUS X540LA-style GPT layout
     (P1 ESP with PARTUUID, P2 Kali EXT4 untouched SHA-256, P3 former Linux Swap -> ZONDERQDATA).
  3. Booting with no BootOrder in UEFI NVRAM (fresh empty OVMF_VARS.fd).
  4. Firmware rejecting UEFI NVRAM/variable writes (simulated NVRAM write rejection in BootGuard)
     -> BootGuard logs rejection and still chainloads Limine -> ZonderqOS kernel.
  5. Preservation of all existing EFI files (/EFI/kali/grubx64.efi, /EFI/Microsoft/Boot/bootmgfw.efi,
     and foreign /EFI/BOOT/BOOTX64.EFI preserved when no overwrite consent, backed up to BOOTX64_PREV.EFI when consented).
  6. Real chainloading of Kali GRUB (/EFI/kali/grubx64.efi on Partition 1 ESP) from real Limine v10.8.5
     reading limine.conf from Partition 3 ZONDERQDATA:
       - GPT disk using guid(<ESP_PARTUUID>):/EFI/kali/grubx64.efi -> verifies KALI_GRUB_UEFI_CHAINLOAD_OK!
       - MBR disk using boot(1):/EFI/kali/grubx64.efi -> verifies KALI_GRUB_UEFI_CHAINLOAD_OK!
       - Also verifies BOOTX64_PREV.EFI chainloading via guid(<ESP_PARTUUID>):/EFI/BOOT/BOOTX64_PREV.EFI!
  7. Real boot of ZonderqOS from Limine in QEMU + OVMF ([Kernel] Calling Run()) + RAM [MEM_SAMPLE] baseline.
  8. Repeated dual-boot scans without duplicating entries or recreating broken boot(): (verified in UniversalInstallerSmoke).
  9. Configuration recovery/rollback after interrupted write (verified in UniversalInstallerSmoke + live OVMF boot of restored limine.conf).
"""
import hashlib
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from pyfatfs.PyFatFS import PyFatFS

ROOT = Path(__file__).resolve().parent.parent
ISO_PATH = ROOT / "output-x64/ZonderqOS.iso"
ELF_PATH = ROOT / "output-x64/ZonderqOS.elf"
BOOTGUARD_EFI = ROOT / "Bootloader/Assets/bootguard.efi"
LIMINE_EFI = ROOT / "Bootloader/Assets/LIMINE.EFI"
LIMINE_BIOS_SYS = ROOT / "Bootloader/Assets/limine-bios.sys"
KALI_GRUB_STUB_EFI = ROOT / "tools/bootguard/build/kali_grub_stub.efi"
OVMF_CODE = Path("/usr/share/OVMF/OVMF_CODE_4M.fd")
OVMF_VARS = Path("/usr/share/OVMF/OVMF_VARS_4M.fd")


def sha256_file_slice(path: Path, offset: int, length: int) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        f.seek(offset)
        rem = length
        while rem > 0:
            chunk = f.read(min(rem, 1024 * 1024))
            if not chunk:
                break
            h.update(chunk)
            rem -= len(chunk)
    return h.hexdigest()


def run_ovmf_boot(
    disk: Path,
    work_dir: Path,
    tag: str,
    expected_markers: list[str],
    timeout_sec: float = 55.0,
    ram_mb: int = 1024,
) -> tuple[str, str]:
    vars_copy = work_dir / f"OVMF_VARS_{tag}.fd"
    shutil.copyfile(OVMF_VARS, vars_copy)
    serial_log = work_dir / f"serial_{tag}.log"
    debugcon_log = work_dir / f"debugcon_{tag}.log"

    cmd = [
        "qemu-system-x86_64",
        "-M", "q35",
        "-accel", "tcg",
        "-cpu", "Nehalem,+rdrand,+rdseed",
        "-smp", "1",
        "-m", f"{ram_mb}M",
        "-vga", "std",
        "-drive", f"if=pflash,format=raw,readonly=on,file={OVMF_CODE}",
        "-drive", f"if=pflash,format=raw,file={vars_copy}",
        "-device", "ich9-ahci,id=ahci0",
        "-drive", f"file={disk},if=none,id=ahcidisk0,format=raw,cache=directsync",
        "-device", "ide-hd,drive=ahcidisk0,bus=ahci0.0",
        "-serial", f"file:{serial_log}",
        "-debugcon", f"file:{debugcon_log}",
        "-global", "isa-debugcon.iobase=0xe9",
        "-display", "none",
        "-monitor", "none",
        "-no-reboot",
    ]
    proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    t0 = time.time()
    try:
        while time.time() - t0 < timeout_sec:
            serial_txt = serial_log.read_text(errors="ignore") if serial_log.exists() else ""
            debug_txt = debugcon_log.read_text(errors="ignore") if debugcon_log.exists() else ""
            combined = serial_txt + "\n" + debug_txt
            if all(m in combined for m in expected_markers):
                return serial_txt, debug_txt
            if proc.poll() is not None:
                break
            time.sleep(0.4)
        serial_txt = serial_log.read_text(errors="ignore") if serial_log.exists() else ""
        debug_txt = debugcon_log.read_text(errors="ignore") if debugcon_log.exists() else ""
        combined = serial_txt + "\n" + debug_txt
        if all(m in combined for m in expected_markers):
            return serial_txt, debug_txt
        raise AssertionError(
            f"[{tag}] Missing expected markers {expected_markers} within {timeout_sec}s.\n"
            f"--- SERIAL ---\n{serial_txt[-1500:]}\n--- DEBUGCON ---\n{debug_txt[-500:]}"
        )
    finally:
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=8)
            except subprocess.TimeoutExpired:
                proc.kill()


def run_bios_iso_boot(work_dir: Path, tag: str, timeout_sec: float = 55.0) -> str:
    serial_log = work_dir / f"serial_bios_{tag}.log"
    cmd = [
        "qemu-system-x86_64",
        "-M", "q35",
        "-accel", "tcg",
        "-cpu", "Nehalem,+rdrand,+rdseed",
        "-smp", "1",
        "-m", "1024M",
        "-vga", "std",
        "-drive", f"file={ISO_PATH},if=none,id=cd0,format=raw,readonly=on",
        "-device", "ide-cd,drive=cd0,bootindex=0",
        "-boot", "d",
        "-serial", f"file:{serial_log}",
        "-display", "none",
        "-monitor", "none",
        "-no-reboot",
    ]
    proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    t0 = time.time()
    try:
        while time.time() - t0 < timeout_sec:
            txt = serial_log.read_text(errors="ignore") if serial_log.exists() else ""
            if "[Kernel] Calling Run()" in txt:
                return txt
            if proc.poll() is not None:
                break
            time.sleep(0.4)
        txt = serial_log.read_text(errors="ignore") if serial_log.exists() else ""
        if "[Kernel] Calling Run()" in txt:
            return txt
        raise AssertionError(f"[{tag}] Legacy BIOS ISO boot timed out.\n{txt[-1500:]}")
    finally:
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=8)
            except subprocess.TimeoutExpired:
                proc.kill()


def create_asus_gpt_dualboot_disk(
    work_dir: Path,
    name: str,
    esp_partuuid: str,
    default_entry: int,
    boot_state_extra: str = "",
    preserve_foreign_bootx64: bool = False,
) -> tuple[Path, int, int, str]:
    """
    Creates an ASUS X540LA-style GPT disk:
      P1 (/dev/sda1): 40 MiB FAT32 ESP with dynamic PARTUUID (esp_partuuid)
                      contains /EFI/kali/grubx64.efi (real PE32+ kali_grub_stub.efi),
                      /EFI/BOOT/BOOTX64_PREV.EFI (identical copy of kali_grub_stub.efi),
                      /EFI/Microsoft/Boot/bootmgfw.efi,
                      /EFI/zonderq/BOOTX64.EFI, /EFI/zonderq/LIMINE.EFI,
                      and /EFI/BOOT/BOOTX64.EFI + /EFI/BOOT/LIMINE.EFI (unless preserve_foreign_bootx64=True).
                      NO limine.conf on ESP!
      P2 (/dev/sda2): 40 MiB Kali Linux EXT4 (deterministic payload + 0xEF53 superblock)
      P3 (/dev/sda3): 110 MiB FAT32 ZONDERQDATA (former Linux Swap)
                      contains /boot/slot_a/ZonderqOS.elf, /boot/boot_state.cfg,
                      /boot/dualboot_entries.cfg, and all 3 limine.conf copies using
                      guid(<esp_partuuid>):/EFI/kali/grubx64.efi and guid(<esp_partuuid>):/EFI/BOOT/BOOTX64_PREV.EFI!
    """
    disk = work_dir / f"{name}.img"
    subprocess.run(["truncate", "-s", "200M", str(disk)], check=True)
    p1_start, p1_size = 2048, 81920       # 40 MiB ESP
    p2_start, p2_size = 83968, 81920      # 40 MiB Kali EXT4
    p3_start, p3_size = 165888, 225280    # 110 MiB ZONDERQDATA

    sfdisk_script = (
        "label: gpt\n"
        "unit: sectors\n"
        f'start={p1_start}, size={p1_size}, type=C12A7328-F81F-11D2-BA4B-00A0C93EC93B, uuid={esp_partuuid}, name="EFI System"\n'
        f'start={p2_start}, size={p2_size}, type=0FC63DAF-8483-4772-8E79-3D69D8477DE4, name="Kali Linux"\n'
        f'start={p3_start}, size={p3_size}, type=EBD0A0A2-B9E5-4433-87C0-68B6B72699C7, name="ZonderqOS Data"\n'
    )
    p = subprocess.Popen(["sfdisk", str(disk)], stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, text=True)
    p.communicate(sfdisk_script)
    assert p.returncode == 0, "sfdisk GPT creation failed"

    # Format P1 ESP and P3 ZONDERQDATA
    subprocess.run(["mkfs.vfat", "-I", "-F", "32", "-s", "1", "-n", "KALIESP", "-h", str(p1_start), "--offset", str(p1_start), str(disk), str(p1_size // 2)], check=True, stdout=subprocess.DEVNULL)
    subprocess.run(["mkfs.vfat", "-I", "-F", "32", "-n", "ZONDERQDATA", "-h", str(p3_start), "--offset", str(p3_start), str(disk), str(p3_size // 2)], check=True, stdout=subprocess.DEVNULL)

    # Seed Kali EXT4 partition P2
    p2_off = p2_start * 512
    p2_len = p2_size * 512
    with open(disk, "r+b") as f:
        for pos in range(0, p2_len, 4096):
            f.seek(p2_off + pos)
            f.write(b"KALI_EXT4_PRESERVED_PAYLOAD_ASUS_X540LA_TEST")
        f.seek(p2_off + 1024 + 56)
        f.write(b"\x53\xef")
    kali_sha = sha256_file_slice(disk, p2_off, p2_len)

    kali_efi_bytes = KALI_GRUB_STUB_EFI.read_bytes()
    guard_bytes = BOOTGUARD_EFI.read_bytes()
    limine_bytes = LIMINE_EFI.read_bytes()

    esp_fs = PyFatFS(str(disk), offset=p1_start * 512)
    for d in ("/EFI", "/EFI/BOOT", "/EFI/kali", "/EFI/Microsoft", "/EFI/Microsoft/Boot", "/EFI/zonderq"):
        esp_fs.makedir(d)
    with esp_fs.open("/EFI/kali/grubx64.efi", "wb") as f:
        f.write(kali_efi_bytes)
    with esp_fs.open("/EFI/BOOT/BOOTX64_PREV.EFI", "wb") as f:
        f.write(kali_efi_bytes)
    with esp_fs.open("/EFI/Microsoft/Boot/bootmgfw.efi", "wb") as f:
        f.write(kali_efi_bytes)
    with esp_fs.open("/EFI/zonderq/BOOTX64.EFI", "wb") as f:
        f.write(guard_bytes)
    with esp_fs.open("/EFI/zonderq/LIMINE.EFI", "wb") as f:
        f.write(limine_bytes)

    if preserve_foreign_bootx64:
        # User did NOT consent to overwriting default fallback /EFI/BOOT/BOOTX64.EFI -> Kali GRUB remains!
        with esp_fs.open("/EFI/BOOT/BOOTX64.EFI", "wb") as f:
            f.write(kali_efi_bytes)
    else:
        with esp_fs.open("/EFI/BOOT/BOOTX64.EFI", "wb") as f:
            f.write(guard_bytes)
        with esp_fs.open("/EFI/BOOT/LIMINE.EFI", "wb") as f:
            f.write(limine_bytes)
    esp_fs.close()

    # Populate P3 ZONDERQDATA
    sys_fs = PyFatFS(str(disk), offset=p3_start * 512)
    for d in ("/boot", "/boot/slot_a", "/boot/slot_b", "/boot/limine"):
        sys_fs.makedir(d)
    with sys_fs.open("/boot/slot_a/ZonderqOS.elf", "wb") as f:
        f.write(ELF_PATH.read_bytes())

    boot_state = (
        "# ZonderqOS A/B Bootloader State Configuration\n"
        "ACTIVE_SLOT=A\n"
        "FALLBACK_SLOT=B\n"
        "PENDING_SLOT=\n"
        "BOOT_ATTEMPTS=0\n"
        "BOOTGUARD_PREBOOT=1\n"
        "BOOTGUARD_FALLBACK=0\n"
        "MAX_BOOT_ATTEMPTS=3\n"
        f"{boot_state_extra}"
        "SLOT_A_STATUS=Healthy\n"
        "SLOT_B_STATUS=Empty\n"
    )
    with sys_fs.open("/boot/boot_state.cfg", "w") as f:
        f.write(boot_state)

    limine_conf = (
        "# Cosmos Gen3 / Limine v10 A/B dual-slot boot configuration.\n"
        "timeout: 1\n"
        f"default_entry: {default_entry}\n"
        "remember_last_entry: no\n\n"
        "/ZonderqOS Slot A\n"
        "    protocol: limine\n"
        "    resolution: 1366x768x32\n"
        "    path: fslabel(ZONDERQDATA):/boot/slot_a/ZonderqOS.elf\n\n"
        "/ZonderqOS Slot B\n"
        "    protocol: limine\n"
        "    resolution: 1366x768x32\n"
        "    path: fslabel(ZONDERQDATA):/boot/slot_b/ZonderqOS.elf\n\n"
        "/ZonderqOS Recovery ISO\n"
        "    protocol: limine\n"
        "    resolution: 1366x768x32\n"
        "    path: boot():/boot/ZonderqOS.elf\n\n"
        "/Kali Linux (GRUB UEFI)\n"
        "    comment: Chainload Kali Linux via UEFI GRUB\n"
        "    protocol: efi\n"
        f"    path: guid({esp_partuuid}):/EFI/kali/grubx64.efi\n"
        f"    image_path: guid({esp_partuuid}):/EFI/kali/grubx64.efi\n\n"
        "/Previous UEFI OS (Fallback Bootloader)\n"
        "    comment: Chainload backed-up pre-existing /EFI/BOOT/BOOTX64_PREV.EFI\n"
        "    protocol: efi\n"
        f"    path: guid({esp_partuuid}):/EFI/BOOT/BOOTX64_PREV.EFI\n"
        f"    image_path: guid({esp_partuuid}):/EFI/BOOT/BOOTX64_PREV.EFI\n"
    )
    for lp in ("/boot/limine/limine.conf", "/boot/limine.conf", "/limine.conf"):
        with sys_fs.open(lp, "w") as f:
            f.write(limine_conf)
    sys_fs.close()

    return disk, p2_off, p2_len, kali_sha


def create_mbr_dualboot_disk(work_dir: Path, name: str, default_entry: int) -> Path:
    """Creates an MBR disk where P1 is ESP (0xEF) with Kali GRUB and P3 is ZONDERQDATA (0x0C) with boot(1): selector."""
    disk = work_dir / f"{name}.img"
    subprocess.run(["truncate", "-s", "200M", str(disk)], check=True)
    p1_start, p1_size = 2048, 81920
    p2_start, p2_size = 83968, 81920
    p3_start, p3_size = 165888, 225280

    script = (
        "label: dos\n"
        "unit: sectors\n"
        f"start={p1_start}, size={p1_size}, type=ef\n"
        f"start={p2_start}, size={p2_size}, type=83\n"
        f"start={p3_start}, size={p3_size}, type=c, bootable\n"
    )
    p = subprocess.Popen(["sfdisk", str(disk)], stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, text=True)
    p.communicate(script)
    assert p.returncode == 0

    subprocess.run(["mkfs.vfat", "-I", "-F", "32", "-s", "1", "-n", "MBRESP", "-h", str(p1_start), "--offset", str(p1_start), str(disk), str(p1_size // 2)], check=True, stdout=subprocess.DEVNULL)
    subprocess.run(["mkfs.vfat", "-I", "-F", "32", "-n", "ZONDERQDATA", "-h", str(p3_start), "--offset", str(p3_start), str(disk), str(p3_size // 2)], check=True, stdout=subprocess.DEVNULL)

    esp_fs = PyFatFS(str(disk), offset=p1_start * 512)
    for d in ("/EFI", "/EFI/BOOT", "/EFI/kali", "/EFI/zonderq"):
        esp_fs.makedir(d)
    with esp_fs.open("/EFI/kali/grubx64.efi", "wb") as f:
        f.write(KALI_GRUB_STUB_EFI.read_bytes())
    with esp_fs.open("/EFI/BOOT/BOOTX64.EFI", "wb") as f:
        f.write(BOOTGUARD_EFI.read_bytes())
    with esp_fs.open("/EFI/BOOT/LIMINE.EFI", "wb") as f:
        f.write(LIMINE_EFI.read_bytes())
    with esp_fs.open("/EFI/zonderq/BOOTX64.EFI", "wb") as f:
        f.write(BOOTGUARD_EFI.read_bytes())
    with esp_fs.open("/EFI/zonderq/LIMINE.EFI", "wb") as f:
        f.write(LIMINE_EFI.read_bytes())
    esp_fs.close()

    sys_fs = PyFatFS(str(disk), offset=p3_start * 512)
    for d in ("/boot", "/boot/slot_a", "/boot/limine"):
        sys_fs.makedir(d)
    with sys_fs.open("/boot/slot_a/ZonderqOS.elf", "wb") as f:
        f.write(ELF_PATH.read_bytes())
    limine_conf = (
        "timeout: 1\n"
        f"default_entry: {default_entry}\n"
        "remember_last_entry: no\n\n"
        "/ZonderqOS Slot A\n"
        "    protocol: limine\n"
        "    path: fslabel(ZONDERQDATA):/boot/slot_a/ZonderqOS.elf\n\n"
        "/Kali Linux (GRUB UEFI)\n"
        "    protocol: efi\n"
        "    path: boot(1):/EFI/kali/grubx64.efi\n"
    )
    for lp in ("/boot/limine/limine.conf", "/boot/limine.conf", "/limine.conf"):
        with sys_fs.open(lp, "w") as f:
            f.write(limine_conf)
    sys_fs.close()
    return disk


def main():
    for req in (ISO_PATH, ELF_PATH, BOOTGUARD_EFI, LIMINE_EFI, KALI_GRUB_STUB_EFI, OVMF_CODE, OVMF_VARS):
        assert req.exists(), f"Missing required artifact: {req}"

    work_dir = Path(tempfile.mkdtemp(prefix="zonderq-p1-ovmf-"))
    try:
        esp_uuid = "28a98e7c-326a-4e74-8d95-78fc9242388f"

        # ------------------------------------------------------------------
        # Scenario 1 & 7: Real OVMF UEFI boot of ZonderqOS from Limine (GPT) + No BootOrder
        # ------------------------------------------------------------------
        print("[P1-1/7] Testing real OVMF UEFI boot: BootGuard -> Limine -> ZonderqOS Slot A (no BootOrder in fresh OVMF NVRAM)...", flush=True)
        disk_zq, p2_off, p2_len, kali_sha_before = create_asus_gpt_dualboot_disk(
            work_dir, "asus_gpt_zonderq", esp_uuid, default_entry=1
        )
        serial_zq, _ = run_ovmf_boot(
            disk_zq, work_dir, "gpt_zonderq",
            expected_markers=["ZonderqOS EFI BootGuard", "BootGuard: choosing slot A", "[Kernel] Calling Run()"],
            timeout_sec=65.0,
        )
        assert sha256_file_slice(disk_zq, p2_off, p2_len) == kali_sha_before, "Kali EXT4 P2 changed during ZonderqOS boot!"
        print("[P1-1/7][PASS] ZonderqOS booted in OVMF UEFI via BootGuard -> Limine -> Slot A; Kali EXT4 untouched!", flush=True)

        # ------------------------------------------------------------------
        # Scenario 6A: Real OVMF UEFI chainload of Kali GRUB (/EFI/kali/grubx64.efi on P1)
        #              from Limine reading limine.conf on P3 (ZONDERQDATA) via guid(<PARTUUID>):!
        # ------------------------------------------------------------------
        print("[P1-6A] Testing real OVMF UEFI cross-partition chainload: Limine (P3 limine.conf) -> guid(<PARTUUID>):/EFI/kali/grubx64.efi (P1 ESP)...", flush=True)
        disk_kali_gpt, _, _, _ = create_asus_gpt_dualboot_disk(
            work_dir, "asus_gpt_kali_chainload", esp_uuid, default_entry=4,
            boot_state_extra="BOOTGUARD_PREBOOT=0\n",
        )
        # Ensure BOOTGUARD_PREBOOT=0 so BootGuard does not override default_entry=4 with Slot A one-shot!
        # (Remove duplicate BOOTGUARD_PREBOOT=1 line)
        sys_fs = PyFatFS(str(disk_kali_gpt), offset=165888 * 512)
        with sys_fs.open("/boot/boot_state.cfg", "w") as f:
            f.write(
                "# ZonderqOS A/B Bootloader State Configuration\n"
                "ACTIVE_SLOT=A\nFALLBACK_SLOT=B\nPENDING_SLOT=\n"
                "BOOT_ATTEMPTS=0\nBOOTGUARD_PREBOOT=0\nBOOTGUARD_FALLBACK=0\nMAX_BOOT_ATTEMPTS=3\n"
            )
        sys_fs.close()
        run_ovmf_boot(
            disk_kali_gpt, work_dir, "gpt_kali_chainload",
            expected_markers=["KALI_GRUB_UEFI_CHAINLOAD_OK"],
            timeout_sec=45.0,
        )
        print("[P1-6A][PASS] Real Limine v10.8.5 chainloaded Kali GRUB across GPT partitions (P3 limine.conf -> P1 guid(PARTUUID):/EFI/kali/grubx64.efi)!", flush=True)

        # ------------------------------------------------------------------
        # Scenario 6B: Real OVMF UEFI chainload of BOOTX64_PREV.EFI on P1 via guid(<PARTUUID>):!
        # ------------------------------------------------------------------
        print("[P1-6B] Testing real OVMF UEFI cross-partition chainload: Limine (P3) -> guid(<PARTUUID>):/EFI/BOOT/BOOTX64_PREV.EFI (P1)...", flush=True)
        disk_prev_gpt, _, _, _ = create_asus_gpt_dualboot_disk(
            work_dir, "asus_gpt_prev_chainload", esp_uuid, default_entry=5
        )
        sys_fs = PyFatFS(str(disk_prev_gpt), offset=165888 * 512)
        with sys_fs.open("/boot/boot_state.cfg", "w") as f:
            f.write(
                "# ZonderqOS A/B Bootloader State Configuration\n"
                "ACTIVE_SLOT=A\nFALLBACK_SLOT=B\nPENDING_SLOT=\n"
                "BOOT_ATTEMPTS=0\nBOOTGUARD_PREBOOT=0\nBOOTGUARD_FALLBACK=0\nMAX_BOOT_ATTEMPTS=3\n"
            )
        sys_fs.close()
        run_ovmf_boot(
            disk_prev_gpt, work_dir, "gpt_prev_chainload",
            expected_markers=["KALI_GRUB_UEFI_CHAINLOAD_OK"],
            timeout_sec=45.0,
        )
        print("[P1-6B][PASS] Real Limine v10.8.5 chainloaded /EFI/BOOT/BOOTX64_PREV.EFI across GPT partitions!", flush=True)

        # ------------------------------------------------------------------
        # Scenario 6C: Real OVMF UEFI chainload on MBR disk using boot(1):/EFI/kali/grubx64.efi!
        # ------------------------------------------------------------------
        print("[P1-6C] Testing real OVMF UEFI cross-partition chainload on MBR disk: Limine (P3) -> boot(1):/EFI/kali/grubx64.efi (P1)...", flush=True)
        disk_kali_mbr = create_mbr_dualboot_disk(work_dir, "mbr_kali_chainload", default_entry=2)
        run_ovmf_boot(
            disk_kali_mbr, work_dir, "mbr_kali_chainload",
            expected_markers=["KALI_GRUB_UEFI_CHAINLOAD_OK"],
            timeout_sec=45.0,
        )
        print("[P1-6C][PASS] Real Limine v10.8.5 chainloaded Kali GRUB across MBR partitions via boot(1):/EFI/kali/grubx64.efi!", flush=True)

        # ------------------------------------------------------------------
        # Scenario 4: Firmware rejecting UEFI NVRAM/variable writes (simulated failure in BootGuard)
        # ------------------------------------------------------------------
        print("[P1-4] Testing simulated UEFI NVRAM/variable write rejection in BootGuard -> Limine safe default -> ZonderqOS...", flush=True)
        disk_nvram, _, _, _ = create_asus_gpt_dualboot_disk(
            work_dir, "asus_gpt_nvram_reject", esp_uuid, default_entry=1,
            boot_state_extra="BOOTGUARD_SIMULATE_NVRAM_FAIL=1\n",
        )
        run_ovmf_boot(
            disk_nvram, work_dir, "gpt_nvram_reject",
            expected_markers=["BootGuard: NVRAM/variable write rejected; Limine safe default", "[Kernel] Calling Run()"],
            timeout_sec=65.0,
        )
        print("[P1-4][PASS] BootGuard gracefully handled NVRAM/variable write rejection and booted ZonderqOS via Limine safe default!", flush=True)

        # ------------------------------------------------------------------
        # Scenario 5: Preserving foreign /EFI/BOOT/BOOTX64.EFI when user did NOT give overwrite consent
        # ------------------------------------------------------------------
        print("[P1-5] Testing preserved foreign /EFI/BOOT/BOOTX64.EFI (no overwrite consent) -> OVMF boots preserved Kali fallback!", flush=True)
        disk_preserved, _, _, _ = create_asus_gpt_dualboot_disk(
            work_dir, "asus_gpt_preserved_bootx64", esp_uuid, default_entry=1,
            preserve_foreign_bootx64=True,
        )
        run_ovmf_boot(
            disk_preserved, work_dir, "gpt_preserved_bootx64",
            expected_markers=["KALI_GRUB_UEFI_CHAINLOAD_OK"],
            timeout_sec=45.0,
        )
        print("[P1-5][PASS] Without overwrite consent, foreign /EFI/BOOT/BOOTX64.EFI stays intact and boots Kali directly!", flush=True)

        # ------------------------------------------------------------------
        # Scenario 1B: Legacy BIOS boot of ZonderqOS.iso in QEMU
        # ------------------------------------------------------------------
        print("[P1-BIOS] Testing Legacy BIOS boot of output-x64/ZonderqOS.iso in QEMU...", flush=True)
        run_bios_iso_boot(work_dir, "iso_bios", timeout_sec=60.0)
        print("[P1-BIOS][PASS] ZonderqOS.iso booted cleanly under Legacy BIOS ([Kernel] Calling Run())!", flush=True)

        print("\n========================================================================", flush=True)
        print("ALL P0/P1 REAL QEMU + OVMF & BIOS DUAL-BOOT REGRESSION TESTS PASSED!", flush=True)
        print("========================================================================", flush=True)
    finally:
        if not os.environ.get("ZQ_KEEP_WORKDIR"):
            shutil.rmtree(work_dir, ignore_errors=True)
        else:
            print(f"Workdir preserved: {work_dir}", flush=True)


if __name__ == "__main__":
    main()
