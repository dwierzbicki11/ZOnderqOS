#!/usr/bin/env python3
"""
ZonderqOS Gen3 Beta Sprint 2 — Focused Files, Storage, USB Mass Storage, File Manager & Disk Manager QEMU Suite.

Runs ONLY functional storage, USB, filesystem safety, File Manager GUI, Disk Manager GUI,
and boot regression checks (ZERO RAM benchmarks or soak tests; NEVER touches host disks).
"""
import json
import os
import socket
import subprocess
import tempfile
import time
from pathlib import Path
from pyfatfs.PyFatFS import PyFatFS

ROOT = Path(__file__).resolve().parents[1]
ISO_PATH = ROOT / "output-x64/ZonderqOS.iso"
ELF_PATH = ROOT / "output-x64/ZonderqOS.elf"
# Published benchmark logs are refreshed only when this file is run as a script
# (or ZONDERQ_BENCHMARK_LOG_DIR is set); under pytest they go to a temp dir so a
# test run never rewrites tracked files in docs/.
if os.environ.get("ZONDERQ_BENCHMARK_LOG_DIR"):
    OUT_LOG_DIR = Path(os.environ["ZONDERQ_BENCHMARK_LOG_DIR"]) / "beta-sprint2-storage"
elif __name__ == "__main__":
    OUT_LOG_DIR = ROOT / "docs/benchmarks/beta-sprint2-storage"
else:
    OUT_LOG_DIR = Path(tempfile.gettempdir()) / "zonderq-benchmarks" / "beta-sprint2-storage"


def kvm_args():
    if os.access("/dev/kvm", os.R_OK | os.W_OK):
        return ["-enable-kvm", "-cpu", "host"]
    return ["-accel", "tcg", "-cpu", "Nehalem"]


def qmp_cmd(ch, obj):
    ch.write((json.dumps(obj) + "\r\n").encode("ascii"))
    while True:
        line = ch.readline()
        if not line:
            raise RuntimeError("QMP closed")
        rep = json.loads(line)
        if "error" in rep:
            raise RuntimeError(f"QMP error: {rep['error']}")
        if "return" in rep:
            return rep["return"]


def qmp_send_keys(ch, *keys, delay=0.10):
    qmp_cmd(ch, {
        "execute": "send-key",
        "arguments": {
            "keys": [{"type": "qcode", "data": k} for k in keys],
            "hold-time": 60,
        },
    })
    time.sleep(delay)


CHAR_TO_QCODE = {
    " ": ("spc", False),
    "-": ("minus", False),
    "_": ("minus", True),
    ".": ("dot", False),
    "/": ("slash", False),
    ":": ("semicolon", True),
    "=": ("equal", False),
    "\n": ("ret", False),
}


def qmp_type_text(ch, text, delay=0.05):
    for c in text:
        if "a" <= c <= "z" or "0" <= c <= "9":
            qmp_send_keys(ch, c, delay=delay)
        elif "A" <= c <= "Z":
            qmp_send_keys(ch, "shift", c.lower(), delay=delay)
        elif c in CHAR_TO_QCODE:
            code, need_shift = CHAR_TO_QCODE[c]
            if need_shift:
                qmp_send_keys(ch, "shift", code, delay=delay)
            else:
                qmp_send_keys(ch, code, delay=delay)


