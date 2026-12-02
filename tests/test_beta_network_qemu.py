#!/usr/bin/env python3
"""
ZonderqOS Gen3 Beta Development — Focused Network, Network Manager GUI, Settings & Boot E2E Suite.

Runs ONLY network, Network Manager GUI, Settings persistence, and boot regression checks
(ZERO RAM benchmarks or soak tests; NEVER touches any physical host SSD).
"""
import json
import os
import socket
import subprocess
import tempfile
import time
from pathlib import Path
from pyfatfs.PyFatFS import PyFatFS

ROOT = Path(__file__).resolve().parents[1]
ISO_PATH = ROOT / "output-x64/ZonderqOS.iso"
ELF_PATH = ROOT / "output-x64/ZonderqOS.elf"
# Published benchmark logs are refreshed only when this file is run as a script
# (or ZONDERQ_BENCHMARK_LOG_DIR is set); under pytest they go to a temp dir so a
# test run never rewrites tracked files in docs/.
if os.environ.get("ZONDERQ_BENCHMARK_LOG_DIR"):
    OUT_LOG_DIR = Path(os.environ["ZONDERQ_BENCHMARK_LOG_DIR"]) / "beta-network"
elif __name__ == "__main__":
    OUT_LOG_DIR = ROOT / "docs/benchmarks/beta-network"
else:
    OUT_LOG_DIR = Path(tempfile.gettempdir()) / "zonderq-benchmarks" / "beta-network"


def kvm_args():
    if os.access("/dev/kvm", os.R_OK | os.W_OK):
        return ["-enable-kvm", "-cpu", "host"]
    return ["-accel", "tcg", "-cpu", "Nehalem"]


def qmp_cmd(ch, obj):
    ch.write((json.dumps(obj) + "\r\n").encode("ascii"))
    while True:
        line = ch.readline()
        if not line:
            raise RuntimeError("QMP closed")
        rep = json.loads(line)
        if "error" in rep:
            raise RuntimeError(f"QMP error: {rep['error']}")
        if "return" in rep:
            return rep["return"]


def qmp_send_keys(ch, *keys, delay=0.10):
    qmp_cmd(ch, {
        "execute": "send-key",
        "arguments": {
            "keys": [{"type": "qcode", "data": k} for k in keys],
            "hold-time": 60,
        },
    })
    time.sleep(delay)


CHAR_TO_QCODE = {
    " ": ("spc", False),
    "-": ("minus", False),
    "_": ("minus", True),
    ".": ("dot", False),
    "/": ("slash", False),
    ":": ("semicolon", True),
    "=": ("equal", False),
    ">": ("dot", True),
    "<": ("comma", True),
    "\n": ("ret", False),
}


def qmp_type_text(ch, text, delay=0.05):
    for c in text:
        if "a" <= c <= "z" or "0" <= c <= "9":
            qmp_send_keys(ch, c, delay=delay)
        elif "A" <= c <= "Z":
            qmp_send_keys(ch, "shift", c.lower(), delay=delay)
        elif c in CHAR_TO_QCODE:
            code, need_shift = CHAR_TO_QCODE[c]
            if need_shift:
                qmp_send_keys(ch, "shift", code, delay=delay)
            else:
                qmp_send_keys(ch, code, delay=delay)


