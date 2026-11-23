#!/usr/bin/env python3
"""
ZonderqOS v2.0.0-alfa GUI Redesign, Typography, RAM Profiling & Software 3D QEMU Audit Harness.
Executes the real compiled output-x64/ZonderqOS.elf in OVMF UEFI QEMU at 1360x768 and 800x600:
  - Captures real QMP framebuffer screenshots saved to docs/screenshots/gui-redesign-v2-alpha/:
      1360x768:
        * desktop_dark_1360x768.png
        * start_menu_1360x768.png
        * taskmgr_overview_1360x768.png
        * taskmgr_processes_1360x768.png
        * taskmgr_perf_cpu_1360x768.png
        * taskmgr_perf_memory_1360x768.png
        * taskmgr_perf_gpu_1360x768.png
        * theme_studio_dark_1360x768.png
        * desktop_light_1360x768.png
        * settings_1360x768.png
        * file_manager_1360x768.png
        * notifications_1360x768.png
        * demo3d_idle_1360x768.png
        * demo3d_rotating_1360x768.png
      800x600:
        * desktop_dark_800x600.png
        * taskmgr_overview_800x600.png
        * taskmgr_perf_cpu_800x600.png
        * theme_studio_light_800x600.png
  - Collects controlled per-scenario [MEM_SAMPLE] telemetry (Stage 8):
      Idle Desktop, Task Manager Open, Task Manager Tab Switching, Theme Switching (all 8 themes),
      Repeated Window Open/Close, Demo3D Idle, Demo3D Rotating.
  - Operates EXCLUSIVELY on disposable virtual disk images in /tmp (never touches physical disks).
"""
import hashlib
import json
import shutil
import socket
import subprocess
import tempfile
import time
from pathlib import Path
from PIL import Image
from pyfatfs.PyFatFS import PyFatFS

ROOT = Path(__file__).resolve().parent.parent
ELF = ROOT / "output-x64/ZonderqOS.elf"
OUT_SHOTS = ROOT / "docs/screenshots/gui-redesign-v2-alpha"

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


def click_abs(ch, x: int, y: int, screen_w: int, screen_h: int, delay=0.5):
    # USB tablet absolute coordinates: 0..32767
    ax = max(0, min(32767, int((x * 32767) / max(1, screen_w - 1))))
    ay = max(0, min(32767, int((y * 32767) / max(1, screen_h - 1))))
    qmp_cmd(ch, {
        "execute": "input-send-event",
        "arguments": {
            "events": [
                {"type": "abs", "data": {"axis": "x", "value": ax}},
                {"type": "abs", "data": {"axis": "y", "value": ay}},
            ]
        },
    })
    time.sleep(0.12)
    qmp_cmd(ch, {
        "execute": "input-send-event",
        "arguments": {"events": [{"type": "btn", "data": {"down": True, "button": "left"}}]},
    })
    time.sleep(0.10)
    qmp_cmd(ch, {
        "execute": "input-send-event",
        "arguments": {"events": [{"type": "btn", "data": {"down": False, "button": "left"}}]},
    })
    time.sleep(delay)


def type_text(ch, text, enter=True, pause=0.5):
    for c in text:
        send_keys(ch, *CHAR_TO_KEYS[c], delay=0.18)
    if enter:
        send_keys(ch, "ret", delay=0.35)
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


def latest_mem(serial_path: Path):
    samples = parse_mem_samples(serial_path)
    return samples[-1] if samples else None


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


def build_ovmf_disk(tmp_dir: Path, resolution: str, label: str) -> Path:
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
    return ovmf_disk