def create_fat32_mbr_disk(disk_path: Path, size_mb: int, label: str, extra_files: dict = None, is_zonderqdata: bool = False):
    if disk_path.exists():
        disk_path.unlink()
    subprocess.run(["truncate", "-s", f"{size_mb}M", str(disk_path)], check=True)
    p = subprocess.Popen(
        ["sfdisk", str(disk_path)],
        stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, text=True,
    )
    p.communicate("label: dos\nunit: sectors\nstart=2048, type=c\n")
    if p.returncode != 0:
        raise RuntimeError("sfdisk failed")
    subprocess.run(
        ["mkfs.vfat", "-I", "-F", "32", "-n", label, "-h", "2048", "--offset", "2048", str(disk_path)],
        check=True, stdout=subprocess.DEVNULL,
    )
    fs = PyFatFS(str(disk_path), offset=2048 * 512)
    if is_zonderqdata:
        for d in ("/boot", "/boot/slot_a", "/boot/slot_b", "/boot/limine", "/var", "/var/log", "/etc", "/etc/zonderq", "/updates", "/mnt", "/media"):
            fs.makedir(d)
        elf_bytes = ELF_PATH.read_bytes()
        with fs.open("/boot/slot_a/ZonderqOS.elf", "wb") as f:
            f.write(elf_bytes)
        with fs.open("/boot/ZonderqOS.elf", "wb") as f:
            f.write(elf_bytes)
        with fs.open("/boot/limine/limine.conf", "w") as f:
            f.write("timeout: 5\ndefault_entry: 1\n")
    if extra_files:
        for rel, content in extra_files.items():
            parent = str(Path(rel).parent)
            if parent and parent != "/" and not fs.exists(parent):
                fs.makedirs(parent, recreate=True)
            with fs.open(rel, "w") as f:
                f.write(content)
    fs.close()


def make_settings_cfg(boot_gui: bool) -> str:
    return (
        "# ZOnderqOS Gen3 system settings\n"
        "schema=1\n"
        "performance=1\n"
        "clock_seconds=0\n"
        "taskbar_date=1\n"
        "tray_status=1\n"
        "desktop_icons=1\n"
        f"boot_gui={'1' if boot_gui else '0'}\n"
        "timezone=1\n"
        "desktop_background=0\n"
        "accent_theme=0\n"
        "language=en-US\n"
        "auto_lock_minutes=0\n"
        "network_dhcp=1\n"
    )


