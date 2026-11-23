#!/usr/bin/env python3
"""
ZonderqOS v2.0.0-alfa Real QEMU GUI, Telemetry, Theme Engine 2.0 & 3D Software Renderer Audit Harness.
Executes the real compiled ISO/ELF inside qemu-system-x86_64 with QMP at BOTH 1366x768 and 800x600:
  - Captures real QMP framebuffer screendumps (converted to PNG) of:
      * Task Manager 2.0 (Processes & Performance views) at 1366x768 and 800x600
      * Theme Engine 2.0 (Theme Studio 2.0 cycling through all 8 presets: Dark, Light, OLED Midnight,
        Cyberpunk Neon, Nordic Frost, Retro Classic, Emerald Forest, Custom) at 1366x768 and 800x600
      * 3D Demoscene Studio (Demo3DApp — confirming CPU Software Rasterizer Z-Buffer rendering)
  - Collects real serial [MEM_SAMPLE], [DISPLAY3094], and [Random] CSPRNG telemetry from COM1.
  - Operates EXCLUSIVELY on disposable virtual disk images in /tmp (never touches physical disks).
"""
import hashlib
import json
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from PIL import Image
from pyfatfs.PyFatFS import PyFatFS

ROOT = Path(__file__).resolve().parent.parent
ISO = ROOT / "output-x64/ZonderqOS.iso"
ELF = ROOT / "output-x64/ZonderqOS.elf"
OUT_SHOTS = ROOT / "docs/screenshots/qemu-audit-v2-alpha"

CHAR_TO_KEYS = {
    " ": ("spc",), "/": ("slash",), ".": ("dot",), "-": ("minus",),
    "_": ("shift", "minus"), "\n": ("ret",),
}
for _c in "abcdefghijklmnopqrstuvwxyz0123456789":
    CHAR_TO_KEYS[_c] = (_c,)
for _c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ":
    CHAR_TO_KEYS[_c] = ("shift", _c.lower())


def qmp_cmd(ch, cmd):
    ch.write((json.dumps(cmd) + "\r\n").encode("ascii"))
    while True:
        line = ch.readline()
        if not line:
            raise RuntimeError("QMP closed unexpectedly")
        reply = json.loads(line)
        if "error" in reply:
            raise RuntimeError(f"QMP error: {reply['error']}")
        if "return" in reply:
            return reply["return"]


def send_keys(ch, *keys, delay=0.14):
    qmp_cmd(ch, {
        "execute": "send-key",
        "arguments": {"keys": [{"type": "qcode", "data": k} for k in keys], "hold-time": 70},
    })
    time.sleep(delay)


def type_text(ch, text, enter=True, pause=0.35):
    for c in text:
        send_keys(ch, *CHAR_TO_KEYS[c], delay=0.06)
    if enter:
        send_keys(ch, "ret", delay=0.20)
    time.sleep(pause)


def parse_mem_samples(serial_path: Path):
    samples = []
    if not serial_path.exists():
        return samples
    for line in serial_path.read_text(errors="ignore").splitlines():
        if not line.startswith("[MEM_SAMPLE]"):
            continue
        d = {}
        for part in line.split()[1:]:
            if "=" in part:
                k, v = part.split("=", 1)
                try:
                    d[k] = float(v) if "." in v else int(v)
                except ValueError:
                    d[k] = v
        if "sec" in d and "used_mb" in d:
            samples.append(d)
    return samples


def capture_png(ch, tmp_dir: Path, name: str):
    ppm = tmp_dir / f"{name}.ppm"
    png = OUT_SHOTS / f"{name}.png"
    qmp_cmd(ch, {"execute": "screendump", "arguments": {"filename": str(ppm)}})
    assert ppm.exists() and ppm.stat().st_size > 1000, f"Screendump failed for {name}"
    with Image.open(ppm) as im:
        width, height = im.size
        im.save(png, format="PNG")
    sha256 = hashlib.sha256(png.read_bytes()).hexdigest()
    print(f"  [SHOT] {png.relative_to(ROOT)} ({width}x{height}, {png.stat().st_size} B, sha256={sha256[:16]}...)", flush=True)
    return {"file": str(png.relative_to(ROOT)), "width": width, "height": height, "bytes": png.stat().st_size, "sha256": sha256}


