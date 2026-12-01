#!/usr/bin/env python3
"""Short, visual-only QEMU regression for PR #224 (no RAM/benchmark testing)."""
import importlib.util
import json
import shutil
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "docs/screenshots/desktop-redesign-pr224"
BASE_PATH = ROOT / "tools/qemu-gui-redesign-audit.py"
SPEC = importlib.util.spec_from_file_location("zq_gui_helpers", BASE_PATH)
HELPERS = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(HELPERS)


def wait_for(path, text, process, timeout):
    deadline = time.time() + timeout
    while time.time() < deadline:
        if process.poll() is not None:
            tail = path.read_text(errors="ignore")[-1500:] if path.exists() else ""
            raise RuntimeError(f"QEMU exited early ({process.returncode}): {tail}")
        if path.exists() and text in path.read_text(errors="ignore"):
            return
        time.sleep(0.5)
    raise TimeoutError(f"Timed out waiting for {text!r}")


def password(channel, pause=0.8):
    for char in "gui2026test":
        HELPERS.send_keys(channel, char, delay=0.11)
    HELPERS.send_keys(channel, "ret", delay=pause)


def capture(channel, temp_dir, name):
    old = HELPERS.OUT_SHOTS
    HELPERS.OUT_SHOTS = OUT
    try:
        # Freeze the guest for a coherent framebuffer. QMP screendump racing
        # Cosmos' software back-buffer swap produces diagonal tearing bands.
        HELPERS.qmp_cmd(channel, {"execute": "stop"})
        time.sleep(0.15)
        return HELPERS.capture_png(channel, temp_dir, name)
    finally:
        HELPERS.qmp_cmd(channel, {"execute": "cont"})
        HELPERS.OUT_SHOTS = old


def launch_app(channel, query, pause=1.8):
    HELPERS.send_keys(channel, "alt", "spc", delay=0.6)
    # File Manager is the first result for the single-letter query and avoids
    # the Space qcode being confused with the Alt+Space palette chord.
    if query == "file manager":
        HELPERS.send_keys(channel, "f", delay=0.8)
        HELPERS.send_keys(channel, "ret", delay=pause)
    else:
        HELPERS.type_text(channel, query, enter=True, pause=pause)


