#!/usr/bin/env python3
"""Visual & functional QEMU verification for ZonderqOS Task Manager V4 + Complete App UI Redesign.

NO RAM tests, NO soak tests, NO memory benchmarks.
Captures AFTER screenshots at 1360x768 (explicit OVMF fallback for 1366x768 ASUS X540LA)
covering:
  - ALL 9 Task Manager V4 tabs + ALL 6 Performance views (CPU Total + Logical, Memory, System, Storage, Network, GPU)
  - ALL launchable ZonderqOS GUI applications via Alt+Space Command Palette (and nano via Terminal)
"""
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
TM_OUT = ROOT / "docs/screenshots/taskmanager-v4/after"
APPS_OUT = ROOT / "docs/screenshots/apps-redesign-v4/after"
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


def capture(channel, temp_dir, out_dir, name):
    old = HELPERS.OUT_SHOTS
    HELPERS.OUT_SHOTS = out_dir
    try:
        HELPERS.qmp_cmd(channel, {"execute": "stop"})
        time.sleep(0.12)
        return HELPERS.capture_png(channel, temp_dir, name)
    finally:
        HELPERS.qmp_cmd(channel, {"execute": "cont"})
        HELPERS.OUT_SHOTS = old


def launch_palette(channel, query, pause=1.6):
    HELPERS.send_keys(channel, "alt", "spc", delay=0.55)
    HELPERS.type_text(channel, query, enter=True, pause=pause)


def close_window(channel, pause=0.75):
    HELPERS.send_keys(channel, "alt", "f4", delay=pause)