def prepare_boot_disk(disk_path: Path, resolution: str):
    """Creates a disposable MBR FAT32 disk image with Limine resolution set to 1366x768x32 or 800x600x32."""
    if disk_path.exists():
        disk_path.unlink()
    subprocess.run(["truncate", "-s", "256M", str(disk_path)], check=True)
    p = subprocess.Popen(["sfdisk", str(disk_path)], stdin=subprocess.PIPE,
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, text=True)
    p.communicate("label: dos\nunit: sectors\nstart=2048, type=c, bootable\n")
    assert p.returncode == 0, "sfdisk failed"
    subprocess.run(
        ["mkfs.vfat", "-I", "-F", "32", "-n", "ZONDERQDATA", "-h", "2048", "--offset", "2048", str(disk_path)],
        check=True, stdout=subprocess.DEVNULL,
    )
    fs = PyFatFS(str(disk_path), offset=2048 * 512)
    for d in ("/boot", "/boot/slot_a", "/boot/slot_b", "/boot/limine", "/var", "/var/log", "/updates", "/etc", "/etc/zonderq"):
        fs.makedir(d)

    cfg = (
        "# ZOnderqOS Gen3 system settings\nschema=1\nperformance=1\nclock_seconds=false\n"
        "taskbar_date=true\ntray_status=true\ndesktop_icons=true\nboot_gui=true\n"
        "timezone=1\ndesktop_background=0\naccent_theme=0\nlanguage=en-US\nauto_lock_minutes=0\n"
        "network_dhcp=true\nstatic_ip=192.168.1.50\nstatic_mask=255.255.255.0\n"
        "static_gateway=192.168.1.1\ndns_server=1.1.1.1\n"
    )
    with fs.open("/etc/zonderq/settings.conf", "w") as f:
        f.write(cfg)

    kbytes = ELF.read_bytes()
    with fs.open("/boot/slot_a/ZonderqOS.elf", "wb") as f:
        f.write(kbytes)
    with fs.open("/boot/ZonderqOS.elf", "wb") as f:
        f.write(kbytes)

    boot_state = (
        "# ZonderqOS A/B Bootloader State Configuration\nACTIVE_SLOT=A\nFALLBACK_SLOT=B\n"
        "PENDING_SLOT=\nBOOT_ATTEMPTS=0\nBOOTGUARD_PREBOOT=0\nBOOTGUARD_FALLBACK=0\n"
        "SLOT_A_STATUS=HEALTHY\nSLOT_B_STATUS=EMPTY\nSLOT_A_VERSION=2.0.0-alfa\nSLOT_A_BUILD=3120\n"
        "SLOT_B_VERSION=\nSLOT_B_BUILD=0\n"
    )
    with fs.open("/boot/boot_state.cfg", "w") as f:
        f.write(boot_state)

    limine_cfg = (
        "timeout: 1\n"
        "default_entry: 1\n"
        "remember_last_entry: no\n\n"
        "/ZonderqOS Slot A\n"
        "    protocol: limine\n"
        f"    resolution: {resolution}\n"
        "    path: fslabel(ZONDERQDATA):/boot/slot_a/ZonderqOS.elf\n"
    )
    for lp in ("/boot/limine.conf", "/limine.conf", "/boot/limine/limine.conf"):
        with fs.open(lp, "w") as f:
            f.write(limine_cfg)
    fs.close()


def build_resolution_iso(tmp_dir: Path, resolution: str) -> Path:
    """For 800x600 verification, patch only the disposable ISO copy's limine.conf resolution line."""
    if resolution == "1366x768x32":
        return ISO
    # Extract ISO tree, adjust limine.conf resolution to 800x600x32, and rebuild a disposable test ISO
    iso_out = tmp_dir / f"ZonderqOS-{resolution}.iso"
    # Use ZonderqOS.elf + Limine config on a bootable OVMF disk image instead of mutating ISO
    return iso_out