def run_resolution(temp_root, resolution, label, full):
    session_dir = temp_root / label
    session_dir.mkdir()
    requested_width, requested_height = (int(value) for value in resolution.split("x"))
    boot_width = 1360 if requested_width == 1366 else requested_width
    boot_resolution = str(boot_width) + "x" + str(requested_height)
    disk = HELPERS.build_ovmf_disk(session_dir, boot_resolution + "x32", label)
    serial = session_dir / "serial.log"
    qmp = session_dir / "qmp.sock"
    vars_file = session_dir / "OVMF_VARS.fd"
    shutil.copyfile("/usr/share/OVMF/OVMF_VARS_4M.fd", vars_file)
    width, height = requested_width, requested_height
    # Standard VGA/OVMF does not expose a 1366 mode and falls back to 1360.
    # Match the emulated scanout pitch to that negotiated mode; leaving a 1366
    # pitch while the guest draws 1360 pixels makes QMP screendump look skewed.
    device_width = 1360 if width == 1366 else width
    command = [
        "qemu-system-x86_64", "-M", "q35", "-accel", "tcg",
        "-cpu", "Nehalem,+rdrand,+rdseed", "-smp", "1", "-m", "2048M",
        "-vga", "none", "-device", f"VGA,edid=on,xres={device_width},yres={height}",
        "-drive", "if=pflash,format=raw,readonly=on,file=/usr/share/OVMF/OVMF_CODE_4M.fd",
        "-drive", f"if=pflash,format=raw,file={vars_file}",
        "-device", "qemu-xhci,id=xhci", "-device", "usb-kbd,bus=xhci.0",
        "-device", "usb-tablet,bus=xhci.0", "-device", "ich9-ahci,id=ahci0",
        "-drive", f"file={disk},if=none,id=ahcidisk0,format=raw,cache=directsync",
        "-device", "ide-hd,drive=ahcidisk0,bus=ahci0.0", "-display", "none",
        "-monitor", "none", "-serial", f"file:{serial}",
        "-qmp", f"unix:{qmp},server=on,wait=off", "-no-reboot",
    ]
    process = subprocess.Popen(command)
    shots = []
    try:
        wait_for(serial, "[Kernel] Calling Run()", process, 80)
        time.sleep(4)
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as connection:
            connection.settimeout(20)
            connection.connect(str(qmp))
            channel = connection.makefile("rwb", buffering=0)
            json.loads(channel.readline())
            HELPERS.qmp_cmd(channel, {"execute": "qmp_capabilities"})

            # Disposable first-boot setup, then capture the real login screen.
            password(channel)
            password(channel, pause=4)
            shots.append(capture(channel, session_dir, f"login_{label}"))
            password(channel, pause=12)
            HELPERS.send_keys(channel, "esc", delay=6)  # dismiss Welcome
            shots.append(capture(channel, session_dir, f"desktop_{label}"))

            HELPERS.send_keys(channel, "meta_l", delay=1)
            shots.append(capture(channel, session_dir, f"start_taskbar_{label}"))
            HELPERS.send_keys(channel, "esc", delay=0.6)

            if full:
                launch_app(channel, "file manager")
                shots.append(capture(channel, session_dir, f"file_manager_{label}"))
                HELPERS.send_keys(channel, "alt", "f4", delay=1)
                launch_app(channel, "disk manager")
                shots.append(capture(channel, session_dir, f"disk_manager_{label}"))
                HELPERS.send_keys(channel, "alt", "f4", delay=1)

                launch_app(channel, "theme studio")
                theme_names = ["dark", "light", "oled", "cyberpunk", "nordic", "retro", "emerald", "custom"]
                for index, theme in enumerate(theme_names):
                    shots.append(capture(channel, session_dir, f"theme_{index}_{theme}_{label}"))
                    if index != len(theme_names) - 1:
                        HELPERS.send_keys(channel, "right", delay=0.65)
                # Return to Zonderq Dark and close without leaving preview state.
                HELPERS.send_keys(channel, "right", delay=0.5)
                HELPERS.send_keys(channel, "esc", delay=0.8)

                HELPERS.send_keys(channel, "ctrl", "alt", "l", delay=2)
                shots.append(capture(channel, session_dir, f"lock_{label}"))
                password(channel, pause=2)
                shots.append(capture(channel, session_dir, f"unlocked_{label}"))

        serial_text = serial.read_text(errors="ignore")
        if "Unhandled exception" in serial_text or "FATAL" in serial_text:
            raise RuntimeError("Kernel exception detected in serial output")
        actual = [shots[0]["width"], shots[0]["height"]]
        requested = [width, height]
        return {
            "requested_resolution": resolution,
            "boot_resolution": boot_resolution,
            "actual_resolution": str(actual[0]) + "x" + str(actual[1]),
            "status": "PASS" if actual == requested else "MODE_FALLBACK",
            "screenshots": shots,
        }
    finally:
        if process.poll() is None:
            process.terminate()
            try:
                process.wait(timeout=8)
            except subprocess.TimeoutExpired:
                process.kill()


def main():
    if not HELPERS.ELF.exists():
        raise SystemExit("Build output-x64/ZonderqOS.elf first")
    OUT.mkdir(parents=True, exist_ok=True)
    temp_root = Path(tempfile.mkdtemp(prefix="zonderq-pr224-visual-"))
    try:
        only = sys.argv[1] if len(sys.argv) > 1 else "all"
        if only not in ("all", "1366x768", "1920x1080"):
            raise SystemExit("usage: qemu-desktop-redesign-visual.py [1366x768|1920x1080]")
        results = []
        if only in ("all", "1366x768"):
            results.append(run_resolution(temp_root, "1366x768", "1366x768", True))
        if only in ("all", "1920x1080"):
            results.append(run_resolution(temp_root, "1920x1080", "1920x1080", False))
        summary_path = OUT / "summary.json"
        if only != "all" and summary_path.exists():
            previous = json.loads(summary_path.read_text(encoding="utf-8"))
            replaced = {item["requested_resolution"]: item for item in previous.get("sessions", [])}
            for item in results:
                replaced[item["requested_resolution"]] = item
            results = [replaced[key] for key in ("1366x768", "1920x1080") if key in replaced]
        summary = {
            "kind": "visual-only; no RAM or benchmark tests",
            "qemu_1366_note": "OVMF standard VGA has no exact 1366 mode; explicit 1360x768 fallback is used after the 1366 request negotiated an incompatible scanout pitch.",
            "sessions": results,
        }
        summary_path.write_text(json.dumps(summary, indent=2), encoding="utf-8")
        print(json.dumps(summary, indent=2))
    finally:
        shutil.rmtree(temp_root, ignore_errors=True)


if __name__ == "__main__":
    main()