def boot_qemu_session(temp_root, session_name):
    session_dir = temp_root / session_name
    session_dir.mkdir()
    disk = HELPERS.build_ovmf_disk(session_dir, "1360x768x32", session_name)
    serial = session_dir / "serial.log"
    qmp = session_dir / "qmp.sock"
    vars_file = session_dir / "OVMF_VARS.fd"
    shutil.copyfile("/usr/share/OVMF/OVMF_VARS_4M.fd", vars_file)
    command = [
        "qemu-system-x86_64", "-M", "q35", "-accel", "tcg",
        "-cpu", "Nehalem,+rdrand,+rdseed", "-smp", "1", "-m", "2048M",
        "-vga", "none", "-device", "VGA,edid=on,xres=1360,yres=768",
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
    wait_for(serial, "[Kernel] Calling Run()", process, 90)
    time.sleep(3.5)
    conn = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    conn.settimeout(25)
    conn.connect(str(qmp))
    channel = conn.makefile("rwb", buffering=0)
    json.loads(channel.readline())
    HELPERS.qmp_cmd(channel, {"execute": "qmp_capabilities"})
    # Initial root password setup -> login
    password(channel)
    password(channel, pause=3.8)
    password(channel, pause=11.0)
    return process, conn, channel, session_dir, serial


def shutdown_qemu(process, conn, serial):
    try:
        conn.close()
    except Exception:
        pass
    if process.poll() is None:
        process.terminate()
        try:
            process.wait(timeout=8)
        except subprocess.TimeoutExpired:
            process.kill()
    serial_text = serial.read_text(errors="ignore")
    if "Unhandled exception" in serial_text or "FATAL" in serial_text:
        raise RuntimeError(f"Kernel exception detected in serial output: {serial_text[-1200:]}")


def run_taskmanager_session(temp_root):
    TM_OUT.mkdir(parents=True, exist_ok=True)
    APPS_OUT.mkdir(parents=True, exist_ok=True)
    shots = []
    process, conn, channel, session_dir, serial = boot_qemu_session(temp_root, "taskmanager_v4")
    try:
        # Capture Welcome V4 first before dismissing
        shots.append(capture(channel, session_dir, APPS_OUT, "app_welcome"))
        HELPERS.send_keys(channel, "esc", delay=1.2)

        # Open Task Manager V4 via Ctrl+Shift+Esc
        HELPERS.send_keys(channel, "ctrl", "shift", "esc", delay=2.2)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_0_processes"))

        # Performance tab + all 6 resource views + CPU logical view
        HELPERS.send_keys(channel, "f2", delay=1.0)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_1_perf_cpu_total"))
        HELPERS.send_keys(channel, "g", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_1_perf_cpu_logical"))
        HELPERS.send_keys(channel, "g", delay=0.6)
        HELPERS.send_keys(channel, "down", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_1_perf_memory"))
        HELPERS.send_keys(channel, "down", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_1_perf_system"))
        HELPERS.send_keys(channel, "f4", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_1_perf_storage"))
        HELPERS.send_keys(channel, "f8", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_1_perf_network"))
        HELPERS.send_keys(channel, "f3", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_1_perf_gpu"))

        # Remaining 7 main tabs (Details, Services, Overview, Devices, Drivers, Power & Sensors, Diagnostics)
        HELPERS.send_keys(channel, "right", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_2_details"))
        HELPERS.send_keys(channel, "right", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_3_services"))
        HELPERS.send_keys(channel, "f1", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_4_overview"))
        HELPERS.send_keys(channel, "f9", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_5_devices"))
        HELPERS.send_keys(channel, "f10", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_6_drivers"))
        HELPERS.send_keys(channel, "f11", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_7_power_sensors"))
        HELPERS.send_keys(channel, "tab", delay=0.9)
        shots.append(capture(channel, session_dir, TM_OUT, "tm_8_diagnostics"))

        close_window(channel)
    finally:
        shutdown_qemu(process, conn, serial)
    return shots


def run_apps_batch(temp_root, session_name, app_specs, run_nano=False):
    APPS_OUT.mkdir(parents=True, exist_ok=True)
    shots = []
    process, conn, channel, session_dir, serial = boot_qemu_session(temp_root, session_name)
    try:
        HELPERS.send_keys(channel, "esc", delay=1.2)  # dismiss Welcome
        for shot_name, query in app_specs:
            launch_palette(channel, query, pause=1.8)
            shots.append(capture(channel, session_dir, APPS_OUT, shot_name))
            close_window(channel, pause=0.8)

        if run_nano:
            launch_palette(channel, "terminal", pause=1.8)
            shots.append(capture(channel, session_dir, APPS_OUT, "app_terminal"))
            HELPERS.type_text(channel, "nano /etc/os-release", enter=True, pause=1.8)
            shots.append(capture(channel, session_dir, APPS_OUT, "app_nano"))
            HELPERS.send_keys(channel, "esc", delay=0.8)
            close_window(channel, pause=0.8)
    finally:
        shutdown_qemu(process, conn, serial)
    return shots


def main():
    if not HELPERS.ELF.exists():
        raise SystemExit("Build output-x64/ZonderqOS.elf first")

    batch1 = [
        ("app_settings", "settings"),
        ("app_theme_studio", "theme studio"),
        ("app_config_manager", "configuration"),
        ("app_about", "about system"),
        ("app_file_manager", "file manager"),
        ("app_disk_manager", "disk manager"),
        ("app_image_viewer", "image viewer"),
        ("app_hex_viewer", "hex viewer"),
        ("app_network_center", "network center"),
        ("app_security_center", "security center"),
        ("app_pass_vault", "password vault"),
        ("app_system_updater", "system updates"),
        ("app_notepad", "notepad"),
        ("app_basic_ide", "zonderq basic"),
        ("app_calculator", "calculator"),
        ("app_calendar", "calendar"),
        ("app_timer", "clock and timer"),
    ]
    batch2 = [
        ("app_app_center", "app center"),
        ("app_quick_notes", "quick notes"),
        ("app_screenshot", "screenshot"),
        ("app_diagnostics", "diagnostics"),
        ("app_sys_benchmark", "system benchmark"),
        ("app_paint", "paint"),
        ("app_sprite_studio", "sprite studio"),
        ("app_music_player", "music player"),
        ("app_chiptune", "chiptune studio"),
        ("app_demo_3d", "3d demo"),
        ("app_snake", "snake"),
        ("app_tetris", "tetris"),
        ("app_minesweeper", "minesweeper"),
        ("app_solitaire", "solitaire"),
        ("app_game_2048", "2048"),
        ("app_breakout", "breakout"),
        ("app_battleship", "battleship"),
        ("app_space_invaders", "space invaders"),
    ]

    only = sys.argv[1] if len(sys.argv) > 1 else "all"
    temp_root = Path(tempfile.mkdtemp(prefix="zonderq-v4-apps-"))
    all_shots = {}
    try:
        if only in ("all", "taskmanager"):
            all_shots["taskmanager_v4"] = run_taskmanager_session(temp_root)
        if only == "polish":
            all_shots["taskmanager_v4"] = run_taskmanager_session(temp_root)
            all_shots["polish_apps"] = run_apps_batch(temp_root, "polish_apps", [
                ("app_app_center", "app center"),
                ("app_system_updater", "system updates"),
            ], run_nano=False)
        if only in ("all", "batch1"):
            all_shots["apps_batch1"] = run_apps_batch(temp_root, "apps_batch1", batch1, run_nano=True)
        if only in ("all", "batch2"):
            all_shots["apps_batch2"] = run_apps_batch(temp_root, "apps_batch2", batch2, run_nano=False)

        summary = {
            "kind": "Task Manager V4 + Complete Application UI Redesign QEMU verification; NO RAM or soak tests",
            "requested_resolution": "1366x768",
            "actual_resolution": "1360x768",
            "qemu_1366_note": "OVMF standard VGA falls back to 1360x768 for 1366x768; never reported as 1366x768 PASS in QEMU.",
            "sessions": all_shots,
        }
        (APPS_OUT / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        print(json.dumps({"captured": {k: len(v) for k, v in all_shots.items()}}, indent=2))
    finally:
        shutil.rmtree(temp_root, ignore_errors=True)


if __name__ == "__main__":
    main()