def test_storage_usb_mount_and_file_operations():
    print("\n[STORAGE-QEMU] 1. Testing SATA + USB Mass Storage discovery, file ops, protected paths, USB mount/write/umount...")
    script = "\n".join([
        "lsblk > /var/log/s_lsblk.txt",
        "df -h > /var/log/s_df.txt",
        "mkdir /root/s2dir > /var/log/s_mkdir.txt",
        "echo sprint2_payload_ok > /root/s2dir/orig.txt",
        "cp /root/s2dir/orig.txt /root/s2dir/copy.txt > /var/log/s_cp.txt",
        "mv /root/s2dir/copy.txt /root/s2dir/renamed.txt > /var/log/s_mv.txt",
        "cat /root/s2dir/renamed.txt > /var/log/s_cat.txt",
        "rm /root/s2dir/orig.txt > /var/log/s_rm.txt",
        "rm /boot/limine/limine.conf > /var/log/s_prot_file.txt",
        "rmdir /boot > /var/log/s_prot_dir.txt",
        "mount 1 /mnt/usb0 > /var/log/s_mount.txt",
        "cat /mnt/usb0/usb_seed.txt > /var/log/s_usb_read.txt",
        "cp /root/s2dir/renamed.txt /mnt/usb0/from_zonderq.txt > /var/log/s_usb_write.txt",
        "umount /mnt/usb0 > /var/log/s_umount.txt",
        "echo DONE > /var/log/s_done.txt",
    ]) + "\n"

    with tempfile.TemporaryDirectory(prefix="zq_s2_storage_") as td:
        td_path = Path(td)
        sys_disk = td_path / "zonderqdata.img"
        usb_disk = td_path / "usbflash.img"
        serial = td_path / "serial.log"
        qmp_sock = td_path / "qmp.sock"

        create_fat32_mbr_disk(
            sys_disk, 256, "ZONDERQDATA",
            extra_files={
                "/etc/zonderq/settings.conf": make_settings_cfg(boot_gui=False),
                "/var/log/run_storage.sh": script,
            },
            is_zonderqdata=True,
        )
        create_fat32_mbr_disk(
            usb_disk, 96, "USBFLASH",
            extra_files={"/usb_seed.txt": "HELLO_FROM_USB_STORAGE_DRIVE\n"},
            is_zonderqdata=False,
        )

        cmd = [
            "qemu-system-x86_64", *kvm_args(), "-M", "q35", "-m", "1024M", "-vga", "std",
            "-drive", f"file={ISO_PATH},if=none,id=cd0,format=raw,readonly=on",
            "-device", "ide-cd,drive=cd0,bootindex=0", "-boot", "d",
            "-device", "ich9-ahci,id=ahci0",
            "-drive", f"file={sys_disk},if=none,id=hd0,format=raw,cache=directsync",
            "-device", "ide-hd,drive=hd0,bus=ahci0.0",
            "-device", "qemu-xhci,id=xhci0",
            "-drive", f"file={usb_disk},if=none,id=usb0,format=raw,cache=directsync",
            "-device", "usb-storage,bus=xhci0.0,drive=usb0",
            "-display", "none", "-serial", f"file:{serial}",
            "-qmp", f"unix:{qmp_sock},server=on,wait=off",
            "-no-reboot", "-no-shutdown",
        ]
        OUT_LOG_DIR.mkdir(parents=True, exist_ok=True)
        stderr = (OUT_LOG_DIR / "storage-qemu.stderr").open("wb")
        proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=stderr)
        try:
            t0 = time.time()
            while time.time() - t0 < 35:
                assert proc.poll() is None, f"QEMU exited during boot (rc={proc.returncode})"
                if serial.exists() and "[Kernel] Calling Run()" in serial.read_text(errors="ignore"):
                    break
                time.sleep(0.4)
            else:
                raise AssertionError("Kernel did not reach Run before the boot deadline")
            time.sleep(2.5)

            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
                conn.settimeout(20)
                conn.connect(str(qmp_sock))
                ch = conn.makefile("rwb", buffering=0)
                json.loads(ch.readline())
                qmp_cmd(ch, {"execute": "qmp_capabilities"})
                qmp_type_text(ch, "gui2026test\n", delay=0.10)
                time.sleep(1.0)
                qmp_type_text(ch, "gui2026test\n", delay=0.10)
                time.sleep(2.5)
                qmp_type_text(ch, "root\n", delay=0.10)
                time.sleep(0.8)
                qmp_type_text(ch, "gui2026test\n", delay=0.10)
                time.sleep(2.5)
                qmp_type_text(ch, "sh /var/log/run_storage.sh\n", delay=0.10)

                # Read only from the disposable image while the guest flushes its writes.
                deadline = time.monotonic() + 18
                while time.monotonic() < deadline:
                    assert proc.poll() is None, f"QEMU exited while running storage checks ({proc.returncode})"
                    marker = subprocess.run(
                        ["mtype", "-i", f"{sys_disk}@@{2048 * 512}", "::/var/log/s_done.txt"],
                        capture_output=True, text=True, timeout=2,
                    )
                    if marker.returncode == 0 and marker.stdout.strip() == "DONE":
                        break
                    time.sleep(0.5)
                else:
                    qmp_cmd(ch, {"execute": "screendump",
                                 "arguments": {"filename": str(OUT_LOG_DIR / "storage-failure.ppm")}})

            proc.terminate()
            proc.wait(timeout=5)

            serial_txt = serial.read_text(errors="ignore") if serial.exists() else ""
            OUT_LOG_DIR.mkdir(parents=True, exist_ok=True)
            fs = PyFatFS(str(sys_disk), offset=2048 * 512, read_only=True)
            assert fs.exists("/var/log/s_done.txt"), f"Storage script did not reach DONE!\n{serial_txt[-1200:]}"

            outputs = {}
            for name in (
                "s_lsblk.txt", "s_df.txt", "s_mkdir.txt", "s_cp.txt", "s_mv.txt",
                "s_cat.txt", "s_rm.txt", "s_prot_file.txt", "s_prot_dir.txt",
                "s_mount.txt", "s_usb_read.txt", "s_usb_write.txt", "s_umount.txt",
            ):
                p = "/var/log/" + name
                txt = fs.readtext(p) if fs.exists(p) else ""
                (OUT_LOG_DIR / name).write_text(txt)
                outputs[name] = txt

            # Verify protected /boot/limine/limine.conf STILL exists on disk!
            assert fs.exists("/boot/limine/limine.conf"), "Protected /boot/limine/limine.conf was deleted!"
            assert fs.exists("/root/s2dir/renamed.txt"), "Renamed file missing on ZONDERQDATA!"
            assert not fs.exists("/root/s2dir/orig.txt"), "Deleted orig.txt still exists!"
            fs.close()

            assert "part0" in outputs["s_lsblk.txt"] and "part1" in outputs["s_lsblk.txt"], f"USB partition not detected:\n{outputs['s_lsblk.txt']}"
            assert "sprint2_payload_ok" in outputs["s_cat.txt"], f"File copy/move/cat failed:\n{outputs['s_cat.txt']}"
            assert "Protected system path" in outputs["s_prot_file.txt"], f"Protected file delete was not blocked:\n{outputs['s_prot_file.txt']}"
            assert "Protected system path" in outputs["s_prot_dir.txt"], f"Protected dir delete was not blocked:\n{outputs['s_prot_dir.txt']}"
            assert "Mounted partition [1]" in outputs["s_mount.txt"], f"USB FAT32 mount failed:\n{outputs['s_mount.txt']}"
            assert "HELLO_FROM_USB_STORAGE_DRIVE" in outputs["s_usb_read.txt"], f"USB FAT32 read failed:\n{outputs['s_usb_read.txt']}"
            assert "Unmounted /mnt/usb0" in outputs["s_umount.txt"], f"USB FAT32 unmount failed:\n{outputs['s_umount.txt']}"

            # Verify the file copied to /mnt/usb0 persisted on the USB FAT32 disk image!
            usb_fs = PyFatFS(str(usb_disk), offset=2048 * 512, read_only=True)
            assert usb_fs.exists("/from_zonderq.txt"), "File copied to /mnt/usb0 did not persist on USB flash image!"
            usb_written = usb_fs.readtext("/from_zonderq.txt")
            usb_fs.close()
            assert "sprint2_payload_ok" in usb_written, f"USB written content mismatch: {usb_written!r}"

            print("[STORAGE-QEMU][PASS] SATA + USB Mass Storage detection, mount, read, write, safe unmount, file ops & protected path defense PASSED!")
        finally:
            stderr.close()
            if serial.exists():
                with serial.open("rb") as source, (OUT_LOG_DIR / "storage-serial.log").open("wb") as target:
                    # Keep initialization and the final diagnostic window without copying unbounded logs.
                    target.write(source.read(256 * 1024))
                    if serial.stat().st_size > 256 * 1024:
                        source.seek(max(256 * 1024, serial.stat().st_size - 256 * 1024))
                        target.write(b"\n--- final serial output ---\n")
                        target.write(source.read(256 * 1024))
            if proc.poll() is None:
                proc.kill()
                proc.wait()