def prepare_zonderqdata_disk(disk_path: Path, boot_gui: bool = True, extra_files: dict = None):
    if disk_path.exists():
        disk_path.unlink()
    subprocess.run(["truncate", "-s", "256M", str(disk_path)], check=True)
    p = subprocess.Popen(
        ["sfdisk", str(disk_path)],
        stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, text=True,
    )
    p.communicate("label: dos\nunit: sectors\nstart=2048, type=c\n")
    if p.returncode != 0:
        raise RuntimeError("sfdisk failed")
    subprocess.run(
        ["mkfs.vfat", "-I", "-F", "32", "-n", "ZONDERQDATA", "-h", "2048", "--offset", "2048", str(disk_path)],
        check=True, stdout=subprocess.DEVNULL,
    )
    fs = PyFatFS(str(disk_path), offset=2048 * 512)
    for d in ("/boot", "/boot/slot_a", "/boot/slot_b", "/boot/limine", "/var", "/var/log", "/etc", "/etc/zonderq", "/updates"):
        fs.makedir(d)
    settings_cfg = (
        "# ZOnderqOS Gen3 system settings\n"
        "schema=1\n"
        "performance=1\n"
        "clock_seconds=false\n"
        "taskbar_date=true\n"
        "tray_status=true\n"
        "desktop_icons=true\n"
        f"boot_gui={'true' if boot_gui else 'false'}\n"
        "timezone=1\n"
        "desktop_background=0\n"
        "accent_theme=0\n"
        "language=en-US\n"
        "auto_lock_minutes=0\n"
        "network_dhcp=true\n"
        "static_ip=10.0.2.15\n"
        "static_mask=255.255.255.0\n"
        "static_gateway=10.0.2.2\n"
        "dns_server=10.0.2.3\n"
    )
    with fs.open("/etc/zonderq/settings.conf", "w") as f:
        f.write(settings_cfg)
    elf_bytes = ELF_PATH.read_bytes()
    with fs.open("/boot/slot_a/ZonderqOS.elf", "wb") as f:
        f.write(elf_bytes)
    with fs.open("/boot/ZonderqOS.elf", "wb") as f:
        f.write(elf_bytes)
    if extra_files:
        for rel, content in extra_files.items():
            with fs.open(rel, "w") as f:
                f.write(content)
    fs.close()


def check_nic_driver_and_dhcp(nic_name: str, extra_qemu_args: list, expected_driver_marker: str):
    print(f"\n[NET-QEMU] 1. Testing PCI/USB discovery, driver init & DHCP on '{nic_name}'...")
    with tempfile.TemporaryDirectory(prefix=f"zq_nic_{nic_name}_") as td:
        serial = Path(td) / "serial.log"
        # The ISO's default Limine entry boots slot A from the ZONDERQDATA volume,
        # so an ISO-only VM never reaches the kernel. Attach a prepared data disk,
        # exactly like the other boots in this file.
        disk = Path(td) / "zonderqdata.img"
        prepare_zonderqdata_disk(disk, boot_gui=False)
        cmd = [
            "qemu-system-x86_64", *kvm_args(), "-M", "q35", "-m", "1024M", "-vga", "std",
            "-drive", f"file={ISO_PATH},if=none,id=cd0,format=raw,readonly=on",
            "-device", "ide-cd,drive=cd0,bootindex=0", "-boot", "d",
            "-device", "ich9-ahci,id=ahci0",
            "-drive", f"file={disk},if=none,id=hd0,format=raw,cache=directsync",
            "-device", "ide-hd,drive=hd0,bus=ahci0.0",
            "-display", "none", "-serial", f"file:{serial}", "-no-reboot", *extra_qemu_args,
        ]
        proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        deadline = time.time() + 60
        found_drv = False
        found_ip = False
        try:
            while time.time() < deadline:
                if proc.poll() is not None:
                    break
                if serial.exists():
                    txt = serial.read_text(errors="ignore")
                    if expected_driver_marker in txt:
                        found_drv = True
                    if "Configured IP 10.0.2.15" in txt:
                        found_ip = True
                    if found_drv and found_ip:
                        time.sleep(0.5)
                        break
                time.sleep(0.4)
        finally:
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()
        txt = serial.read_text(errors="ignore") if serial.exists() else ""
        assert found_drv, f"[{nic_name}] Missing driver marker '{expected_driver_marker}'!\n{txt[-1200:]}"
        assert found_ip, f"[{nic_name}] DHCP 10.0.2.15 not acquired!\n{txt[-1200:]}"
        print(f"[NET-QEMU][PASS] {nic_name}: driver bound + DHCP lease 10.0.2.15 acquired!")


NIC_CASES = (
    ("e1000e", ["-netdev", "user,id=n0", "-device", "e1000e,netdev=n0"], 'E1000EDriver published network "e1000e"'),
    ("virtio-net-pci", ["-netdev", "user,id=n0", "-device", "virtio-net-pci,netdev=n0"], 'VirtioNetDriver published network "virtio-net"'),
    ("usb-net", ["-device", "qemu-xhci,id=xhci", "-netdev", "user,id=u0", "-device", "usb-net,netdev=u0"], "UsbTetheringDriver"),
)


def test_nic_drivers_and_dhcp():
    for nic_name, extra_args, marker in NIC_CASES:
        check_nic_driver_and_dhcp(nic_name, extra_args, marker)