def run_session(tmp_dir: Path, resolution: str, label: str, full_suite: bool):
    print(f"\n=== [QEMU GUI REDESIGN AUDIT: {label} ({resolution})] ===", flush=True)
    xres, yres = [int(v) for v in resolution.split("x")[:2]]
    ovmf_disk = build_ovmf_disk(tmp_dir, resolution, label)
    serial_log = tmp_dir / f"serial_{label}.log"
    qmp_sock = tmp_dir / f"qmp_{label}.sock"
    ovmf_vars = tmp_dir / f"OVMF_VARS_{label}.fd"
    shutil.copyfile("/usr/share/OVMF/OVMF_VARS_4M.fd", ovmf_vars)

    cmd = [
        "qemu-system-x86_64", "-M", "q35", "-accel", "tcg", "-cpu", "Nehalem,+rdrand,+rdseed",
        "-smp", "1", "-m", "2048M", "-vga", "none",
        "-device", f"VGA,edid=on,xres={xres},yres={yres}",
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

    proc = subprocess.Popen(cmd)
    shots = []
    experiments = {}
    try:
        t0 = time.time()
        while time.time() - t0 < 65:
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
        time.sleep(2.5)

        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
            conn.settimeout(20)
            conn.connect(str(qmp_sock))
            ch = conn.makefile("rwb", buffering=0)
            json.loads(ch.readline())
            qmp_cmd(ch, {"execute": "qmp_capabilities"})

            # Dismiss WelcomeApp -> Clean Desktop Dark
            send_keys(ch, "esc", delay=1.2)
            # Wait for any startup toast to settle so desktop screenshot is crystal clear
            time.sleep(4.5)

            # Experiment 1: Idle Desktop
            m0 = latest_mem(serial_log)
            time.sleep(5.0)
            m1 = latest_mem(serial_log)
            experiments["idle_desktop"] = {"start": m0, "end": m1, "delta_mb": round(m1["used_mb"] - m0["used_mb"], 3)}
            shots.append(capture_png(ch, tmp_dir, f"desktop_dark_{label}"))

            if full_suite:
                # Start Menu screenshot via Ctrl+Esc
                send_keys(ch, "ctrl", "esc", delay=1.2)
                shots.append(capture_png(ch, tmp_dir, f"start_menu_{label}"))
                send_keys(ch, "esc", delay=0.8)

            # Experiment 2: Task Manager Open + Processes + Overview + Performance (CPU/Memory/GPU)
            m_tm0 = latest_mem(serial_log)
            send_keys(ch, "ctrl", "shift", "esc", delay=2.2)
            m_tm1 = latest_mem(serial_log)
            experiments["taskmgr_open"] = {"start": m_tm0, "end": m_tm1, "delta_mb": round(m_tm1["used_mb"] - m_tm0["used_mb"], 3)}

            if full_suite:
                shots.append(capture_png(ch, tmp_dir, f"taskmgr_processes_{label}"))

            # F1 = Overview (6-card dashboard + dual 60s charts + Top Processes + System Info)
            send_keys(ch, "f1", delay=1.4)
            shots.append(capture_png(ch, tmp_dir, f"taskmgr_overview_{label}"))

            # Experiment 3: Task Manager Tab Switching -> Performance CPU, Memory, GPU
            m_tab0 = latest_mem(serial_log)
            send_keys(ch, "f2", delay=1.4)  # Performance CPU
            shots.append(capture_png(ch, tmp_dir, f"taskmgr_perf_cpu_{label}"))

            if full_suite:
                send_keys(ch, "down", delay=1.2)  # Performance Memory
                shots.append(capture_png(ch, tmp_dir, f"taskmgr_perf_memory_{label}"))
                send_keys(ch, "f3", delay=1.2)    # Performance GPU
                shots.append(capture_png(ch, tmp_dir, f"taskmgr_perf_gpu_{label}"))
            m_tab1 = latest_mem(serial_log)
            experiments["taskmgr_tab_switching"] = {"start": m_tab0, "end": m_tab1, "delta_mb": round(m_tab1["used_mb"] - m_tab0["used_mb"], 3)}
            send_keys(ch, "esc", delay=0.8)

            # Experiment 4: Theme Switching (all 8 themes) + Theme Studio Dark & Desktop Light screenshots
            m_th0 = latest_mem(serial_log)
            send_keys(ch, "alt", "spc", delay=0.8)
            type_text(ch, "theme", enter=True, pause=1.5)
            if full_suite:
                shots.append(capture_png(ch, tmp_dir, f"theme_studio_dark_{label}"))
            send_keys(ch, "right", delay=1.0)  # 1: Zonderq Light
            send_keys(ch, "ret", delay=1.0)    # Apply Zonderq Light
            if full_suite:
                shots.append(capture_png(ch, tmp_dir, f"desktop_light_{label}"))
            else:
                shots.append(capture_png(ch, tmp_dir, f"theme_studio_light_{label}"))

            # Cycle remaining themes 2..7 -> back to 0 (Zonderq Dark)
            for _ in range(7):
                send_keys(ch, "right", delay=0.5)
            send_keys(ch, "ret", delay=0.8)
            send_keys(ch, "esc", delay=0.8)
            m_th1 = latest_mem(serial_log)
            experiments["theme_switching"] = {"start": m_th0, "end": m_th1, "delta_mb": round(m_th1["used_mb"] - m_th0["used_mb"], 3)}

            if full_suite:
                # Settings screenshot
                send_keys(ch, "alt", "spc", delay=0.8)
                type_text(ch, "settings", enter=True, pause=1.5)
                shots.append(capture_png(ch, tmp_dir, f"settings_{label}"))
                send_keys(ch, "esc", delay=0.8)

                # Command Palette + File Manager screenshots
                send_keys(ch, "alt", "spc", delay=1.0)
                send_keys(ch, "f", delay=0.8)
                shots.append(capture_png(ch, tmp_dir, f"command_palette_{label}"))
                send_keys(ch, "ret", delay=2.2)
                shots.append(capture_png(ch, tmp_dir, f"file_manager_{label}"))
                send_keys(ch, "esc", delay=1.2)

                # Notifications screenshot (Ctrl+Alt+N)
                send_keys(ch, "ctrl", "alt", "n", delay=1.5)
                shots.append(capture_png(ch, tmp_dir, f"notifications_{label}"))
                send_keys(ch, "esc", delay=1.0)

                # Experiment 5: Repeated Window Open/Close (3x About/Settings open/close)
                m_rep0 = latest_mem(serial_log)
                for _ in range(3):
                    send_keys(ch, "alt", "spc", delay=0.5)
                    type_text(ch, "about", enter=True, pause=0.9)
                    send_keys(ch, "esc", delay=0.6)
                time.sleep(2.0)
                m_rep1 = latest_mem(serial_log)
                experiments["repeated_window_open_close"] = {"start": m_rep0, "end": m_rep1, "delta_mb": round(m_rep1["used_mb"] - m_rep0["used_mb"], 3)}

                # Experiment 6 & 7: Demo3D Idle vs Rotating (Stage 9 Software 3D Benchmark)
                m_3d0 = latest_mem(serial_log)
                send_keys(ch, "alt", "spc", delay=0.8)
                type_text(ch, "3d", enter=True, pause=2.2)
                m_3d1 = latest_mem(serial_log)
                shots.append(capture_png(ch, tmp_dir, f"demo3d_idle_{label}"))
                experiments["demo3d_idle"] = {"start": m_3d0, "end": m_3d1, "delta_mb": round(m_3d1["used_mb"] - m_3d0["used_mb"], 3)}

                # Enable rotation (Spacebar) and let it run for 5 seconds to measure live rotating FPS & frame time!
                send_keys(ch, "spc", delay=5.0)
                m_3d2 = latest_mem(serial_log)
                shots.append(capture_png(ch, tmp_dir, f"demo3d_rotating_{label}"))
                experiments["demo3d_rotating"] = {"start": m_3d1, "end": m_3d2, "delta_mb": round(m_3d2["used_mb"] - m_3d1["used_mb"], 3)}
                send_keys(ch, "esc", delay=0.8)

        stext = serial_log.read_text(errors="ignore")
        assert "FATAL" not in stext and "Unhandled exception" not in stext, f"Kernel exception in {label}!"
        return {
            "label": label,
            "requested_resolution": resolution,
            "experiments": experiments,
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
    assert ELF.exists(), "Build ZonderqOS first with ./verify-builds.sh"
    OUT_SHOTS.mkdir(parents=True, exist_ok=True)
    tmp_dir = Path(tempfile.mkdtemp(prefix="zonderq-gui-redesign-"))
    try:
        r1360 = run_session(tmp_dir, "1360x768x32", "1360x768", full_suite=True)
        r800 = run_session(tmp_dir, "800x600x32", "800x600", full_suite=False)
        summary = {"sessions": [r1360, r800]}
        (OUT_SHOTS / "gui_redesign_summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        print("\n=== QEMU GUI REDESIGN AUDIT COMPLETE ===", flush=True)
        print(json.dumps(summary, indent=2), flush=True)
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)


if __name__ == "__main__":
    main()
