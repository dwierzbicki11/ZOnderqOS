#!/usr/bin/env python3
"""BEFORE/AFTER visual & interaction QEMU verification for ZonderqOS File Manager V4.

NO RAM tests, NO soak tests, NO memory benchmarks.
Captures File Manager at 800x600, 1360x768 (OVMF fallback for 1366x768), and 1920x1080,
covering Grid, List, Details (V4), Search, New Folder, Rename, Properties, Delete, and
real folder creation / navigation / rename / delete interactions.
"""
import argparse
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
        HELPERS.send_keys(channel, char, delay=0.10)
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


def launch_file_manager(channel, pause=2.2):
    HELPERS.send_keys(channel, "alt", "spc", delay=0.6)
    HELPERS.send_keys(channel, "f", delay=0.8)
    HELPERS.send_keys(channel, "ret", delay=pause)


def boot_resolution(temp_root, width, height, tag):
    session_dir = temp_root / tag
    session_dir.mkdir(parents=True, exist_ok=True)
    disk = HELPERS.build_ovmf_disk(session_dir, f"{width}x{height}x32", tag)
    serial = session_dir / "serial.log"
    qmp = session_dir / "qmp.sock"
    vars_file = session_dir / "OVMF_VARS.fd"
    shutil.copyfile("/usr/share/OVMF/OVMF_VARS_4M.fd", vars_file)
    command = [
        "qemu-system-x86_64", "-M", "q35", "-accel", "tcg",
        "-cpu", "Nehalem,+rdrand,+rdseed", "-smp", "1", "-m", "2048M",
        "-vga", "none", "-device", f"VGA,edid=on,xres={width},yres={height}",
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
    time.sleep(3.2)
    conn = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    conn.settimeout(25)
    conn.connect(str(qmp))
    channel = conn.makefile("rwb", buffering=0)
    json.loads(channel.readline())
    HELPERS.qmp_cmd(channel, {"execute": "qmp_capabilities"})
    password(channel)
    password(channel, pause=3.8)
    password(channel, pause=10.5)
    # Dismiss Welcome window
    HELPERS.send_keys(channel, "esc", delay=1.2)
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


def run_1360(temp_root, out_dir, phase):
    shots = []
    process, conn, channel, session_dir, serial = boot_resolution(temp_root, 1360, 768, f"{phase}_1360x768")
    try:
        launch_file_manager(channel)
        # Select first item so Inspector / selection state is visible
        HELPERS.send_keys(channel, "right", delay=0.7)
        shots.append(capture(channel, session_dir, out_dir, "fm_grid_1360x768"))

        # Switch to List view (F3 cycles Grid -> List -> Details in V4; Grid -> List in BEFORE)
        HELPERS.send_keys(channel, "f3", delay=0.9)
        shots.append(capture(channel, session_dir, out_dir, "fm_list_1360x768"))

        if phase == "after":
            # Switch to Details view (3rd view in V4)
            HELPERS.send_keys(channel, "f3", delay=0.9)
            shots.append(capture(channel, session_dir, out_dir, "fm_details_1360x768"))

            # Navigate into Documents (select + Enter) to verify breadcrumbs & Back/Forward
            HELPERS.send_keys(channel, "down", delay=0.5)
            HELPERS.send_keys(channel, "down", delay=0.5)
            HELPERS.send_keys(channel, "ret", delay=1.1)
            shots.append(capture(channel, session_dir, out_dir, "fm_breadcrumbs_nav_1360x768"))

            # Go back with Alt+Left
            HELPERS.send_keys(channel, "alt", "left", delay=1.0)

            # New Folder dialog (F7 in V4) + real folder creation interaction!
            HELPERS.send_keys(channel, "f7", delay=0.9)
            HELPERS.type_text(channel, "v4demo", enter=False, pause=0.5)
            shots.append(capture(channel, session_dir, out_dir, "fm_dialog_new_folder_1360x768"))
            HELPERS.send_keys(channel, "ret", delay=1.2)

            # Filter / Search for "v4"
            HELPERS.type_text(channel, "v4", enter=False, pause=0.8)
            shots.append(capture(channel, session_dir, out_dir, "fm_search_1360x768"))

            # Properties dialog on selected "v4demo"
            HELPERS.send_keys(channel, "f4", delay=0.9)
            shots.append(capture(channel, session_dir, out_dir, "fm_dialog_properties_1360x768"))
            HELPERS.send_keys(channel, "esc", delay=0.7)

            # Rename dialog on selected "v4demo" -> "v4ok"
            HELPERS.send_keys(channel, "f2", delay=0.9)
            shots.append(capture(channel, session_dir, out_dir, "fm_dialog_rename_1360x768"))
            for _ in range(6):
                HELPERS.send_keys(channel, "backspace", delay=0.08)
            HELPERS.type_text(channel, "v4ok", enter=True, pause=1.1)

            # Clear search filter with Escape, then search "v4ok"
            HELPERS.send_keys(channel, "esc", delay=0.7)
            HELPERS.type_text(channel, "v4ok", enter=False, pause=0.8)

            # Delete confirmation dialog + confirm delete
            HELPERS.send_keys(channel, "delete", delay=0.9)
            shots.append(capture(channel, session_dir, out_dir, "fm_dialog_delete_1360x768"))
            HELPERS.send_keys(channel, "ret", delay=1.0)
            HELPERS.send_keys(channel, "esc", delay=0.7)

            # Copy selected item (Ctrl+C) to show clipboard indicator in status bar + toolbar
            HELPERS.send_keys(channel, "home", delay=0.5)
            HELPERS.send_keys(channel, "ctrl", "c", delay=0.8)
            shots.append(capture(channel, session_dir, out_dir, "fm_clipboard_ready_1360x768"))
        else:
            # BEFORE dialogs: Properties, Rename, Delete, Search
            HELPERS.send_keys(channel, "f4", delay=0.9)
            shots.append(capture(channel, session_dir, out_dir, "fm_dialog_properties_1360x768"))
            HELPERS.send_keys(channel, "esc", delay=0.7)

            HELPERS.send_keys(channel, "f2", delay=0.9)
            shots.append(capture(channel, session_dir, out_dir, "fm_dialog_rename_1360x768"))
            HELPERS.send_keys(channel, "esc", delay=0.7)

            HELPERS.send_keys(channel, "delete", delay=0.9)
            shots.append(capture(channel, session_dir, out_dir, "fm_dialog_delete_1360x768"))
            HELPERS.send_keys(channel, "esc", delay=0.7)

            HELPERS.type_text(channel, "doc", enter=False, pause=0.8)
            shots.append(capture(channel, session_dir, out_dir, "fm_search_1360x768"))
    finally:
        shutdown_qemu(process, conn, serial)
    return shots


def run_responsive_res(temp_root, out_dir, phase, width, height):
    shots = []
    process, conn, channel, session_dir, serial = boot_resolution(temp_root, width, height, f"{phase}_{width}x{height}")
    try:
        launch_file_manager(channel)
        HELPERS.send_keys(channel, "right", delay=0.7)
        shots.append(capture(channel, session_dir, out_dir, f"fm_grid_{width}x{height}"))
        HELPERS.send_keys(channel, "f3", delay=0.9)
        shots.append(capture(channel, session_dir, out_dir, f"fm_list_{width}x{height}"))
        if phase == "after":
            HELPERS.send_keys(channel, "f3", delay=0.9)
            shots.append(capture(channel, session_dir, out_dir, f"fm_details_{width}x{height}"))
    finally:
        shutdown_qemu(process, conn, serial)
    return shots


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--phase", choices=["before", "after"], required=True)
    args = parser.parse_args()

    out_dir = ROOT / "docs/screenshots/filemanager-v4" / args.phase
    out_dir.mkdir(parents=True, exist_ok=True)
    all_shots = []
    with tempfile.TemporaryDirectory(prefix=f"zonderqos-fm-v4-{args.phase}-") as tmp:
        temp_root = Path(tmp)
        all_shots.extend(run_1360(temp_root, out_dir, args.phase))
        all_shots.extend(run_responsive_res(temp_root, out_dir, args.phase, 800, 600))
        all_shots.extend(run_responsive_res(temp_root, out_dir, args.phase, 1920, 1080))

    print(f"=== FILE MANAGER V4 ({args.phase.upper()}) COMPLETE: {len(all_shots)} screenshots ===")
    for s in all_shots:
        print(" ", s)


if __name__ == "__main__":
    main()