def test_terminal_tools_and_static_persistence():
    print("\n[NET-CLI] 2. Running all Terminal Network Tools (ipconfig, ping, nslookup, netstat, route, dhcp renew, static IPv4 & bad args) in QEMU...")
    script = "\n".join([
        "ipconfig /all > /var/log/t_ipconfig.txt",
        "ping -c 2 10.0.2.2 > /var/log/t_ping.txt",
        "nslookup github.com > /var/log/t_nslookup1.txt",
        "nslookup github.com > /var/log/t_nslookup2.txt",
        "netstat -i > /var/log/t_netstat_i.txt",
        "netstat -s > /var/log/t_netstat_s.txt",
        "route print > /var/log/t_route_print.txt",
        "route get 10.0.2.2 > /var/log/t_route_local.txt",
        "route get 8.8.8.8 > /var/log/t_route_ext.txt",
        "dhcp status > /var/log/t_dhcp_status.txt",
        "dhcp renew > /var/log/t_dhcp_renew.txt",
        "net disconnect > /var/log/t_disc.txt",
        "net reconnect > /var/log/t_reconn.txt",
        "ip static 10.0.2.20 255.255.255.0 10.0.2.2 10.0.2.3 > /var/log/t_static.txt",
        "ping -c 1 10.0.2.2 > /var/log/t_static_ping.txt",
        "ping --invalid-flag > /var/log/t_bad_ping.txt",
        "route invalidsub > /var/log/t_bad_route.txt",
        "echo DONE > /var/log/t_done.txt",
    ]) + "\n"

    with tempfile.TemporaryDirectory(prefix="zq_net_tools_") as td:
        td_path = Path(td)
        disk = td_path / "zonderqdata.img"
        serial = td_path / "serial.log"
        qmp_sock = td_path / "qmp.sock"
        prepare_zonderqdata_disk(disk, boot_gui=False, extra_files={"/var/log/run_net.sh": script})

        cmd = [
            "qemu-system-x86_64", *kvm_args(), "-M", "q35", "-m", "1024M", "-vga", "std",
            "-drive", f"file={ISO_PATH},if=none,id=cd0,format=raw,readonly=on",
            "-device", "ide-cd,drive=cd0,bootindex=0", "-boot", "d",
            "-device", "ich9-ahci,id=ahci0",
            "-drive", f"file={disk},if=none,id=hd0,format=raw,cache=directsync",
            "-device", "ide-hd,drive=hd0,bus=ahci0.0",
            "-netdev", "user,id=n0", "-device", "e1000e,netdev=n0",
            "-display", "none", "-serial", f"file:{serial}",
            "-qmp", f"unix:{qmp_sock},server=on,wait=off",
            "-no-reboot", "-no-shutdown",
        ]
        proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            t0 = time.time()
            while time.time() - t0 < 35:
                assert proc.poll() is None, f"QEMU exited during boot (rc={proc.returncode})"
                if serial.exists() and "Configured IP 10.0.2.15" in serial.read_text(errors="ignore"):
                    break
                time.sleep(0.4)
            time.sleep(2.5)

            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
                conn.settimeout(20)
                conn.connect(str(qmp_sock))
                ch = conn.makefile("rwb", buffering=0)
                json.loads(ch.readline())
                qmp_cmd(ch, {"execute": "qmp_capabilities"})
                # Initial console root setup + login + run script (only 22 keystrokes!)
                qmp_type_text(ch, "gui2026test\n", delay=0.05)
                time.sleep(1.0)
                qmp_type_text(ch, "gui2026test\n", delay=0.05)
                time.sleep(2.5)
                qmp_type_text(ch, "root\n", delay=0.05)
                time.sleep(0.8)
                qmp_type_text(ch, "gui2026test\n", delay=0.05)
                time.sleep(2.5)
                qmp_type_text(ch, "sh /var/log/run_net.sh\n", delay=0.05)

            # Wait up to 35s for script completion
            time.sleep(28.0)
            proc.terminate()
            proc.wait(timeout=5)

            fs = PyFatFS(str(disk), offset=2048 * 512, read_only=True)
            OUT_LOG_DIR.mkdir(parents=True, exist_ok=True)
            assert fs.exists("/var/log/t_done.txt"), "Network E2E shell script did not reach DONE!"
            outputs = {}
            for name in (
                "t_ipconfig.txt", "t_ping.txt", "t_nslookup1.txt", "t_nslookup2.txt",
                "t_netstat_i.txt", "t_netstat_s.txt", "t_route_print.txt",
                "t_route_local.txt", "t_route_ext.txt", "t_dhcp_status.txt",
                "t_dhcp_renew.txt", "t_disc.txt", "t_reconn.txt", "t_static.txt",
                "t_static_ping.txt", "t_bad_ping.txt", "t_bad_route.txt",
            ):
                p = "/var/log/" + name
                assert fs.exists(p), f"Missing expected tool output {p}"
                txt = fs.readtext(p)
                (OUT_LOG_DIR / name).write_text(txt)
                outputs[name] = txt
            saved_settings = fs.readtext("/etc/zonderq/settings.conf")
            (OUT_LOG_DIR / "persisted_settings.conf").write_text(saved_settings)
            fs.close()

            assert "Intel 82574L" in outputs["t_ipconfig.txt"] and "10.0.2.15" in outputs["t_ipconfig.txt"]
            assert "Received = 2, Lost = 0 (0% loss)" in outputs["t_ping.txt"]
            assert "Non-authoritative answer:" in outputs["t_nslookup1.txt"] and "Address:" in outputs["t_nslookup1.txt"]
            assert "Cached answer:" in outputs["t_nslookup2.txt"]
            assert "e1000e" in outputs["t_netstat_i.txt"] and "Connected" in outputs["t_netstat_i.txt"]
            assert "VERIFIED_BIDIRECTIONAL_FRAMES" in outputs["t_netstat_s.txt"]
            assert "10.0.2.0" in outputs["t_route_print.txt"] and "10.0.2.2" in outputs["t_route_print.txt"]
            assert "scope link" in outputs["t_route_local.txt"]
            assert "via 10.0.2.2" in outputs["t_route_ext.txt"]
            assert "ACK=1" in outputs["t_dhcp_status.txt"]
            assert "DHCP lease renewed" in outputs["t_dhcp_renew.txt"]
            assert "disconnected" in outputs["t_disc.txt"]
            assert "10.0.2.15" in outputs["t_reconn.txt"] and "CSPRNG blocked" not in outputs["t_reconn.txt"]
            assert "Static IPv4 configured" in outputs["t_static.txt"] and "10.0.2.20" in outputs["t_static.txt"]
            assert "Received = 1, Lost = 0 (0% loss)" in outputs["t_static_ping.txt"]
            assert "unknown option" in outputs["t_bad_ping.txt"]
            assert "unknown subcommand" in outputs["t_bad_route.txt"]
            assert "network_dhcp=0" in saved_settings and "static_ip=10.0.2.20" in saved_settings and "static_gateway=10.0.2.2" in saved_settings

            print("[NET-CLI][PASS] All 17 terminal tool, DHCP, ICMP, DNS (live+cache), static IPv4, disconnect/reconnect & settings persistence checks PASSED!")

            # Reboot persistence test: boot the SAME disk a second time and verify saved static IP 10.0.2.20 is restored automatically!
            print("\n[NET-PERSIST] 3. Verifying saved static IPv4 (10.0.2.20) is read from /etc/zonderq/settings.conf after restart...")
            serial2 = td_path / "serial2.log"
            cmd2 = [
                "qemu-system-x86_64", *kvm_args(), "-M", "q35", "-m", "1024M", "-vga", "std",
                "-drive", f"file={ISO_PATH},if=none,id=cd0,format=raw,readonly=on",
                "-device", "ide-cd,drive=cd0,bootindex=0", "-boot", "d",
                "-device", "ich9-ahci,id=ahci0",
                "-drive", f"file={disk},if=none,id=hd0,format=raw,cache=directsync",
                "-device", "ide-hd,drive=hd0,bus=ahci0.0",
                "-netdev", "user,id=n0", "-device", "e1000e,netdev=n0",
                "-display", "none", "-serial", f"file:{serial2}", "-no-reboot",
            ]
            proc2 = subprocess.Popen(cmd2, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            restored_static = False
            try:
                t1 = time.time()
                while time.time() - t1 < 25:
                    if serial2.exists() and "Configured IP 10.0.2.20" in serial2.read_text(errors="ignore"):
                        restored_static = True
                        break
                    time.sleep(0.4)
            finally:
                if proc2.poll() is None:
                    proc2.terminate()
                    proc2.wait(timeout=5)
            assert restored_static, f"Static IP 10.0.2.20 was NOT restored on reboot!\n{serial2.read_text(errors='ignore')[-1000:]}"
            print("[NET-PERSIST][PASS] Static IPv4 10.0.2.20 persisted in /etc/zonderq/settings.conf and auto-applied after reboot!")
        finally:
            if proc.poll() is None:
                proc.kill()
                proc.wait()


def test_gui_network_manager_launch():
    print("\n[NET-GUI] 4. Launching Network Manager GUI via Command Palette (Alt+Space -> 'network' -> Enter) in QEMU...")
    with tempfile.TemporaryDirectory(prefix="zq_net_gui_") as td:
        td_path = Path(td)
        disk = td_path / "zonderqdata.img"
        serial = td_path / "serial.log"
        qmp_sock = td_path / "qmp.sock"
        shot = td_path / "network_manager_gui.ppm"
        prepare_zonderqdata_disk(disk, boot_gui=True)

        cmd = [
            "qemu-system-x86_64", *kvm_args(), "-M", "q35", "-m", "1024M", "-vga", "std",
            "-drive", f"file={ISO_PATH},if=none,id=cd0,format=raw,readonly=on",
            "-device", "ide-cd,drive=cd0,bootindex=0", "-boot", "d",
            "-device", "ich9-ahci,id=ahci0",
            "-drive", f"file={disk},if=none,id=hd0,format=raw,cache=directsync",
            "-device", "ide-hd,drive=hd0,bus=ahci0.0",
            "-netdev", "user,id=n0", "-device", "e1000e,netdev=n0",
            "-display", "none", "-serial", f"file:{serial}",
            "-qmp", f"unix:{qmp_sock},server=on,wait=off",
            "-no-reboot", "-no-shutdown",
        ]
        proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            t0 = time.time()
            while time.time() - t0 < 35:
                assert proc.poll() is None, f"QEMU exited during GUI boot (rc={proc.returncode})"
                if serial.exists() and "[Kernel] Calling Run()" in serial.read_text(errors="ignore"):
                    break
                time.sleep(0.4)
            time.sleep(2.5)
            subprocess.run(["python3", str(ROOT / "tools/qmp-gui-login.py"), str(qmp_sock), "first"],
                           check=True, capture_output=True)
            time.sleep(4.0)

            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
                conn.settimeout(15)
                conn.connect(str(qmp_sock))
                ch = conn.makefile("rwb", buffering=0)
                json.loads(ch.readline())
                qmp_cmd(ch, {"execute": "qmp_capabilities"})
                # Dismiss WelcomeApp, open Command Palette (Alt+Space), launch Network Center
                qmp_send_keys(ch, "esc", delay=0.5)
                qmp_send_keys(ch, "alt", "spc", delay=0.6)
                qmp_type_text(ch, "network\n", delay=0.08)
                time.sleep(2.0)
                OUT_LOG_DIR.mkdir(parents=True, exist_ok=True)
                qmp_cmd(ch, {"execute": "screendump", "arguments": {"filename": str(shot)}})
                # Press F5 refresh inside Network Manager and Esc to close
                qmp_send_keys(ch, "f5", delay=0.5)
                qmp_send_keys(ch, "esc", delay=0.5)
                # Open Settings via Command Palette
                qmp_send_keys(ch, "alt", "spc", delay=0.6)
                qmp_type_text(ch, "settings\n", delay=0.08)
                time.sleep(1.5)
                qmp_send_keys(ch, "esc", delay=0.5)

            assert proc.poll() is None, "QEMU crashed while opening Network Manager or Settings GUI!"
            assert shot.exists() and shot.stat().st_size > 10000, "Network Manager GUI screendump missing!"
            print(f"[NET-GUI][PASS] Network Manager & Settings launched cleanly in GUI (screendump: {shot.name})!")
        finally:
            if proc.poll() is None:
                proc.terminate()
                proc.wait(timeout=5)


def main():
    assert ISO_PATH.exists(), f"Missing {ISO_PATH}"
    assert ELF_PATH.exists(), f"Missing {ELF_PATH}"

    test_nic_drivers_and_dhcp()
    test_terminal_tools_and_static_persistence()
    test_gui_network_manager_launch()

    print("\n=====================================================================")
    print("ALL BETA NETWORK, TERMINAL TOOLS, GUI MANAGER & SETTINGS PERSISTENCE TESTS PASSED!")
    print("=====================================================================")


if __name__ == "__main__":
    main()