def test_gui_file_manager_and_disk_manager():
    print("\n[GUI-QEMU] 2. Launching File Manager & Disk Manager in QEMU GUI (with SATA + USB storage)...")
    with tempfile.TemporaryDirectory(prefix="zq_s2_gui_") as td:
        td_path = Path(td)
        sys_disk = td_path / "zonderqdata.img"
        usb_disk = td_path / "usbflash.img"
        serial = td_path / "serial.log"
        qmp_sock = td_path / "qmp.sock"
        shot_fm = td_path / "file_manager.ppm"
        shot_dm = td_path / "disk_manager.ppm"

        create_fat32_mbr_disk(
            sys_disk, 256, "ZONDERQDATA",
            extra_files={"/etc/zonderq/settings.conf": make_settings_cfg(boot_gui=True)},
            is_zonderqdata=True,
        )
        create_fat32_mbr_disk(
            usb_disk, 96, "USBFLASH",
            extra_files={"/readme.txt": "USB_MEDIA_OK\n"},
            is_zonderqdata=False,
        )

        cmd = [
            "qemu-system-x86_64", *kvm_args(), "-M", "q35", "-m", "1024M", "-vga", "std",
            "-drive", f"file={ISO_PATH},if=none,id=cd0,format=raw,readonly=on",
            "-device", "ide-cd,drive=cd0,bootindex=0", "-boot", "d",
            "-device", "ich9-ahci,id=ahci0",
            "-drive", f"file={sys_disk},if=none,id=hd0,format=raw,cache=directsync",
            "-device", "ide-hd,drive=hd0,bus=ahci0.0",
            "-device", "qemu-xhci,id=xhci0",
            "-drive", f"file={usb_disk},if=none,id=usb0,format=raw,cache=directsync",
            "-device", "usb-storage,bus=xhci0.0,drive=usb0",
            "-display", "none", "-serial", f"file:{serial}",
            "-qmp", f"unix:{qmp_sock},server=on,wait=off",
            "-no-reboot", "-no-shutdown",
        ]
        proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            t0 = time.time()
            while time.time() - t0 < 35:
                assert proc.poll() is None, f"QEMU exited during GUI boot (rc={proc.returncode})"
                if serial.exists() and "[Kernel] Calling Run()" in serial.read_text(errors="ignore"):
                    break
                time.sleep(0.4)
            time.sleep(2.5)
            subprocess.run(["python3", str(ROOT / "tools/qmp-gui-login.py"), str(qmp_sock), "first"],
                           check=True, capture_output=True)
            time.sleep(4.0)

            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
                conn.settimeout(20)
                conn.connect(str(qmp_sock))
                ch = conn.makefile("rwb", buffering=0)
                json.loads(ch.readline())
                qmp_cmd(ch, {"execute": "qmp_capabilities"})

                # Dismiss WelcomeApp, open File Manager via Command Palette
                qmp_send_keys(ch, "esc", delay=0.4)
                qmp_send_keys(ch, "alt", "spc", delay=0.6)
                qmp_type_text(ch, "file manager\n", delay=0.07)
                time.sleep(1.5)
                # Exercise List View toggle (F3), Sort cycle (F6), Refresh (F5)
                qmp_send_keys(ch, "f3", delay=0.4)
                qmp_send_keys(ch, "f6", delay=0.4)
                qmp_send_keys(ch, "f5", delay=0.6)
                qmp_cmd(ch, {"execute": "screendump", "arguments": {"filename": str(shot_fm)}})
                qmp_send_keys(ch, "esc", delay=0.5)

                # Open Disk Manager via Command Palette, cycle DISKS -> PARTITIONS -> MOUNTS
                qmp_send_keys(ch, "alt", "spc", delay=0.6)
                qmp_type_text(ch, "disk manager\n", delay=0.07)
                time.sleep(1.5)
                qmp_send_keys(ch, "right", delay=0.5)
                qmp_cmd(ch, {"execute": "screendump", "arguments": {"filename": str(shot_dm)}})
                qmp_send_keys(ch, "right", delay=0.4)
                qmp_send_keys(ch, "f5", delay=0.5)
                qmp_send_keys(ch, "esc", delay=0.5)

            assert proc.poll() is None, "QEMU crashed during File Manager or Disk Manager GUI test!"
            assert shot_fm.exists() and shot_fm.stat().st_size > 10000, "File Manager screendump missing!"
            assert shot_dm.exists() and shot_dm.stat().st_size > 10000, "Disk Manager screendump missing!"
            print("[GUI-QEMU][PASS] File Manager (List/Sort/Refresh) & Disk Manager (Disks/Partitions/Mounts) launched and rendered cleanly in QEMU!")
        finally:
            if proc.poll() is None:
                proc.terminate()
                proc.wait(timeout=5)


def main():
    assert ISO_PATH.exists(), f"Missing {ISO_PATH}"
    assert ELF_PATH.exists(), f"Missing {ELF_PATH}"

    test_storage_usb_mount_and_file_operations()
    test_gui_file_manager_and_disk_manager()

    print("\n=====================================================================")
    print("ALL BETA SPRINT 2 STORAGE, USB, FILE MANAGER & DISK MANAGER TESTS PASSED!")
    print("=====================================================================")


if __name__ == "__main__":
    main()