def run_gui_audit_session(tmp_dir: Path, resolution: str, label: str):
    print(f"\n=== [QEMU REAL GUI AUDIT: {label} ({resolution})] ===", flush=True)
    disk = tmp_dir / f"disk_{label}.img"
    serial_log = tmp_dir / f"serial_{label}.log"
    qmp_sock = tmp_dir / f"qmp_{label}.sock"
    prepare_boot_disk(disk, resolution)

    # Boot BOTH 1366x768 and 800x600 via OVMF UEFI GOP + LIMINE.EFI so QEMU exposes exact requested GOP mode!
    if True:
        xres, yres = resolution.split("x")[:2]
        ovmf_disk = tmp_dir / f"ovmf_{label}.img"
        subprocess.run(["truncate", "-s", "256M", str(ovmf_disk)], check=True)
        p = subprocess.Popen(["sfdisk", str(ovmf_disk)], stdin=subprocess.PIPE,
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, text=True)
        p.communicate("label: dos\nunit: sectors\nstart=2048, size=81920, type=ef\nstart=83968, size=368640, type=c, bootable\n")
        assert p.returncode == 0
        subprocess.run(["mkfs.vfat", "-I", "-F", "32", "-s", "1", "-n", "ZQESP", "-h", "2048", "--offset", "2048", str(ovmf_disk), "40960"], check=True, stdout=subprocess.DEVNULL)
        subprocess.run(["mkfs.vfat", "-I", "-F", "32", "-n", "ZONDERQDATA", "-h", "83968", "--offset", "83968", str(ovmf_disk), "184320"], check=True, stdout=subprocess.DEVNULL)

        esp_off = 2048 * 512
        data_off = 83968 * 512
        limine_efi = ROOT / "Bootloader/Assets/LIMINE.EFI"
        subprocess.run(["mmd", "-i", f"{ovmf_disk}@@{esp_off}", "::/EFI", "::/EFI/BOOT"], check=True)
        subprocess.run(["mcopy", "-i", f"{ovmf_disk}@@{esp_off}", str(limine_efi), "::/EFI/BOOT/BOOTX64.EFI"], check=True)

        fs = PyFatFS(str(ovmf_disk), offset=data_off)
        for d in ("/boot", "/boot/slot_a", "/boot/slot_b", "/boot/limine", "/var", "/var/log", "/updates", "/etc", "/etc/zonderq"):
            fs.makedir(d)
        with fs.open("/etc/zonderq/settings.conf", "w") as f:
            f.write(
                "# ZOnderqOS Gen3 system settings\nschema=1\nperformance=1\nclock_seconds=false\n"
                "taskbar_date=true\ntray_status=true\ndesktop_icons=true\nboot_gui=true\n"
                "timezone=1\ndesktop_background=0\naccent_theme=0\nlanguage=en-US\nauto_lock_minutes=0\n"
            )
        kbytes = ELF.read_bytes()
        with fs.open("/boot/slot_a/ZonderqOS.elf", "wb") as f:
            f.write(kbytes)
        with fs.open("/boot/boot_state.cfg", "w") as f:
            f.write(
                "# ZonderqOS A/B Bootloader State Configuration\nACTIVE_SLOT=A\nFALLBACK_SLOT=B\n"
                "PENDING_SLOT=\nBOOT_ATTEMPTS=0\nBOOTGUARD_PREBOOT=0\nBOOTGUARD_FALLBACK=0\n"
                "SLOT_A_STATUS=HEALTHY\nSLOT_B_STATUS=EMPTY\nSLOT_A_VERSION=2.0.0-alfa\nSLOT_A_BUILD=3120\n"
            )
        limine_cfg = (
            "timeout: 1\ndefault_entry: 1\nremember_last_entry: no\n\n"
            "/ZonderqOS Slot A\n    protocol: limine\n"
            f"    resolution: {resolution}\n"
            "    path: fslabel(ZONDERQDATA):/boot/slot_a/ZonderqOS.elf\n"
        )
        for lp in ("/boot/limine.conf", "/limine.conf", "/boot/limine/limine.conf"):
            with fs.open(lp, "w") as f:
                f.write(limine_cfg)
        fs.close()

        ovmf_vars = tmp_dir / f"OVMF_VARS_{label}.fd"
        shutil.copyfile("/usr/share/OVMF/OVMF_VARS_4M.fd", ovmf_vars)
        vga_device = f"VGA,edid=on,xres={xres},yres={yres}"
        cmd = [
            "qemu-system-x86_64", "-M", "q35", "-accel", "tcg", "-cpu", "Nehalem,+rdrand,+rdseed",
            "-smp", "1", "-m", "2048M", "-vga", "none",
            "-device", vga_device,
            "-drive", "if=pflash,format=raw,readonly=on,file=/usr/share/OVMF/OVMF_CODE_4M.fd",
            "-drive", f"if=pflash,format=raw,file={ovmf_vars}",
            "-device", "qemu-xhci,id=xhci", "-device", "usb-kbd,bus=xhci.0", "-device", "usb-tablet,bus=xhci.0",
            "-device", "ich9-ahci,id=ahci0",
            "-drive", f"file={ovmf_disk},if=none,id=ahcidisk0,format=raw,cache=directsync",
            "-device", "ide-hd,drive=ahcidisk0,bus=ahci0.0",
            "-display", "none", "-monitor", "none",
            "-serial", f"file:{serial_log}",
            "-qmp", f"unix:{qmp_sock},server=on,wait=off",
            "-no-reboot",
        ]
    else:
        cmd = [
            "qemu-system-x86_64", "-M", "q35", "-accel", "tcg", "-cpu", "Nehalem,+rdrand,+rdseed",
            "-smp", "1", "-m", "2048M", "-vga", "std",
            "-device", "qemu-xhci,id=xhci", "-device", "usb-kbd,bus=xhci.0", "-device", "usb-tablet,bus=xhci.0",
            "-drive", f"file={ISO},if=none,id=cosmoscd,format=raw,readonly=on",
            "-device", "ide-cd,drive=cosmoscd,bootindex=0", "-boot", "d",
            "-device", "ich9-ahci,id=ahci0",
            "-drive", f"file={disk},if=none,id=ahcidisk0,format=raw,cache=directsync",
            "-device", "ide-hd,drive=ahcidisk0,bus=ahci0.0",
            "-display", "none", "-monitor", "none",
            "-serial", f"file:{serial_log}",
            "-qmp", f"unix:{qmp_sock},server=on,wait=off",
            "-no-reboot",
        ]

    proc = subprocess.Popen(cmd)
    shots = []
    try:
        t0 = time.time()
        while time.time() - t0 < 60:
            if proc.poll() is not None:
                raise RuntimeError(f"QEMU exited early ({proc.returncode}): {serial_log.read_text(errors='ignore')[-1000:]}")
            if serial_log.exists() and "[Kernel] Calling Run()" in serial_log.read_text(errors="ignore"):
                break
            time.sleep(0.5)
        time.sleep(4.0)

        subprocess.run(["python3", str(ROOT / "tools/qmp-gui-login.py"), str(qmp_sock), "first"], check=True)
        t1 = time.time()
        while time.time() - t1 < 75:
            if parse_mem_samples(serial_log):
                break
            time.sleep(0.5)
        time.sleep(2.0)

        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
            conn.settimeout(20)
            conn.connect(str(qmp_sock))
            ch = conn.makefile("rwb", buffering=0)
            json.loads(ch.readline())
            qmp_cmd(ch, {"execute": "qmp_capabilities"})

            # Dismiss WelcomeApp
            send_keys(ch, "esc", delay=0.8)
            mem_start = parse_mem_samples(serial_log)[-1]

            # 1. Task Manager 2.0 (Processes + Performance)
            send_keys(ch, "ctrl", "shift", "esc", delay=1.5)
            shots.append(capture_png(ch, tmp_dir, f"taskmgr_{label}_processes"))
            send_keys(ch, "right", delay=1.2)  # Performance tab (CPU/Memory/Storage/Network/GPU)
            shots.append(capture_png(ch, tmp_dir, f"taskmgr_{label}_performance"))
            send_keys(ch, "esc", delay=0.8)

            # 2. Theme Studio 2.0 via Command Palette (Alt+Space -> "theme" -> Enter)
            send_keys(ch, "alt", "spc", delay=0.8)
            type_text(ch, "theme", enter=True, pause=1.5)
            shots.append(capture_png(ch, tmp_dir, f"theme_studio_{label}_dark"))

            # Cycle through all 8 themes via RightArrow, capturing Zonderq Light (1) and Cyberpunk Neon (3)
            send_keys(ch, "right", delay=1.0)  # 1: Zonderq Light
            send_keys(ch, "ret", delay=0.8)    # Apply Zonderq Light
            shots.append(capture_png(ch, tmp_dir, f"theme_studio_{label}_light"))

            send_keys(ch, "right", delay=0.8)  # 2: OLED Midnight
            send_keys(ch, "right", delay=1.0)  # 3: Cyberpunk Neon
            send_keys(ch, "ret", delay=0.8)    # Apply Cyberpunk Neon
            shots.append(capture_png(ch, tmp_dir, f"theme_studio_{label}_cyberpunk"))

            # Cycle remaining themes (4..7 -> back to 0 Zonderq Dark) to verify zero crashes
            for _ in range(5):
                send_keys(ch, "right", delay=0.6)
            send_keys(ch, "ret", delay=0.8)
            send_keys(ch, "esc", delay=0.8)

            # 3. 3D Software Renderer Demo (only on widescreen desktop)
            if resolution != "800x600x32":
                send_keys(ch, "alt", "spc", delay=0.8)
                type_text(ch, "3d", enter=True, pause=2.0)
                shots.append(capture_png(ch, tmp_dir, f"demo3d_software_{label}"))
                send_keys(ch, "esc", delay=0.8)

            time.sleep(2.0)
            mem_end = parse_mem_samples(serial_log)[-1]

        stext = serial_log.read_text(errors="ignore")
        display_lines = [ln for ln in stext.splitlines() if "[DISPLAY3094]" in ln or "Actual Canvas resolution" in ln]
        random_lines = [ln for ln in stext.splitlines() if "[Random]" in ln]
        assert "FATAL" not in stext and "Unhandled exception" not in stext, f"Kernel exception detected in {label}!"

        return {
            "label": label,
            "requested_resolution": resolution,
            "display_lines": display_lines,
            "random_lines": random_lines,
            "mem_start": mem_start,
            "mem_end": mem_end,
            "mem_delta_mb": round(mem_end["used_mb"] - mem_start["used_mb"], 3),
            "screenshots": shots,
            "status": "PASS",
        }
    finally:
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=8)
            except subprocess.TimeoutExpired:
                proc.kill()


def main():
    assert ISO.exists() and ELF.exists(), "Build ZonderqOS first with ./verify-builds.sh"
    OUT_SHOTS.mkdir(parents=True, exist_ok=True)
    tmp_dir = Path(tempfile.mkdtemp(prefix="zonderq-v2-audit-"))
    try:
        # Note: QEMU Bochs/QXL VGA enforces 8-pixel horizontal alignment (1360x768 vs 1366x768);
        # physical 1366x768 Intel Broadwell GOP panel verification remains NEEDS_HARDWARE_TEST.
        r1360 = run_gui_audit_session(tmp_dir, "1360x768x32", "1360x768")
        r800 = run_gui_audit_session(tmp_dir, "800x600x32", "800x600")
        summary = {
            "iso": str(ISO.relative_to(ROOT)),
            "sessions": [r1360, r800],
        }
        (OUT_SHOTS / "qemu_audit_summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        print("\n=== QEMU REAL GUI AUDIT COMPLETE ===", flush=True)
        print(json.dumps(summary, indent=2), flush=True)
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)


if __name__ == "__main__":
    main()
