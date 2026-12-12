"""Run under zqemu against a test-enabled x64 ISO and an isolated FAT32 disk."""
import argparse
import importlib.util
import json
from pathlib import Path
import re
import socket
import subprocess
import time

from test_beta_sprint2_storage_qemu import (
    CHAR_TO_QCODE,
    ISO_PATH,
    create_fat32_mbr_disk,
    kvm_args,
    make_settings_cfg,
    qmp_cmd,
)

TOOLS = Path(__file__).resolve().parents[1] / "tools"
spec = importlib.util.spec_from_file_location("qmp_gui_helpers", TOOLS / "qmp-gui-filemanager.py")
gui = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gui)


def wait_until(read, accept, message, seconds=120):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        value = read()
        if accept(value):
            return value
        time.sleep(0.5)
    raise AssertionError(message)


def guest_read(disk, name):
    result = subprocess.run(
        ["mtype", "-i", f"{disk}@@1048576", f"::/var/log/{name}"],
        text=True, capture_output=True, timeout=10,
    )
    return result.stdout if result.returncode == 0 else ""


def send(ch, *keys, delay=0.25):
    qmp_cmd(ch, {
        "execute": "send-key",
        "arguments": {
            "keys": [{"type": "qcode", "data": key} for key in keys],
            "hold-time": 120,
        },
    })
    time.sleep(delay)


def type_text(ch, text):
    for char in text:
        if char.isascii() and char.isalnum():
            order = ("shift", char.lower()) if char.isupper() else (char,)
        else:
            key, shift = CHAR_TO_QCODE[char]
            order = ("shift", key) if shift else (key,)
        send(ch, *order, delay=0.17)


def launch(ch, name):
    send(ch, "alt", "spc", delay=0.6)
    type_text(ch, name)
    send(ch, "ret", delay=1.5)


def capture(ch, path):
    gui.screenshot(ch, str(path))
    return gui.read_ppm(str(path))


def difference(a, b):
    changed, samples = gui.difference(a, b, upper_only=True)
    return changed / samples


def viewer_banner_difference(a, b):
    # The fixture opens the viewer at (135, 80). Its content banner distinguishes
    # it from the desktop and the palette without depending on focus decoration.
    width, height, first = a
    assert (width, height) == b[:2] and width >= 410 and height >= 182
    changed = total = 0
    for y in range(126, 182, 2):
        for x in range(150, 410, 2):
            offset = (y * width + x) * 3
            changed += any(abs(first[offset + c] - b[2][offset + c]) > 24 for c in range(3))
            total += 1
    return changed / total


def wait_frame(ch, path, reference, message):
    return wait_until(lambda: capture(ch, path),
                      lambda frame: viewer_banner_difference(frame, reference) < 0.1,
                      message, seconds=12)


def window_cycle(ch, work, baseline, opened, count):
    for i in range(count):
        launch(ch, "event viewer")
        path = work / ("viewer-last.ppm" if i == count - 1 else "cycle.ppm")
        wait_frame(ch, path, opened, f"cycle {i + 1}: viewer banner did not appear")
        send(ch, "esc", delay=0.6)
        wait_frame(ch, work / "cycle.ppm", baseline, f"cycle {i + 1}: desktop did not return")
    print(f"Event Viewer cycles={count}", flush=True)


def report_fields(report):
    return {key: int(re.search(rf"^{key}=(\d+)$", report, re.MULTILINE).group(1))
            for key in ("UptimeSeconds", "TotalBytes", "UsedBytes", "FreeBytes")}


def validate_soak(host_idle_seconds, target_seconds, samples):
    if host_idle_seconds < target_seconds:
        raise AssertionError(f"Host idle interval {host_idle_seconds:.3f}s was shorter than {target_seconds}s")
    if samples["soak"]["UptimeSeconds"] <= samples["after"]["UptimeSeconds"]:
        raise AssertionError("Guest uptime did not advance during the host-timed soak")


def desktop_test(ch, work, disk, cycles, soak_seconds):
    # Wait for the desktop and welcome animation before drawing a reference.
    time.sleep(15)
    launch(ch, "terminal")
    type_text(ch, "sh /var/log/gui-before.sh\n")
    before = wait_until(lambda: guest_read(disk, "gui-before.txt"),
                        lambda s: "[LAST_CRASH]" in s, "GUI terminal did not generate baseline")
    send(ch, "alt", "f4", delay=1)
    baseline = capture(ch, work / "desktop.ppm")

    launch(ch, "event viewer")
    opened = capture(ch, work / "viewer.ppm")
    assert difference(baseline, opened) > 0.1, "Event Viewer did not open"
    for _ in range(3):
        send(ch, "f2")  # Storage
    for _ in range(4):
        send(ch, "f3")  # Error+
    type_text(ch, "sample-secret")
    capture(ch, work / "viewer-filtered.ppm")
    send(ch, "f4", delay=1)
    export = wait_until(lambda: guest_read(disk, "event-viewer.txt"),
                        lambda s: "DiagnosticsSelfTest" in s, "Event Viewer did not export a matching event")
    assert "Matches=1" in export and "[ERROR] [Storage]" in export and "x100" in export
    assert "sample-" not in export
    send(ch, "esc", delay=0.6)
    wait_frame(ch, work / "cycle.ppm", baseline, "Desktop did not return after filtered export")
    window_cycle(ch, work, baseline, opened, cycles)

    launch(ch, "terminal")
    type_text(ch, "sh /var/log/gui-after.sh\n")
    after = wait_until(lambda: guest_read(disk, "gui-after.txt"),
                       lambda s: "[LAST_CRASH]" in s, "GUI terminal did not generate repeat-cycle sample")
    send(ch, "alt", "f4", delay=1)

    launch(ch, "event viewer")
    wait_frame(ch, work / "soak-start.ppm", opened, "Event Viewer did not open for soak")
    print(f"Idle Event Viewer soak started, target={soak_seconds}s", flush=True)
    # Measure idle duration with the host's monotonic clock. The emulated
    # guest clock can run at a different rate under TCG.
    soak_start = time.monotonic()
    time.sleep(soak_seconds)
    host_idle_seconds = time.monotonic() - soak_start
    wait_frame(ch, work / "soak-end.ppm", opened, "Event Viewer banner missing after soak")
    send(ch, "esc", delay=0.6)
    wait_frame(ch, work / "soak-closed.ppm", baseline, "Desktop did not return after soak")
    launch(ch, "terminal")
    type_text(ch, "sh /var/log/gui-soak.sh\n")
    soak = wait_until(lambda: guest_read(disk, "gui-soak.txt"),
                      lambda s: "[LAST_CRASH]" in s, "GUI stopped responding during soak")

    samples = {"before": report_fields(before), "after": report_fields(after), "soak": report_fields(soak)}
    measurements = {"HostIdleSeconds": host_idle_seconds, **samples}
    print(json.dumps(measurements, indent=2), flush=True)
    (work / "memory.json").write_text(json.dumps(measurements, indent=2) + "\n")
    for name, value in (("gui-before", before), ("gui-after", after), ("gui-soak", soak), ("export", export)):
        (work / f"{name}.txt").write_text(value)
    validate_soak(host_idle_seconds, soak_seconds, samples)


