#!/usr/bin/env python3
"""Check that the stock ARM64 ISO reaches the kernel run loop under QEMU virt."""
from pathlib import Path
import subprocess
import sys
import tempfile
import time


def report_serial(serial):
    with serial.open(errors="replace") as stream:
        relevant = ("timer", "memory", "pageallocator", "gic", "virtio", "arm64", "[kernel]")
        count = 0
        for line in stream:
            if any(word in line.lower() for word in relevant):
                print(line.rstrip())
                count += 1
                if count == 100:
                    break
    with serial.open("rb") as stream:
        stream.seek(max(0, serial.stat().st_size - 8000))
        print(stream.read().decode(errors="replace"))


def main():
    firmware, iso = sys.argv[1:]
    with tempfile.TemporaryDirectory() as work:
        serial = Path(work) / "serial"
        with subprocess.Popen([
            "qemu-system-aarch64", "-machine", "virt", "-cpu", "cortex-a72",
            "-m", "1024", "-bios", firmware, "-display", "none",
            "-device", "ramfb", "-device", "virtio-scsi-pci", "-drive", f"file={iso},media=cdrom,if=none,id=cd,readonly=on",
            "-device", "scsi-cd,drive=cd", "-serial", f"file:{serial}", "-no-reboot",
        ]) as vm:
            try:
                deadline = time.monotonic() + 120
                while vm.poll() is None and time.monotonic() < deadline:
                    if serial.exists() and "[Kernel] Calling Run()" in serial.read_text(errors="replace"):
                        return 0
                    time.sleep(0.5)
            finally:
                if vm.poll() is None:
                    vm.kill()
                if serial.exists():
                    report_serial(serial)
        return 1


if __name__ == "__main__":
    sys.exit(main())
