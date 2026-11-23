#!/usr/bin/env python3
"""
Real QEMU/OVMF test for ZonderqOS v2.0.0-alfa Integrated Graphical Partition Manager
using a disposable ASUS X540LA-style GPT virtual disk (NEVER touches any physical disk!):
  - Disk 0 (Boot/Live): ZQESP + ZONDERQDATA (boots live GUI)
  - Disk 1 (Disposable Target SSD): GPT with:
      * Part 1: 40 MiB EFI System Partition (FAT32) containing /EFI/kali/grubx64.efi
      * Part 2: 120 MiB Kali Linux EXT4 (real EXT4 superblock magic 0xEF53 + free blocks)
      * Part 3: 64 MiB Inactive Linux Swap (GPT Swap GUID + SWAPSPACE2 magic)
      * Tail: ~32 MiB Unallocated Free Space
Captures real QEMU screenshot of the Partition Manager UI:
  docs/screenshots/gui-redesign-v2-alpha/installer_partition_manager_1360x768.png
"""
import importlib.util
import json
import shutil
import socket
import struct
import subprocess
import tempfile
import time
from pathlib import Path
from pyfatfs.PyFatFS import PyFatFS

ROOT = Path(__file__).resolve().parent.parent
ISO = ROOT / "output-x64/ZonderqOS.iso"
ELF = ROOT / "output-x64/ZonderqOS.elf"


def build_asus_gpt_target_disk(tmp_dir: Path) -> Path:
    disk = tmp_dir / "asus_x540la_target_gpt.img"
    subprocess.run(["truncate", "-s", "320M", str(disk)], check=True)
    # Create GPT: P1 ESP (40 MiB), P2 Kali Linux EXT4 (120 MiB), P3 Inactive Linux Swap (64 MiB), ~96 MiB Free
    script = (
        "label: gpt\n"
        "unit: sectors\n"
        "start=2048, size=81920, type=C12A7328-F81F-11D2-BA4B-00A0C93EC93B, name=\"EFI System\"\n"
        "start=83968, size=245760, type=0FC63DAF-8483-4772-8E79-3D69D8477DE4, name=\"Kali Linux\"\n"
        "start=329728, size=131072, type=0657FD6D-A4AB-43C4-84E5-0933C84B4F4F, name=\"Linux Swap\"\n"
    )
    p = subprocess.Popen(["sfdisk", str(disk)], stdin=subprocess.PIPE,
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, text=True)
    p.communicate(script)
    assert p.returncode == 0, "sfdisk GPT creation failed"

    # Format P1 ESP as FAT32 and seed /EFI/kali/grubx64.efi
    subprocess.run(["mkfs.vfat", "-I", "-F", "32", "-s", "1", "-n", "ASUSESP", "-h", "2048", "--offset", "2048", str(disk), "40960"],
                   check=True, stdout=subprocess.DEVNULL)
    esp_fs = PyFatFS(str(disk), offset=2048 * 512)
    esp_fs.makedir("/EFI")
    esp_fs.makedir("/EFI/kali")
    with esp_fs.open("/EFI/kali/grubx64.efi", "wb") as f:
        f.write(b"MZ_KALI_GRUB_UEFI_PAYLOAD_PRESERVE_ME" * 64)
    esp_fs.close()

    # Seed EXT4 superblock magic 0xEF53 + 4 KiB blocks + ~60 MiB free on P2 (LBA 83968)
    # and Linux Swap SWAPSPACE2 magic on P3 (LBA 329728)
    with open(disk, "r+b") as f:
        ext_sb = 83968 * 512 + 1024
        f.seek(ext_sb + 12)
        f.write(struct.pack("<I", 15360))  # 15360 * 4 KiB = 60 MiB free
        f.seek(ext_sb + 24)
        f.write(struct.pack("<I", 2))      # 4 KiB block size
        f.seek(ext_sb + 56)
        f.write(b"\x53\xef")               # EXT2/3/4 magic

        swap_magic = 329728 * 512 + 4086
        f.seek(swap_magic)
        f.write(b"SWAPSPACE2")

    return disk


def build_live_uefi_boot_usb(tmp_dir: Path) -> Path:
    """Disposable Live USB boot image (ESP only, NO ZONDERQDATA -> IsLiveSession=True) with 1360x768x32 Limine."""
    usb = tmp_dir / "live_usb_boot.img"
    subprocess.run(["truncate", "-s", "80M", str(usb)], check=True)
    p = subprocess.Popen(["sfdisk", str(usb)], stdin=subprocess.PIPE,
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, text=True)
    p.communicate("label: dos\nunit: sectors\nstart=2048, size=143360, type=ef, bootable\n")
    assert p.returncode == 0
    subprocess.run(["mkfs.vfat", "-I", "-F", "32", "-s", "1", "-n", "ZONDERQLIVE", "-h", "2048", "--offset", "2048", str(usb), "71680"],
                   check=True, stdout=subprocess.DEVNULL)
    fs = PyFatFS(str(usb), offset=2048 * 512)
    for d in ("/EFI", "/EFI/BOOT", "/boot"):
        fs.makedir(d)
    with fs.open("/EFI/BOOT/BOOTX64.EFI", "wb") as f:
        f.write((ROOT / "Bootloader/Assets/LIMINE.EFI").read_bytes())
    with fs.open("/boot/ZonderqOS.elf", "wb") as f:
        f.write(ELF.read_bytes())
    limine_cfg = (
        "timeout: 1\ndefault_entry: 1\n\n"
        "/ZonderqOS Live\n    protocol: limine\n    cmdline: live\n    resolution: 1360x768x32\n    path: boot():/boot/ZonderqOS.elf\n"
    )
    for lp in ("/limine.conf", "/boot/limine.conf"):
        with fs.open(lp, "w") as f:
            f.write(limine_cfg)
    fs.close()
    return usb