def run(work, cycles, soak_seconds):
    disk = work / "system.img"
    serial = work / "serial.log"
    qmp = work / "qmp"
    inputs = {
        "/etc/zonderq/settings.conf": make_settings_cfg(boot_gui=False),
        "/var/log/start.sh": "\n".join((
            "diagnostics --debug on",
            "diagnostics --self-test > /var/log/stress.txt",
            "diagnostics --debug off",
            "dmesg -n 10 --category storage --level error > /var/log/events.txt",
            "sysinfo > /var/log/sysinfo.txt",
            "crashinfo > /var/log/crash.txt",
            "diagnostics /var/log/system-diag.txt",
            "gui",
        )) + "\n",
    }
    for name in ("gui-before", "gui-after", "gui-soak"):
        inputs[f"/var/log/{name}.sh"] = f"diagnostics /var/log/{name}.txt\n"

    create_fat32_mbr_disk(disk, 256, "ZONDERQDATA", extra_files=inputs, is_zonderqdata=True)
    command = [
        "qemu-system-x86_64", *kvm_args(), "-M", "q35", "-m", "768M", "-vga", "std",
        "-drive", f"file={ISO_PATH},if=none,id=cd0,format=raw,readonly=on",
        "-device", "ide-cd,drive=cd0,bootindex=0", "-boot", "d",
        "-device", "ich9-ahci,id=ahci0",
        "-drive", f"file={disk},if=none,id=hd0,format=raw,cache=directsync",
        "-device", "ide-hd,drive=hd0,bus=ahci0.0",
        "-display", "none", "-nic", "none", "-serial", f"file:{serial}",
        "-qmp", f"unix:{qmp},server=on,wait=off", "-no-reboot", "-no-shutdown",
    ]

    with (work / "qemu.stderr").open("w") as stderr:
        proc = subprocess.Popen(command, stderr=stderr)
        try:
            def boot_log():
                if proc.poll() is not None:
                    raise RuntimeError(f"QEMU exited during boot: {proc.returncode}")
                return serial.read_text(errors="replace") if serial.exists() else ""

            wait_until(boot_log, lambda s: "[Kernel] Calling Run()" in s, "Kernel boot timeout", 240)
            time.sleep(3)
            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
                conn.settimeout(20)
                conn.connect(str(qmp))
                with conn.makefile("rwb", buffering=0) as ch:
                    json.loads(ch.readline())
                    qmp_cmd(ch, {"execute": "qmp_capabilities"})
                    for line, delay in (("diagtest2026", 1.0), ("diagtest2026", 3.0),
                                        ("root", 1.0), ("diagtest2026", 3.0)):
                        type_text(ch, line + "\n")
                        time.sleep(delay)
                    type_text(ch, "sh /var/log/start.sh\n")
                    report = wait_until(lambda: guest_read(disk, "system-diag.txt"),
                                        lambda s: "[LAST_CRASH]" in s, "System report missing", 180)
                    assert "sample-" not in report and "ExceptionKind=InvalidOperation" in report
                    assert "[DRIVERS]" in report and "[NETWORK]" in report and "Cosmos 3.0.99" in report
                    stress = guest_read(disk, "stress.txt")
                    assert "DiagnosticsSelfTest=PASS" in stress and "Events=100000 Capacity=96" in stress
                    assert "[ERROR] [Storage]" in guest_read(disk, "events.txt")
                    assert "HResult=0x80131509" in guest_read(disk, "crash.txt")
                    assert "Cosmos SDK:" in guest_read(disk, "sysinfo.txt")
                    for name in ("stress", "sysinfo", "crash", "system-diag"):
                        (work / f"{name}.txt").write_text(guest_read(disk, f"{name}.txt"))
                    print(stress, flush=True)
                    desktop_test(ch, work, disk, cycles, soak_seconds)
        finally:
            proc.terminate()
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=10)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("work", type=Path)
    parser.add_argument("--cycles", type=int, default=30)
    parser.add_argument("--soak-seconds", type=int, default=900)
    args = parser.parse_args()
    args.work.mkdir()
    run(args.work, args.cycles, args.soak_seconds)
