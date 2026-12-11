#!/usr/bin/env python3
"""
ZonderqOS mouse-wheel end-to-end test in QEMU (OVMF + Limine, TCG).

  python3 tools/qemu-scroll-e2e.py --pointer ps2|usb-mouse [--out DIR] [--scenario NAME ...]

Boots output-x64/ZonderqOS.elf from a disposable disk image, logs in, then injects
wheel events over QMP (input-send-event btn wheel-up / wheel-down) into the
chosen pointer and compares screenshots before/after in each app:
  terminal (scrollback), files (file manager list), browser (long local page),
  log (system log tool), notepad (text).
--pointer ps2        QEMU's default i8042 PS/2 mouse (no USB pointer attached)
--pointer usb-mouse  a usb-mouse on the xHCI (HID boot protocol, 4-byte reports)
The long page is served from --serve-dir by this script on 0.0.0.0:--port
(the guest reaches it as http://10.0.2.2:PORT/long.html).
Only disposable images in a temp directory are used.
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
import threading
import http.server
import functools
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
_spec = importlib.util.spec_from_file_location("gui_audit", ROOT / "tools/qemu-gui-redesign-audit.py")
gui = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(gui)

PLAIN = {" ": "spc", "/": "slash", ".": "dot", "-": "minus", "=": "equal", ";": "semicolon", ",": "comma"}
SHIFTED = {":": "semicolon", "_": "minus", "?": "slash", ">": "dot"}


def key_for(c):
    if c.isascii() and c.isalpha():
        return ("shift", c.lower()) if c.isupper() else (c,)
    if c.isdigit():
        return (c,)
    if c in SHIFTED:
        return ("shift", SHIFTED[c])
    return (PLAIN[c],)


def type_text(ch, text, delay=0.16):
    for c in text:
        gui.send_keys(ch, *key_for(c), delay=delay)


def shot(ch, out, name):
    from PIL import Image
    ppm = out / f"{name}.ppm"
    gui.qmp_cmd(ch, {"execute": "screendump", "arguments": {"filename": str(ppm)}})
    png = out / f"{name}.png"
    with Image.open(ppm) as im:
        im.convert("RGB").save(png, format="PNG")
    ppm.unlink()
    return png


def diff_ratio(a, b, box=None):
    """Fraction of pixels (inside box, default whole screen minus the taskbar) that differ."""
    from PIL import Image, ImageChops
    with Image.open(a) as ia, Image.open(b) as ib:
        if box:
            ia = ia.crop(box)
            ib = ib.crop(box)
        d = ImageChops.difference(ia.convert("L"), ib.convert("L")).point(lambda v: 255 if v > 24 else 0)
        h = d.histogram()
        return h[255] / float(d.size[0] * d.size[1])


def wheel(ch, notches, direction, gap=0.25):
    """notches clicks of the wheel; direction 'down' or 'up' (QEMU wheel-down = toward the user)."""
    btn = "wheel-down" if direction == "down" else "wheel-up"
    for _ in range(notches):
        gui.qmp_cmd(ch, {"execute": "input-send-event", "arguments": {"events": [
            {"type": "btn", "data": {"down": True, "button": btn}}]}})
        gui.qmp_cmd(ch, {"execute": "input-send-event", "arguments": {"events": [
            {"type": "btn", "data": {"down": False, "button": btn}}]}})
        time.sleep(gap)


def burst(ch, n, direction):
    """n wheel clicks injected with no pause (stress for coalescing/clamping)."""
    wheel(ch, n, direction, gap=0.0)


def move(ch, dx, dy):
    ev = []
    if dx:
        ev.append({"type": "rel", "data": {"axis": "x", "value": dx}})
    if dy:
        ev.append({"type": "rel", "data": {"axis": "y", "value": dy}})
    if ev:
        gui.qmp_cmd(ch, {"execute": "input-send-event", "arguments": {"events": ev}})
    time.sleep(0.3)


def open_app(ch, query, wait=4.0):
    gui.send_keys(ch, "alt", "spc", delay=1.5)
    type_text(ch, query)
    time.sleep(0.8)
    gui.send_keys(ch, "ret", delay=wait)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pointer", choices=["ps2", "usb-mouse"], default="ps2")
    ap.add_argument("--out", default=None)
    ap.add_argument("--resolution", default="1280x800")
    ap.add_argument("--scenario", action="append", default=None,
                    help="terminal files browser log notepad burst (default: all)")
    ap.add_argument("--port", type=int, default=8020)
    ap.add_argument("--serve-dir", default=None)
    args = ap.parse_args()
    scenarios = args.scenario or ["terminal", "files", "log", "notepad", "burst", "browser"]

    if not gui.ELF.exists():
        sys.exit("missing output-x64/ZonderqOS.elf: run tools/build-cosmos-x64.sh first")

    tmp = Path(tempfile.mkdtemp(prefix="zq-scroll-e2e-"))
    out = Path(args.out) if args.out else tmp
    out.mkdir(parents=True, exist_ok=True)

    serve_dir = Path(args.serve_dir) if args.serve_dir else tmp / "www"
    serve_dir.mkdir(parents=True, exist_ok=True)
    long_page = serve_dir / "long.html"
    if not long_page.exists():
        rows = "\n".join(f"<p>Line {i:03d}: the quick brown fox jumps over the lazy dog.</p>" for i in range(1, 161))
        long_page.write_text("<html><head><title>Scroll test</title></head><body><h1>Scroll test</h1>\n" + rows + "\n</body></html>")
    handler = functools.partial(http.server.SimpleHTTPRequestHandler, directory=str(serve_dir))
    handler.log_message = lambda *a, **k: None
    httpd = http.server.ThreadingHTTPServer(("0.0.0.0", args.port), handler)
    threading.Thread(target=httpd.serve_forever, daemon=True).start()

    xres, yres = [int(v) for v in args.resolution.split("x")]
    disk = gui.build_ovmf_disk(tmp, args.resolution, "scroll")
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
        "-device", "qemu-xhci,id=xhci", "-device", "usb-kbd,bus=xhci.0",
    ]
    if args.pointer == "usb-mouse":
        cmd += ["-device", "usb-mouse,bus=xhci.0"]
    cmd += [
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
    results = {}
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
        time.sleep(75.0)  # TCG: first-boot setup, desktop, welcome window

        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
            conn.settimeout(60)
            conn.connect(str(qmp))
            ch = conn.makefile("rwb", buffering=0)
            json.loads(ch.readline())
            gui.qmp_cmd(ch, {"execute": "qmp_capabilities"})
            gui.send_keys(ch, "esc", delay=1.5)  # close Welcome
            shots.append(str(shot(ch, out, "00_desktop")))
            # Park the cursor in the middle of the screen: windows open around there.
            move(ch, -40, -40)
            move(ch, 40, 40)

            def compare(name, before, after, label):
                r = diff_ratio(before, after, (0, 0, xres, yres - 60))
                results[name + ":" + label] = round(r, 4)
                print(f"  [{name}] {label}: changed pixels {r * 100:.2f}%", flush=True)
                return r

            if "terminal" in scenarios:
                open_app(ch, "term")
                for _ in range(4):
                    type_text(ch, "help")
                    gui.send_keys(ch, "ret", delay=1.2)
                a = shot(ch, out, "terminal_1_filled")
                wheel(ch, 6, "up")
                b = shot(ch, out, "terminal_2_wheel_up")
                wheel(ch, 6, "down")
                c = shot(ch, out, "terminal_3_wheel_down")
                shots += [str(a), str(b), str(c)]
                compare("terminal", a, b, "up vs filled (expect >0)")
                compare("terminal", a, c, "down vs filled (expect ~0)")
                gui.send_keys(ch, "alt", "f4", delay=2.0)

            if "files" in scenarios:
                # Many entries in "/" so the file view needs scrolling (created from the terminal).
                open_app(ch, "term")
                for i in range(1, 31):
                    type_text(ch, f"touch a{i:02d}", delay=0.1)
                    gui.send_keys(ch, "ret", delay=0.5)
                open_app(ch, "file")
                a = shot(ch, out, "files_1_open")
                wheel(ch, 4, "down")
                b = shot(ch, out, "files_2_wheel_down")
                wheel(ch, 4, "up")
                c = shot(ch, out, "files_3_wheel_up")
                shots += [str(a), str(b), str(c)]
                compare("files", a, b, "down vs open")
                compare("files", a, c, "up vs open (expect ~0)")
                gui.send_keys(ch, "alt", "f4", delay=2.0)
                gui.send_keys(ch, "alt", "f4", delay=2.0)  # the helper terminal

            if "log" in scenarios:
                open_app(ch, "log")
                a = shot(ch, out, "log_1_open")
                wheel(ch, 4, "up")
                b = shot(ch, out, "log_2_wheel_up")
                shots += [str(a), str(b)]
                compare("log", a, b, "up vs open")
                gui.send_keys(ch, "alt", "f4", delay=2.0)

            if "notepad" in scenarios:
                open_app(ch, "notepad")
                for i in range(40):
                    type_text(ch, "line", delay=0.1)
                    gui.send_keys(ch, "ret", delay=0.15)
                a = shot(ch, out, "notepad_1_typed")
                wheel(ch, 5, "up")
                b = shot(ch, out, "notepad_2_wheel_up")
                shots += [str(a), str(b)]
                compare("notepad", a, b, "up vs typed")
                gui.send_keys(ch, "alt", "f4", delay=2.0)
                gui.send_keys(ch, "tab", delay=1.0)  # Don't-save prompt, if any (best effort)

            if "burst" in scenarios:
                # 120 clicks with no pause in the terminal; the desktop must stay responsive.
                open_app(ch, "term")
                for _ in range(4):
                    type_text(ch, "help")
                    gui.send_keys(ch, "ret", delay=1.2)
                a = shot(ch, out, "burst_1_before")
                burst(ch, 120, "up")
                time.sleep(2.0)
                b = shot(ch, out, "burst_2_after_120_up")
                move(ch, 30, 0)
                c = shot(ch, out, "burst_3_pointer_moved")
                shots += [str(a), str(b), str(c)]
                compare("burst", a, b, "after burst")
                compare("burst", b, c, "after pointer move (cursor only)")
                gui.send_keys(ch, "alt", "f4", delay=2.0)

            if "browser" in scenarios:
                open_app(ch, "web")
                gui.send_keys(ch, "ctrl", "l", delay=0.6)
                type_text(ch, f"http://10.0.2.2:{args.port}/long.html")
                gui.send_keys(ch, "ret", delay=1.0)
                time.sleep(30)
                a = shot(ch, out, "browser_1_loaded")
                wheel(ch, 5, "down")
                time.sleep(1.0)
                b = shot(ch, out, "browser_2_wheel_down")
                wheel(ch, 5, "up")
                time.sleep(1.0)
                c = shot(ch, out, "browser_3_wheel_up")
                shots += [str(a), str(b), str(c)]
                compare("browser", a, b, "down vs loaded (expect >0)")
                compare("browser", a, c, "up vs loaded (expect ~0)")
    finally:
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()
        httpd.shutdown()

    log = serial.read_text(errors="ignore")
    shutil.copyfile(serial, out / "serial.log")
    report = {
        "pointer": args.pointer,
        "out": str(out),
        "diffs": results,
        "mouse_log": [l for l in log.splitlines() if "ouse" in l or "ps2" in l.lower()][:12],
        "kernel_exceptions": log.count("Unhandled exception"),
    }
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    main()