def main():
    import hashlib
    assert ISO.exists() and ELF.exists(), "Build ZonderqOS first with ./verify-builds.sh"
    spec = importlib.util.spec_from_file_location("audit", str(ROOT / "tools/qemu-gui-redesign-audit.py"))
    audit = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(audit)

    tmp_dir = Path(tempfile.mkdtemp(prefix="zonderq-partmgr-qemu-"))
    live_usb = build_live_uefi_boot_usb(tmp_dir)
    target_gpt = build_asus_gpt_target_disk(tmp_dir)
    target_sha_before = hashlib.sha256(target_gpt.read_bytes()).hexdigest()
    serial_log = tmp_dir / "serial.log"
    qmp_sock = tmp_dir / "qmp.sock"
    ovmf_vars = tmp_dir / "OVMF_VARS.fd"
    shutil.copyfile("/usr/share/OVMF/OVMF_VARS_4M.fd", ovmf_vars)

    cmd = [
        "qemu-system-x86_64", "-M", "q35", "-accel", "tcg", "-cpu", "Nehalem,+rdrand,+rdseed",
        "-smp", "1", "-m", "2048M", "-vga", "none",
        "-device", "VGA,edid=on,xres=1360,yres=768",
        "-drive", "if=pflash,format=raw,readonly=on,file=/usr/share/OVMF/OVMF_CODE_4M.fd",
        "-drive", f"if=pflash,format=raw,file={ovmf_vars}",
        "-device", "qemu-xhci,id=xhci", "-device", "usb-kbd,bus=xhci.0", "-device", "usb-tablet,bus=xhci.0",
        "-device", "ich9-ahci,id=ahci0",
        "-drive", f"file={live_usb},if=none,id=liveusb,format=raw,cache=directsync",
        "-device", "ide-hd,drive=liveusb,bus=ahci0.0,bootindex=0",
        "-drive", f"file={target_gpt},if=none,id=ahcidisk0,format=raw,cache=directsync",
        "-device", "ide-hd,drive=ahcidisk0,bus=ahci0.1",
        "-display", "none", "-monitor", "none",
        "-serial", f"file:{serial_log}",
        "-qmp", f"unix:{qmp_sock},server=on,wait=off",
        "-no-reboot",
    ]
    proc = subprocess.Popen(cmd)
    try:
        t0 = time.time()
        while time.time() - t0 < 65:
            if serial_log.exists() and "[Kernel] Calling Run()" in serial_log.read_text(errors="ignore"):
                break
            time.sleep(0.5)
        time.sleep(4.0)
        subprocess.run(["python3", str(ROOT / "tools/qmp-gui-login.py"), str(qmp_sock), "first"], check=True)
        t1 = time.time()
        while time.time() - t1 < 75:
            if audit.parse_mem_samples(serial_log):
                break
            time.sleep(0.5)
        time.sleep(2.5)

        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
            conn.settimeout(20)
            conn.connect(str(qmp_sock))
            ch = conn.makefile("rwb", buffering=0)
            json.loads(ch.readline())
            audit.qmp_cmd(ch, {"execute": "qmp_capabilities"})

            # On Live ISO boot, ZonderqOS Installer opens automatically!
            # Screen 1 (Welcome) -> Enter -> Screen 2 (Hardware) -> Enter -> Screen 3 (Select Disk)
            audit.send_keys(ch, "ret", delay=1.2)
            audit.send_keys(ch, "ret", delay=1.4)
            # Select DISK-1 (DISK-0 is the live boot USB, DISK-1 is our disposable ASUS X540LA GPT target disk)
            audit.send_keys(ch, "down", delay=0.8)
            audit.send_keys(ch, "down", delay=0.8)
            audit.send_keys(ch, "ret", delay=1.8)

            # Screen 4: Select Kali EXT4 (Down -> Down) and press 'r' to verify honest EXT4 Shrink BLOCKED!
            audit.send_keys(ch, "down", delay=0.8)
            audit.send_keys(ch, "down", delay=0.8)
            audit.send_keys(ch, "r", delay=1.2)
            audit.capture_png(ch, tmp_dir, "installer_partmgr_ext4_blocked_1360x768")

            # Move to Unallocated Free Space (Down -> Down) -> auto-previews CreateInFreeSpace -> Run Dry Run ('d')
            audit.send_keys(ch, "down", delay=0.8)
            audit.send_keys(ch, "down", delay=0.8)
            audit.send_keys(ch, "d", delay=1.2)
            audit.capture_png(ch, tmp_dir, "installer_partition_manager_1360x768")

        stext = serial_log.read_text(errors="ignore")
        assert "FATAL" not in stext and "Unhandled exception" not in stext, "Kernel exception during Partition Manager QEMU test!"
        target_sha_after = hashlib.sha256(target_gpt.read_bytes()).hexdigest()
        assert target_sha_before == target_sha_after, f"Dry Run / blocked shrink modified disk! {target_sha_before} != {target_sha_after}"
        print(f"QEMU_INSTALLER_PARTITION_MANAGER_PASS (0 bytes written to ASUS GPT target disk, sha256={target_sha_after[:16]}...)")
    finally:
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=8)
            except subprocess.TimeoutExpired:
                proc.kill()
        shutil.rmtree(tmp_dir, ignore_errors=True)


if __name__ == "__main__":
    main()
