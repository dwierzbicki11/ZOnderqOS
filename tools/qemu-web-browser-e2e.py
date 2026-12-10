#!/usr/bin/env python3
"""
ZonderqOS Web Browser end-to-end test in QEMU (OVMF, real Limine, e1000e on
QEMU user networking, so the guest reaches the real internet through the host).

  python3 tools/qemu-web-browser-e2e.py [--out DIR] [--url URL ...]

Boots output-x64/ZonderqOS.elf from a disposable disk image, completes the
first-boot setup and login (tools/qmp-gui-login.py), opens the browser from the
command palette (Alt+Space, "web", Enter), loads each URL through the address
bar (Ctrl+L) and saves a screenshot per page. Only disposable images in a temp
directory are used; no physical disk is touched.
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
_spec = importlib.util.spec_from_file_location("gui_audit", ROOT / "tools/qemu-gui-redesign-audit.py")
gui = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(gui)

DEFAULT_URLS = [
    "http://example.com/",
    "https://en.m.wikipedia.org/wiki/Poland",
    "https://pl.m.wikipedia.org/wiki/Polska",
]

SHIFTED = {":": "semicolon", "?": "slash", "_": "minus", "&": "7", "%": "5", "~": "grave_accent", "+": "equal"}
PLAIN = {" ": "spc", "/": "slash", ".": "dot", "-": "minus", "=": "equal", ";": "semicolon", ",": "comma", "#": None}


def key_for(c):
    if c.isascii() and c.isalpha():
        return ("shift", c.lower()) if c.isupper() else (c,)
    if c.isdigit():
        return (c,)
    if c in SHIFTED:
        return ("shift", SHIFTED[c])
    if c == "#":
        return ("shift", "3")
    if c in PLAIN:
        return (PLAIN[c],)
    raise ValueError("no key for %r" % c)


def capture(ch, out, name):
    """Screendump to out/<name>.png (the audit's capture_png writes into docs/)."""
    from PIL import Image
    ppm = out / f"{name}.ppm"
    gui.qmp_cmd(ch, {"execute": "screendump", "arguments": {"filename": str(ppm)}})
    png = out / f"{name}.png"
    with Image.open(ppm) as im:
        im.save(png, format="PNG")
    ppm.unlink()
    print(f"  [SHOT] {png}", flush=True)
    return str(png)


def type_text(ch, text):
    for c in text:
        gui.send_keys(ch, *key_for(c), delay=0.16)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=None, help="directory for screenshots (default: a temp dir)")
    ap.add_argument("--url", action="append", default=None)
    ap.add_argument("--resolution", default="1280x800")
    ap.add_argument("--search", default="raspberry pi 4", help="typed into the start page's search form ('' to skip)")
    ap.add_argument("--page-wait", type=float, default=110.0, help="seconds to wait per page (TLS under TCG is slow)")
    args = ap.parse_args()
    urls = args.url or DEFAULT_URLS

    if not gui.ELF.exists():
        sys.exit("missing output-x64/ZonderqOS.elf: run tools/build-cosmos-x64.sh first")

    tmp = Path(tempfile.mkdtemp(prefix="zq-web-e2e-"))
    out = Path(args.out) if args.out else tmp
    out.mkdir(parents=True, exist_ok=True)
    xres, yres = [int(v) for v in args.resolution.split("x")]
    disk = gui.build_ovmf_disk(tmp, args.resolution, "web")
    serial = tmp / "serial.log"
    qmp = tmp / "qmp.sock"
    vars_fd = tmp / "OVMF_VARS.fd"
    shutil.copyfile("/usr/share/OVMF/OVMF_VARS_4M.fd", vars_fd)

    cmd = [
        "qemu-system-x86_64", "-M", "q35", "-accel", "tcg", "-cpu", "Nehalem,+rdrand,+rdseed",
        "-smp", "1", "-m", "2048M", "-vga", "none",
        "-device", f"VGA,edid=on,xres={xres},yres={yres}",
        "-drive", "if=pflash,format=raw,readonly=on,file=/usr/share/OVMF/OVMF_CODE_4M.fd",
        "-drive", f"if=pflash,format=raw,file={vars_fd}",
        "-device", "qemu-xhci,id=xhci", "-device", "usb-kbd,bus=xhci.0", "-device", "usb-tablet,bus=xhci.0",
        "-device", "ich9-ahci,id=ahci0",
        "-drive", f"file={disk},if=none,id=ahcidisk0,format=raw,cache=directsync",
        "-device", "ide-hd,drive=ahcidisk0,bus=ahci0.0",
        "-netdev", "user,id=n0", "-device", "e1000e,netdev=n0",
        "-display", "none", "-monitor", "none",
        "-serial", f"file:{serial}",
        "-qmp", f"unix:{qmp},server=on,wait=off",
        "-no-reboot",
    ]
    proc = subprocess.Popen(cmd)
    shots = []
    try:
        t0 = time.time()
        while time.time() - t0 < 120:
            if proc.poll() is not None:
                sys.exit("QEMU exited early: " + serial.read_text(errors="ignore")[-800:])
            if serial.exists() and "[Kernel] Calling Run()" in serial.read_text(errors="ignore"):
                break
            time.sleep(0.5)
        time.sleep(4.0)
        subprocess.run(["python3", str(ROOT / "tools/qmp-gui-login.py"), str(qmp), "first"], check=True)
        time.sleep(20.0)  # desktop, welcome window, DHCP

        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
            conn.settimeout(30)
            conn.connect(str(qmp))
            ch = conn.makefile("rwb", buffering=0)
            json.loads(ch.readline())
            gui.qmp_cmd(ch, {"execute": "qmp_capabilities"})

            gui.send_keys(ch, "esc", delay=1.5)          # close Welcome
            gui.send_keys(ch, "alt", "spc", delay=1.5)   # command palette (Alt+Space)
            type_text(ch, "web")
            time.sleep(0.8)
            gui.send_keys(ch, "ret", delay=4.0)
            shots.append(capture(ch, out, "web_home"))

            if args.search:
                # The start page's search form: Tab focuses its field, Enter sends it.
                gui.send_keys(ch, "tab", delay=0.6)
                type_text(ch, args.search)
                shots.append(capture(ch, out, "web_search_typed"))
                gui.send_keys(ch, "ret", delay=1.0)
                time.sleep(args.page_wait)
                shots.append(capture(ch, out, "web_search_results"))

            for i, url in enumerate(urls):
                gui.send_keys(ch, "ctrl", "l", delay=0.6)
                type_text(ch, url)
                gui.send_keys(ch, "ret", delay=1.0)
                time.sleep(args.page_wait)
                shots.append(capture(ch, out, f"web_page{i + 1}"))
                gui.send_keys(ch, "pgdn", delay=2.0)
                shots.append(capture(ch, out, f"web_page{i + 1}_scrolled"))
    finally:
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()

    log = serial.read_text(errors="ignore")
    shutil.copyfile(serial, out / "serial.log")
    print(json.dumps({"screenshots": [str(s) for s in shots],
                      "ip_configured": "Configured IP 10.0.2.15" in log,
                      "kernel_exceptions": log.count("Unhandled exception")}, indent=2))


if __name__ == "__main__":
    main()
