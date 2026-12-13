#!/usr/bin/env python3
"""
ZonderqOS ARM64 QEMU virt & RPi4 Artifact E2E Verification Suite.

Rules (docs/BUILD-AND-QEMU-LOCKING.md):
- Never invokes dotnet/zbuild inside the test (uses prebuilt output-arm64/ and
  output-rpi4-diag/ artifacts so build and QEMU locks are never nested).
- Runs via `zqemu pytest -v tests/test_arm64_qemu_boot.py`.
- Bounded VM (-m 1024M, -display none, hard timeout), batching boot, framebuffer
  screendump, CPU/ISA/cache, GIC/timer, PCIe ECAM, persistent storage, platdiag,
  sysdoctor, and clean PSCI shutdown into one QEMU ARM64 virt session.
- Only terminates the exact child QEMU process spawned by this test.
"""
import json
import os
import shutil
import socket
import struct
import subprocess
import tempfile
import time
from pathlib import Path
from pyfatfs.PyFatFS import PyFatFS

ROOT = Path(__file__).resolve().parents[1]
ISO_PATH = ROOT / "output-arm64/ZonderqOS.iso"
ELF_PATH = ROOT / "output-arm64/ZonderqOS.elf"
RPI4_ELF_PATH = ROOT / "output-rpi4-diag/ZonderqOS.elf"
STOCK_INTERRUPTS_S = Path.home() / ".nuget/packages/cosmos.kernel.native.arm64/3.0.100/build/CPU/Interrupts.s"

CHAR_TO_QCODE = {
    " ": ("spc", False),
    "-": ("minus", False),
    "_": ("minus", True),
    ".": ("dot", False),
    "/": ("slash", False),
    ":": ("semicolon", True),
    "=": ("equal", False),
    "\n": ("ret", False),
}


def find_qemu_aarch64() -> str:
    bundled = Path.home() / ".cosmos/tools/qemu/qemu-system-aarch64"
    if bundled.is_file() and os.access(bundled, os.X_OK):
        return str(bundled)
    found = shutil.which("qemu-system-aarch64")
    assert found, "qemu-system-aarch64 not found (checked ~/.cosmos/tools/qemu and PATH)"
    return found


def find_edk2_aarch64() -> Path:
    candidates = [
        Path.home() / ".cosmos/tools/qemu/share/qemu/edk2-aarch64-code.fd",
        Path("/usr/share/AAVMF/AAVMF_CODE.fd"),
        Path("/usr/share/qemu-efi-aarch64/QEMU_EFI.fd"),
    ]
    for p in candidates:
        if p.is_file() and p.stat().st_size > 0:
            return p
    raise AssertionError("edk2-aarch64-code.fd / AAVMF_CODE.fd not found")


def read_elf64_machine(elf_path: Path) -> int:
    hdr = elf_path.read_bytes()[:24]
    assert len(hdr) >= 20 and hdr[:4] == b"\x7fELF", f"{elf_path} is not ELF"
    assert hdr[4] == 2, f"{elf_path} is not ELF64"
    return struct.unpack_from("<H", hdr, 18)[0]


def qmp_cmd(ch, obj):
    ch.write((json.dumps(obj) + "\r\n").encode("ascii"))
    while True:
        line = ch.readline()
        if not line:
            raise RuntimeError("QMP socket closed")
        rep = json.loads(line)
        if "error" in rep:
            raise RuntimeError(f"QMP error: {rep['error']}")
        if "return" in rep:
            return rep["return"]


def qmp_send_keys(ch, *keys, delay=0.12):
    qmp_cmd(ch, {
        "execute": "send-key",
        "arguments": {
            "keys": [{"type": "qcode", "data": k} for k in keys],
            "hold-time": 70,
        },
    })
    time.sleep(delay)


def qmp_type_text(ch, text, delay=0.07):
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


