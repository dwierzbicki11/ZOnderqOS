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
import re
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
    ap.add_argument("--elf", default=None, help="kernel ELF to boot (default: output-x64/ZonderqOS.elf), e.g. a baseline build")
    ap.add_argument("--nic", default="e1000e", help="QEMU NIC model, e.g. rtl8139 for the Realtek C+ driver")
    ap.add_argument("--search", default="raspberry pi 4", help="typed into the start page's search form ('' to skip)")
    ap.add_argument("--page-wait", type=float, default=110.0, help="seconds to wait per page (TLS under TCG is slow)")
    ap.add_argument("--stress", type=int, default=0,
                    help="memory test instead of the page tour: N rounds of loads, cancelled loads and "
                         "closing the window mid-load, then compare used memory with the start")
    ap.add_argument("--reload", type=int, default=0,
                    help="reload-hang test instead of the page tour: N F5 presses on --reload-url, "
                         "with a scroll probe and screenshots; reports completed [WEB_TIMING] lines")
    ap.add_argument("--reload-url", default="http://example.com/",
                    help="page used by --reload (a slow or large page shows cancels and relayouts better)")
    args = ap.parse_args()
    urls = args.url or DEFAULT_URLS

    if args.elf:
        gui.ELF = Path(args.elf).resolve()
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
        "-netdev", "user,id=n0", "-device", f"{args.nic},netdev=n0",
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

            if args.stress:
                stress(ch, out, shots, args)
                urls = []

            if args.reload:
                reload_storm(ch, out, shots, args)
                urls = []

            if args.search and not args.stress:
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
    serial_output = out / "serial.log"
    if serial.resolve() != serial_output.resolve():
        shutil.copyfile(serial, serial_output)
    report = {"screenshots": [str(s) for s in shots],
              "ip_configured": "Configured IP 10.0.2.15" in log,
              "kernel_exceptions": log.count("Unhandled exception")}
    if args.stress:
        report["memory"] = memory_report(log, out)
    if args.reload:
        report["reload"] = {
            "url": args.reload_url,
            "requested": args.reload,
            "web_timing_lines": log.count("[WEB_TIMING] " + args.reload_url),
            "gui_probe_shot": str(out / "reload_palette.png"),
            "note": "a completed load logs one [WEB_TIMING] line; the palette shot shows whether the GUI still reacts",
        }
    print(json.dumps(report, indent=2))


MEM_RE = re.compile(r"\[MEM_SAMPLE\] sec=(\d+) .*?used_mb=([\d.]+) .*?gc_heap_kb=(\d+).*?threads=(\d+)")


def mem_samples(log):
    return [(int(a), float(b), int(c) / 1024.0, int(d)) for a, b, c, d in MEM_RE.findall(log)]


def mark(out, name):
    """Records the time of a test phase, matched later against the memory samples."""
    with open(out / "phases.txt", "a") as f:
        f.write(f"{time.monotonic():.1f} {name}\n")


def memory_report(log, out):
    samples = mem_samples(log)
    if not samples:
        return {"error": "no MEM_SAMPLE lines in the serial log"}
    phases = [l.split(" ", 1) for l in (out / "phases.txt").read_text().splitlines()]
    t0 = float(phases[0][0])
    sec0 = samples[-1][0] - (time.monotonic() - t0)  # guest uptime at the first mark, roughly
    def at(t):
        sec = sec0 + (float(t) - t0)
        before = [s for s in samples if s[0] <= sec]
        return before[-1] if before else samples[0]
    rows = []
    for t, name in phases:
        s = at(t)
        rows.append({"phase": name, "guest_sec": s[0], "used_mb": s[1], "gc_heap_mb": round(s[2], 1), "threads": s[3]})
    gcs = [{"reason": r, "pause_ms": int(p), "live_mb": round(int(l) / 1024.0, 1), "heap_mb": round(int(h) / 1024.0, 1)}
           for r, p, l, h in re.findall(r"\[WEB_GC\] reason=(\w+) pause_ms=(\d+) live_kb=(\d+) heap_kb=(\d+)", log)]
    peak = max(samples, key=lambda s: s[1])
    return {"phases": rows, "browser_gc": gcs, "peak_used_mb": peak[1], "peak_sec": peak[0],
            "last": {"sec": samples[-1][0], "used_mb": samples[-1][1], "gc_heap_mb": round(samples[-1][2], 1),
                     "threads": samples[-1][3]}}


def go(ch, url, wait):
    gui.send_keys(ch, "ctrl", "l", delay=0.6)
    type_text(ch, url)
    gui.send_keys(ch, "ret", delay=1.0)
    time.sleep(wait)


def open_browser(ch):
    gui.send_keys(ch, "alt", "spc", delay=1.5)
    type_text(ch, "web")
    time.sleep(0.8)
    gui.send_keys(ch, "ret", delay=4.0)


def reload_storm(ch, out, shots, args):
    """Repeated F5 on one page while probing the GUI. A hang shows up as a frozen
    screenshot and as fewer [WEB_TIMING] lines than requested reloads."""
    mark(out, "reload start")
    go(ch, args.reload_url, args.page_wait)
    shots.append(capture(ch, out, "reload_page0"))
    for i in range(args.reload):
        gui.send_keys(ch, "f5", delay=0.25)
        time.sleep(3.0)
        # Scroll probe: these keys only work when the GUI thread is alive.
        gui.send_keys(ch, "pgdn", delay=0.3)
        gui.send_keys(ch, "home", delay=0.3)
        if (i + 1) % 5 == 0 or i == args.reload - 1:
            shots.append(capture(ch, out, f"reload_after{i + 1}"))
    # Let the last load finish, then check that the command palette still opens.
    time.sleep(min(args.page_wait, 90))
    gui.send_keys(ch, "alt", "spc", delay=1.5)
    shots.append(capture(ch, out, "reload_palette"))
    gui.send_keys(ch, "esc", delay=0.5)
    mark(out, "reload done")


def stress(ch, out, shots, args):
    """Loads, cancels and closes, then waits idle so the GC settles before the last sample."""
    mark(out, "browser open (start)")
    for r in range(args.stress):
        # Ordinary navigation over pages of different sizes (Back/Forward kept in memory).
        go(ch, "news.ycombinator.com", 25)
        go(ch, "https://en.wikipedia.org/wiki/Memory", 60)
        go(ch, "http://example.com/", 12)
        gui.send_keys(ch, "alt", "left", delay=3.0)     # back to Wikipedia from the cache
        # Rapid typing of new addresses: each Enter must cancel the load before it.
        for u in ("https://en.wikipedia.org/wiki/Linux", "https://en.wikipedia.org/wiki/Kernel",
                  "https://en.wikipedia.org/wiki/Poland", "news.ycombinator.com"):
            go(ch, u, 1.5)
        time.sleep(30)
        mark(out, f"round {r + 1}: after loads and cancels")
        shots.append(capture(ch, out, f"stress_round{r + 1}"))
        # Close the window while a big page is loading, then open a new one.
        go(ch, "https://en.wikipedia.org/wiki/Europe", 3)
        gui.send_keys(ch, "alt", "f4", delay=3.0)
        mark(out, f"round {r + 1}: closed mid-load")
        time.sleep(40)  # a cancelled load ends at its next read
        open_browser(ch)
    gui.send_keys(ch, "alt", "f4", delay=3.0)
    time.sleep(60)
    mark(out, "browser closed, idle 60 s")
    shots.append(capture(ch, out, "stress_end"))


if __name__ == "__main__":
    main()
