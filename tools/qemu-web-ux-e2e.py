#!/usr/bin/env python3
"""
ZonderqOS Web Browser usability test in QEMU: tabs, bookmarks, downloads, find in page.

  zqemu python3 tools/qemu-web-ux-e2e.py --out DIR [--nic e1000e] [--wait 20]

Starts a small HTTP server on the host (0.0.0.0:--port; the guest reaches it at 10.0.2.2),
boots output-x64/ZonderqOS.elf, opens the browser and drives it with keys through QMP,
saving a screenshot after each step. The server and QEMU are stopped at the end.
"""
import argparse
import importlib.util
import json
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
_spec = importlib.util.spec_from_file_location("gui_audit", ROOT / "tools/qemu-gui-redesign-audit.py")
gui = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(gui)
_spec2 = importlib.util.spec_from_file_location("web_e2e", ROOT / "tools/qemu-web-browser-e2e.py")
web = importlib.util.module_from_spec(_spec2)
_spec2.loader.exec_module(web)

SHIFTED_EXTRA = {}


def page(title, body):
    return ("<html><head><title>%s</title></head><body><h1>%s</h1>%s</body></html>" % (title, title, body)).encode()


def index_html():
    parts = ["<p>Links: <a href=\"/page2.html\">second page</a>, <a href=\"/big.bin\">big file</a>, "
             "<a href=\"/dl/evil.bin\">evil file</a>, <a href=\"/slow.bin\">slow file</a>.</p>"]
    for i in range(80):
        word = "needle" if i % 9 == 4 else "hay"
        parts.append("<p>Paragraph %d: some %s text to fill the page so that it scrolls well beyond one screen.</p>" % (i, word))
    return page("UX Test One", "".join(parts))


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *a):
        pass

    def send(self, ctype, data):
        self.send_response(200)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        p = self.path.split("?")[0]
        try:
            if p in ("/", "/index.html"):
                self.send("text/html; charset=utf-8", index_html())
            elif p == "/page2.html":
                self.send("text/html; charset=utf-8", page("UX Test Two", "<p>This is the second tab's page. needle needle.</p>"))
            elif p == "/slow.html":
                time.sleep(25)
                self.send("text/html; charset=utf-8", page("Slow page arrived", "<p>This page took 25 seconds.</p>"))
            elif p == "/report.pdf":
                self.send("application/pdf", b"%PDF-1.4\n" + bytes(range(256)) * 80)
            elif p == "/big.bin":
                self.send("application/octet-stream", bytes((i * 7) & 255 for i in range(5 * 1024 * 1024)))
            elif p.startswith("/dl/"):
                self.send("application/octet-stream", bytes(range(256)) * 400)
            elif p == "/huge.bin":
                self.send_response(200)
                self.send_header("Content-Type", "application/octet-stream")
                self.send_header("Content-Length", str(40 * 1024 * 1024))
                self.end_headers()
                time.sleep(1)
            elif p == "/slow.bin":
                total = 8 * 1024 * 1024
                self.send_response(200)
                self.send_header("Content-Type", "application/octet-stream")
                self.send_header("Content-Length", str(total))
                self.end_headers()
                chunk = b"x" * 65536
                for _ in range(total // 65536):
                    self.wfile.write(chunk)
                    time.sleep(0.4)
            else:
                self.send_response(404)
                self.send_header("Content-Length", "0")
                self.end_headers()
        except (BrokenPipeError, ConnectionResetError):
            pass


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True)
    ap.add_argument("--nic", default="e1000e")
    ap.add_argument("--port", type=int, default=8765)
    ap.add_argument("--wait", type=float, default=20.0, help="seconds to wait for a local page")
    ap.add_argument("--resolution", default="1280x800")
    ap.add_argument("--elf", default=None)
    args = ap.parse_args()
    if args.elf:
        gui.ELF = Path(args.elf).resolve()
    if not gui.ELF.exists():
        sys.exit("missing output-x64/ZonderqOS.elf: run zbuild first")

    srv = ThreadingHTTPServer(("0.0.0.0", args.port), Handler)
    srv.daemon_threads = True
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    base = "http://10.0.2.2:%d" % args.port

    tmp = Path(tempfile.mkdtemp(prefix="zq-web-ux-"))
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    xres, yres = [int(v) for v in args.resolution.split("x")]
    disk = gui.build_ovmf_disk(tmp, args.resolution, "webux")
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

    def shot(ch, name):
        shots.append(web.capture(ch, out, name))

    def go(ch, url, wait=None):
        gui.send_keys(ch, "ctrl", "l", delay=0.6)
        web.type_text(ch, url)
        gui.send_keys(ch, "ret", delay=1.0)
        time.sleep(args.wait if wait is None else wait)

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
        time.sleep(20.0)
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
            conn.settimeout(60)
            conn.connect(str(qmp))
            ch = conn.makefile("rwb", buffering=0)
            json.loads(ch.readline())
            gui.qmp_cmd(ch, {"execute": "qmp_capabilities"})
            gui.send_keys(ch, "esc", delay=1.5)
            web.open_browser(ch)
            shot(ch, "01_home")

            # --- tabs ---
            go(ch, base + "/index.html")
            gui.send_keys(ch, "pgdn", delay=1.5)
            gui.send_keys(ch, "pgdn", delay=1.5)
            shot(ch, "02_tab1_scrolled")
            gui.send_keys(ch, "ctrl", "t", delay=2.0)
            shot(ch, "03_new_tab")
            go(ch, base + "/page2.html")
            shot(ch, "04_tab2_loaded")
            gui.send_keys(ch, "ctrl", "tab", delay=2.0)
            shot(ch, "05_back_to_tab1_scroll_kept")
            # background load: start a slow page in tab 1, switch to tab 2 while it loads
            go(ch, base + "/slow.html", wait=2.0)
            gui.send_keys(ch, "ctrl", "tab", delay=2.0)
            gui.send_keys(ch, "pgdn", delay=1.0)
            shot(ch, "06_tab2_usable_while_tab1_loads")
            time.sleep(35)
            shot(ch, "07_tab1_finished_in_background")
            gui.send_keys(ch, "ctrl", "tab", delay=2.0)
            shot(ch, "08_tab1_shows_slow_page")
            gui.send_keys(ch, "ctrl", "t", delay=1.5)
            gui.send_keys(ch, "ctrl", "t", delay=1.5)
            shot(ch, "09_four_tabs")
            gui.send_keys(ch, "ctrl", "w", delay=2.0)
            gui.send_keys(ch, "ctrl", "w", delay=2.0)
            shot(ch, "10_after_closing_two")

            # --- find in page ---
            go(ch, base + "/index.html")
            gui.send_keys(ch, "ctrl", "f", delay=1.0)
            web.type_text(ch, "needle")
            time.sleep(2.0)
            shot(ch, "11_find_needle")
            gui.send_keys(ch, "ret", delay=1.5)
            shot(ch, "12_find_next")
            gui.send_keys(ch, "shift", "ret", delay=1.5) if False else None
            gui.send_keys(ch, "esc", delay=1.5)
            shot(ch, "13_find_closed")

            # --- bookmarks ---
            gui.send_keys(ch, "ctrl", "d", delay=2.0)
            shot(ch, "14_bookmarked")
            go(ch, base + "/page2.html", wait=10)
            gui.send_keys(ch, "ctrl", "d", delay=2.0)
            gui.send_keys(ch, "ctrl", "b", delay=2.0)
            shot(ch, "15_bookmark_list_two")
            gui.send_keys(ch, "esc", delay=1.0)
            # close the browser and open it again: the bookmarks come from the file
            gui.send_keys(ch, "alt", "f4", delay=3.0)
            time.sleep(5)
            web.open_browser(ch)
            gui.send_keys(ch, "ctrl", "b", delay=2.0)
            shot(ch, "16_bookmarks_after_reopen")
            gui.send_keys(ch, "down", delay=0.5)
            gui.send_keys(ch, "ret", delay=1.0)
            time.sleep(args.wait)
            shot(ch, "17_bookmark_opened")

            # --- downloads ---
            go(ch, base + "/report.pdf", wait=args.wait)
            shot(ch, "18_download_pdf")
            go(ch, base + "/dl/..%2F..%2Fevil%20name.bin", wait=args.wait)
            go(ch, base + "/dl/..%2F..%2Fevil%20name.bin", wait=args.wait)
            shot(ch, "19_download_same_name_numbered")
            go(ch, base + "/big.bin", wait=args.wait * 2)
            shot(ch, "20_download_5mb_streamed")
            go(ch, base + "/huge.bin", wait=args.wait)
            shot(ch, "21_download_over_32mb_refused")
            go(ch, base + "/slow.bin", wait=8)
            gui.send_keys(ch, "ctrl", "j", delay=0.5) if False else None
            shot(ch, "22_download_in_progress")
            # the panel is open: select the slow one (last row) and cancel it
            for _ in range(10):
                gui.send_keys(ch, "down", delay=0.2)
            gui.send_keys(ch, "delete", delay=2.0)
            shot(ch, "23_download_cancelled")
            time.sleep(15)
            shot(ch, "24_downloads_final")
    finally:
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()
        srv.shutdown()
    log = serial.read_text(errors="ignore")
    shutil.copyfile(serial, out / "serial.log")
    print(json.dumps({"screenshots": [str(s) for s in shots],
                      "ip_configured": "Configured IP 10.0.2.15" in log,
                      "kernel_exceptions": log.count("Unhandled exception")}, indent=2))


if __name__ == "__main__":
    main()