def create_fat32_mbr_disk(disk_path: Path, size_mb: int, label: str, extra_files: dict = None, is_zonderqdata: bool = False):
    if disk_path.exists():
        disk_path.unlink()
    subprocess.run(["truncate", "-s", f"{size_mb}M", str(disk_path)], check=True)
    p = subprocess.Popen(
        ["sfdisk", str(disk_path)],
        stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, text=True,
    )
    p.communicate("label: dos\nunit: sectors\nstart=2048, type=c\n")
    assert p.returncode == 0, "sfdisk failed"
    subprocess.run(
        ["mkfs.vfat", "-I", "-F", "32", "-n", label, "-h", "2048", "--offset", "2048", str(disk_path)],
        check=True, stdout=subprocess.DEVNULL,
    )
    fs = PyFatFS(str(disk_path), offset=2048 * 512)
    if is_zonderqdata:
        for d in ("/EFI", "/EFI/BOOT", "/boot", "/boot/slot_a", "/boot/slot_b", "/boot/limine", "/var", "/var/log", "/etc", "/etc/zonderq", "/updates", "/mnt", "/media"):
            fs.makedir(d)
        bootaa64_tmp = disk_path.parent / "BOOTAA64.EFI"
        subprocess.run(
            ["xorriso", "-osirrox", "on", "-indev", str(ISO_PATH), "-extract", "/EFI/BOOT/BOOTAA64.EFI", str(bootaa64_tmp)],
            check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        with fs.open("/EFI/BOOT/BOOTAA64.EFI", "wb") as f:
            f.write(bootaa64_tmp.read_bytes())
        elf_bytes = ELF_PATH.read_bytes()
        with fs.open("/boot/slot_a/ZonderqOS.elf", "wb") as f:
            f.write(elf_bytes)
        with fs.open("/boot/ZonderqOS.elf", "wb") as f:
            f.write(elf_bytes)
        with fs.open("/boot/limine/limine.conf", "w") as f:
            f.write(
                "timeout: 2\n"
                "default_entry: 1\n"
                "serial: yes\n\n"
                "/ZonderqOS Slot A\n"
                "    protocol: limine\n"
                "    resolution: 1280x720x32\n"
                "    path: boot():/boot/slot_a/ZonderqOS.elf\n"
            )
    if extra_files:
        for rel, content in extra_files.items():
            parent = str(Path(rel).parent)
            if parent and parent != "/" and not fs.exists(parent):
                fs.makedirs(parent, recreate=True)
            with fs.open(rel, "w") as f:
                f.write(content)
    fs.close()


def make_settings_cfg(boot_gui: bool) -> str:
    return (
        "# ZOnderqOS Gen3 system settings\n"
        "schema=1\n"
        "performance=1\n"
        "clock_seconds=0\n"
        "taskbar_date=1\n"
        "tray_status=1\n"
        "desktop_icons=1\n"
        f"boot_gui={'1' if boot_gui else '0'}\n"
        "timezone=1\n"
        "desktop_background=0\n"
        "accent_theme=0\n"
        "language=en-US\n"
        "auto_lock_minutes=0\n"
        "network_dhcp=1\n"
    )


def validate_ppm_non_blank(ppm_path: Path) -> tuple[int, int, int]:
    raw = ppm_path.read_bytes()
    assert raw.startswith(b"P6\n") or raw.startswith(b"P6 "), "screendump is not a P6 PPM"
    # Parse P6 header: magic, width, height, maxval
    tokens = []
    idx = 0
    while len(tokens) < 4 and idx < len(raw):
        while idx < len(raw) and raw[idx] in b" \t\r\n":
            idx += 1
        if idx < len(raw) and raw[idx] == ord("#"):
            while idx < len(raw) and raw[idx] != ord("\n"):
                idx += 1
            continue
        start = idx
        while idx < len(raw) and raw[idx] not in b" \t\r\n":
            idx += 1
        tokens.append(raw[start:idx].decode("ascii"))
    width, height = int(tokens[1]), int(tokens[2])
    pixels = raw[idx + 1:]
    assert width >= 640 and height >= 480, f"unexpected framebuffer size {width}x{height}"
    assert len(pixels) >= width * height * 3, "truncated PPM pixel buffer"
    # Sample pixels across the image to verify rendered non-blank content
    colors = set()
    step = max(3, (len(pixels) // 3 // 4000) * 3)
    for off in range(0, min(len(pixels) - 2, width * height * 3), step):
        colors.add((pixels[off], pixels[off + 1], pixels[off + 2]))
    return width, height, len(colors)


def test_arm64_elf_and_rpi4_artifacts():
    assert ELF_PATH.is_file() and ELF_PATH.stat().st_size > 100_000, f"missing prebuilt {ELF_PATH} (run zbuild arm64 first)"
    assert ISO_PATH.is_file() and ISO_PATH.stat().st_size > 5_000_000, f"missing prebuilt {ISO_PATH} (run zbuild arm64 first)"
    assert read_elf64_machine(ELF_PATH) == 183, "output-arm64/ZonderqOS.elf must be EM_AARCH64 (183)"

    syms = subprocess.check_output(["nm", str(ELF_PATH)], text=True, errors="replace")
    for expected in (
        "_zonderq_arm64_read_midr_el1",
        "_zonderq_arm64_psci_hvc",
        "_zonderq_arm64_dc_cvac",
        "_native_arm64_init_exception_vectors",
    ):
        assert expected in syms, f"missing symbol {expected} in {ELF_PATH}"

    if RPI4_ELF_PATH.is_file():
        assert read_elf64_machine(RPI4_ELF_PATH) == 183, "output-rpi4-diag/ZonderqOS.elf must be EM_AARCH64 (183)"
        rpi4_syms = subprocess.check_output(["nm", str(RPI4_ELF_PATH)], text=True, errors="replace")
        assert "__rpi4_sync_dump" in rpi4_syms, "missing __rpi4_sync_dump in RPi4 ELF"
        assert "_zonderq_rpi4_write_mair" in rpi4_syms, "missing _zonderq_rpi4_write_mair in RPi4 ELF"

    if STOCK_INTERRUPTS_S.is_file():
        stock_txt = STOCK_INTERRUPTS_S.read_text(encoding="utf-8", errors="replace")
        assert "ZONDERQ_EL1H_SP_FIX" not in stock_txt and "RPI4_PROBE" not in stock_txt, (
            "stock Cosmos NuGet Interrupts.s was mutated!"
        )


def test_arm64_qemu_virt_boot_graphics_and_storage():
    assert ELF_PATH.is_file() and ISO_PATH.is_file(), "prebuilt ARM64 artifacts missing (run zbuild arm64 first)"
    qemu = find_qemu_aarch64()
    edk2 = find_edk2_aarch64()

    script = "\n".join([
        "uname -a > /var/log/a64_uname.txt",
        "lscpu > /var/log/a64_lscpu.txt",
        "platdiag --serial > /var/log/a64_platdiag.txt",
        "sysdoctor > /var/log/a64_sysdoctor.txt",
        "displayinfo > /var/log/a64_displayinfo.txt",
        "lspci > /var/log/a64_lspci.txt",
        "lsblk > /var/log/a64_lsblk.txt",
        "echo ARM64_PERSISTENT_OK > /var/log/a64_persist.txt",
        "echo DONE > /var/log/a64_done.txt",
        "shutdown",
    ]) + "\n"

    with tempfile.TemporaryDirectory(prefix="zq_arm64_e2e_") as td:
        td_path = Path(td)
        sys_disk = td_path / "zonderqdata_arm64.img"
        nvme_disk = td_path / "secondary_nvme.img"
        serial_log = td_path / "arm64_serial.log"
        qmp_sock = td_path / "qmp.sock"
        ppm_path = td_path / "ramfb_dump.ppm"

        create_fat32_mbr_disk(
            sys_disk, 128, "ZONDERQDATA",
            extra_files={
                "/etc/zonderq/settings.conf": make_settings_cfg(boot_gui=False),
                "/var/log/arm64_check.sh": script,
            },
            is_zonderqdata=True,
        )
        subprocess.run(["truncate", "-s", "16M", str(nvme_disk)], check=True)

        cmd = [
            qemu,
            "-M", "virt,highmem=off",
            "-cpu", "cortex-a72",
            "-smp", "1",
            "-m", "1024M",
            "-bios", str(edk2),
            "-device", "ramfb",
            "-device", "virtio-scsi-pci,id=scsi0",
            "-drive", f"file={ISO_PATH},if=none,id=cd0,format=raw,readonly=on",
            "-device", "scsi-cd,drive=cd0,bus=scsi0.0,bootindex=1",
            "-drive", f"file={sys_disk},if=none,id=hd0,format=raw,cache=directsync",
            "-device", "virtio-blk-pci,drive=hd0,bootindex=0",
            "-drive", f"file={nvme_disk},if=none,id=nv0,format=raw",
            "-device", "nvme,drive=nv0,serial=ZQARM64NVME0",
            "-device", "qemu-xhci,id=xhci0",
            "-device", "usb-kbd,bus=xhci0.0",
            "-display", "none",
            "-serial", f"file:{serial_log}",
            "-qmp", f"unix:{qmp_sock},server=on,wait=off",
            "-no-reboot",
        ]

        proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            # 1. Wait for kernel banner (90s) then [Kernel] Calling Run() (240s total)
            t0 = time.time()
            saw_kmain = False
            reached_run = False
            while time.time() - t0 < 240:
                if proc.poll() is not None:
                    break
                if serial_log.exists():
                    txt = serial_log.read_text(errors="ignore")
                    if "CosmosOS" in txt or "[KMAIN]" in txt:
                        saw_kmain = True
                    if "[Kernel] Calling Run()" in txt:
                        reached_run = True
                        break
                if not saw_kmain and (time.time() - t0) > 75:
                    break
                time.sleep(0.5)

            serial_boot = serial_log.read_text(errors="ignore") if serial_log.exists() else ""
            if not reached_run:
                reg_dump = ""
                try:
                    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as dconn:
                        dconn.settimeout(10)
                        dconn.connect(str(qmp_sock))
                        dch = dconn.makefile("rwb", buffering=0)
                        json.loads(dch.readline())
                        qmp_cmd(dch, {"execute": "qmp_capabilities"})
                        qmp_cmd(dch, {"execute": "screendump", "arguments": {"filename": "/tmp/arm64_boot_fail.ppm"}})
                        reg_dump = qmp_cmd(dch, {
                            "execute": "human-monitor-command",
                            "arguments": {"command-line": "info registers"},
                        })
                except Exception as exc:
                    reg_dump = f"<qmp diag failed: {exc}>"
                raise AssertionError(
                    f"ARM64 kernel did not reach [Kernel] Calling Run() "
                    f"(saw_kmain={saw_kmain}, rc={proc.poll()}).\n"
                    f"QMP info registers:\n{str(reg_dump)[:1800]}\n"
                    f"Serial tail:\n{serial_boot[-2000:]}"
                )
            time.sleep(5.0)

            # 2. Connect QMP, take ramfb screendump, login and run diagnostic script
            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
                conn.settimeout(30)
                conn.connect(str(qmp_sock))
                ch = conn.makefile("rwb", buffering=0)
                json.loads(ch.readline())
                qmp_cmd(ch, {"execute": "qmp_capabilities"})
                qmp_cmd(ch, {"execute": "screendump", "arguments": {"filename": str(ppm_path)}})

                qmp_type_text(ch, "gui2026test\n", delay=0.08)
                time.sleep(2.0)
                qmp_type_text(ch, "gui2026test\n", delay=0.08)
                time.sleep(4.0)
                qmp_type_text(ch, "root\n", delay=0.08)
                time.sleep(1.5)
                qmp_type_text(ch, "gui2026test\n", delay=0.08)
                time.sleep(4.0)
                qmp_type_text(ch, "sh /var/log/arm64_check.sh\n", delay=0.08)

            # 3. Wait for clean PSCI SYSTEM_OFF shutdown (or script completion)
            t1 = time.time()
            clean_shutdown = False
            while time.time() - t1 < 120:
                if proc.poll() is not None:
                    clean_shutdown = True
                    break
                time.sleep(0.5)

            if not clean_shutdown:
                proc.terminate()
                try:
                    proc.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=5)

            serial_txt = serial_log.read_text(errors="ignore") if serial_log.exists() else ""

            # Validate ramfb framebuffer screendump
            assert ppm_path.is_file(), "QMP screendump did not produce PPM file"
            fb_w, fb_h, color_count = validate_ppm_non_blank(ppm_path)
            assert color_count >= 2, f"ramfb framebuffer appears blank ({fb_w}x{fb_h}, colors={color_count})"

            # Validate persistent FAT32 outputs written by ARM64 kernel
            fs = PyFatFS(str(sys_disk), offset=2048 * 512, read_only=True)
            try:
                assert fs.exists("/var/log/a64_done.txt"), (
                    f"ARM64 diagnostic script did not reach DONE (clean_shutdown={clean_shutdown}).\n"
                    f"Serial tail:\n{serial_txt[-2500:]}"
                )
                outputs = {}
                for name in (
                    "a64_uname.txt", "a64_lscpu.txt", "a64_platdiag.txt",
                    "a64_sysdoctor.txt", "a64_displayinfo.txt",
                    "a64_lspci.txt", "a64_lsblk.txt", "a64_persist.txt",
                ):
                    p = "/var/log/" + name
                    outputs[name] = fs.readtext(p) if fs.exists(p) else ""
            finally:
                fs.close()

            assert "ARM64_PERSISTENT_OK" in outputs["a64_persist.txt"], "persistent FAT32 write check failed"
            assert "Cortex-A72" in outputs["a64_lscpu.txt"], f"real MIDR Cortex-A72 missing in lscpu:\n{outputs['a64_lscpu.txt']}"
            assert "EL1h" in outputs["a64_platdiag.txt"], f"EL1h stack check missing in platdiag:\n{outputs['a64_platdiag.txt']}"
            assert "CNTFRQ=" in outputs["a64_platdiag.txt"], f"Generic Timer missing in platdiag:\n{outputs['a64_platdiag.txt']}"
            assert "[PLATDIAG]" in serial_txt, "platdiag --serial did not mirror output to PL011 serial"
            assert "FAIL" not in outputs["a64_sysdoctor.txt"].upper(), f"sysdoctor reported failure:\n{outputs['a64_sysdoctor.txt']}"
            assert "1af4" in outputs["a64_lspci.txt"].lower() or "1b36" in outputs["a64_lspci.txt"].lower(), (
                f"ECAM PCIe devices missing in lspci:\n{outputs['a64_lspci.txt']}"
            )
            assert clean_shutdown, "ARM64 VM did not exit cleanly via PSCI SYSTEM_OFF on shutdown"
        finally:
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=5)
