#!/usr/bin/env python3
"""End-to-end signed OTA + A/B slot test under OVMF with the real EFI BootGuard.

The disk mirrors what SystemInstallerEngine writes: an ESP with BootGuard as
BOOTX64.EFI chainloading LIMINE.EFI, and a ZONDERQDATA partition holding
slot A, boot_state.cfg (BOOTGUARD_PREBOOT=1) and copies of both EFI binaries.

Scenarios (each starts from a fresh disk):
  reject    update signed by a foreign key -> `zupdate apply` refuses, slot B stays empty
  update    signed update to build N+1 -> installed in slot B -> reboot -> BootGuard
            picks B -> console login confirms health -> `zupdate status` shows N+1
  rollback  slot B staged, then three boots that never reach the health
            confirmation -> BootGuard falls back to A -> A reports B as FAILED

Inputs are prebuilt so the test never edits the tree:
  --kernel-a   ELF of build N that trusts --public key (e.g. output-x64/ZonderqOS.elf
               built with -p:ZonderqReleasePublicKey=<pub>)
  --kernel-b   ELF of build N+1 trusting the same key
  --private-key, --foreign-private-key   Ed25519 PEM keys (test keys only)
  --iso        ISO the LIMINE.EFI is taken from (any recent build)

No RAM measurements; boots are TCG-safe and each phase has a deadline.
"""
import argparse
import hashlib
import json
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
OVMF_CODE = Path("/usr/share/OVMF/OVMF_CODE_4M.fd")
OVMF_VARS = Path("/usr/share/OVMF/OVMF_VARS_4M.fd")
ESP_START, ESP_SECTORS = 2048, 81920
DATA_START, DATA_SECTORS = 83968, 442368          # ~216 MiB data partition
DISK_BYTES = (DATA_START + DATA_SECTORS + 2048) * 512
PASSWORD = "gui2026test"


def log(msg):
    print(f"[OTA-E2E] {msg}", flush=True)


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def run(cmd, **kw):
    return subprocess.run(cmd, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, **kw)


# ---------------------------------------------------------------- disk image

def mcopy(img: Path, offset: int, src: Path, dst: str):
    run(["mcopy", "-o", "-i", f"{img}@@{offset}", str(src), "::" + dst])


def mmd(img: Path, offset: int, *dirs):
    run(["mmd", "-i", f"{img}@@{offset}", *["::" + d for d in dirs]])


def mread(img: Path, offset: int, src: str) -> bytes:
    proc = subprocess.run(["mtype", "-i", f"{img}@@{offset}", "::" + src],
                          capture_output=True)
    return proc.stdout if proc.returncode == 0 else b""


def mexists(img: Path, offset: int, src: str) -> bool:
    return subprocess.run(["mdir", "-b", "-i", f"{img}@@{offset}", "::" + src],
                          capture_output=True).returncode == 0


def build_disk(work: Path, args, kernel_a: Path, bundle: Path, script: str) -> Path:
    img = work / "disk.img"
    subprocess.run(["truncate", "-s", str(DISK_BYTES), str(img)], check=True)
    table = (f"label: dos\nunit: sectors\nstart={ESP_START}, size={ESP_SECTORS}, type=ef\n"
             f"start={DATA_START}, size={DATA_SECTORS}, type=c, bootable\n")
    subprocess.run(["sfdisk", str(img)], input=table, text=True, check=True,
                   stdout=subprocess.DEVNULL)
    esp, data = ESP_START * 512, DATA_START * 512
    run(["mkfs.vfat", "-I", "-F", "32", "-s", "1", "-n", "ZQESP", "-h", str(ESP_START),
         "--offset", str(ESP_START), str(img), str(ESP_SECTORS // 2)])
    run(["mkfs.vfat", "-I", "-F", "32", "-n", "ZONDERQDATA", "-h", str(DATA_START),
         "--offset", str(DATA_START), str(img), str(DATA_SECTORS // 2)])

    mmd(img, esp, "/EFI", "/EFI/BOOT")
    mcopy(img, esp, args.bootguard, "/EFI/BOOT/BOOTX64.EFI")
    mcopy(img, esp, args.limine_efi, "/EFI/BOOT/LIMINE.EFI")

    mmd(img, data, "/boot", "/boot/slot_a", "/boot/slot_b", "/boot/limine", "/EFI",
        "/EFI/BOOT", "/etc", "/etc/zonderq", "/var", "/var/log", "/updates")
    mcopy(img, data, args.bootguard, "/EFI/BOOT/BOOTX64.EFI")
    mcopy(img, data, args.limine_efi, "/EFI/BOOT/LIMINE.EFI")
    mcopy(img, data, kernel_a, "/boot/slot_a/ZonderqOS.elf")
    mcopy(img, data, kernel_a, "/boot/ZonderqOS.elf")

    files = {
        "slot_a.sha256": sha256(kernel_a) + "\n",
        "boot_state.cfg": (
            "ACTIVE_SLOT=A\nFALLBACK_SLOT=B\nPENDING_SLOT=\nBOOT_ATTEMPTS=0\n"
            "BOOTGUARD_PREBOOT=1\nBOOTGUARD_FALLBACK=0\nMAX_BOOT_ATTEMPTS=3\n"
            f"SLOT_A_STATUS=HEALTHY\nSLOT_A_VERSION={args.version}\nSLOT_A_BUILD={args.build_a}\n"
            "SLOT_B_STATUS=EMPTY\nSLOT_B_VERSION=\nSLOT_B_BUILD=0\n"),
        "limine.conf": (
            "timeout: 1\ndefault_entry: 1\nremember_last_entry: no\n\n"
            "/ZonderqOS Slot A\n    protocol: limine\n    resolution: 1366x768x32\n"
            "    path: fslabel(ZONDERQDATA):/boot/slot_a/ZonderqOS.elf\n\n"
            "/ZonderqOS Slot B\n    protocol: limine\n    resolution: 1366x768x32\n"
            "    path: fslabel(ZONDERQDATA):/boot/slot_b/ZonderqOS.elf\n"),
        "settings.conf": "schema=1\nboot_gui=false\nlanguage=en-US\nauto_lock_minutes=0\nnetwork_dhcp=false\n",
        "run.sh": script,
    }
    tmp = work / "seed"
    tmp.mkdir(exist_ok=True)
    for name, text in files.items():
        (tmp / name).write_text(text)
    mcopy(img, data, tmp / "slot_a.sha256", "/boot/slot_a/kernel.sha256")
    mcopy(img, data, tmp / "boot_state.cfg", "/boot/boot_state.cfg")
    for dst in ("/boot/limine/limine.conf", "/boot/limine.conf", "/limine.conf"):
        mcopy(img, data, tmp / "limine.conf", dst)
    mcopy(img, data, tmp / "settings.conf", "/etc/zonderq/settings.conf")
    mcopy(img, data, tmp / "run.sh", "/var/log/run.sh")

    if bundle is not None:
        for item in sorted(bundle.rglob("*")):
            rel = item.relative_to(bundle).as_posix()
            if rel.startswith("payload__"):
                continue
            if item.is_dir():
                mmd(img, data, "/updates/" + rel)
            else:
                mcopy(img, data, item, "/updates/" + rel)
    return img


def make_bundle(work: Path, name: str, kernel: Path, version: str, build: int, key: Path) -> Path:
    out = work / name
    subprocess.run([sys.executable, str(ROOT / "tools/build-ota-release.py"),
                    "--version", version, "--build", str(build), "--kernel", str(kernel),
                    "--private-key", str(key), "--out-dir", str(out),
                    "--title", f"E2E {name}"], check=True, stdout=subprocess.DEVNULL)
    return out


def boot_state(img: Path) -> dict:
    text = mread(img, DATA_START * 512, "/boot/boot_state.cfg").decode("utf-8", "replace")
    state = {}
    for line in text.splitlines():
        if "=" in line and not line.startswith("#"):
            k, v = line.split("=", 1)
            state[k.strip()] = v.strip()
    return state


def running_build(status: str) -> int:
    """Build number from the 'Running kernel:' line (not 'Version in /etc')."""
    for line in status.splitlines():
        if "Running kernel:" in line and "(Build " in line:
            return int(line.split("(Build ", 1)[1].split(")", 1)[0])
    return -1


def booted_slot(status: str) -> str:
    for line in status.splitlines():
        if "Booted kernel file:" in line and "(slot " in line:
            return line.split("(slot ", 1)[1][:1]
    return ""


def slot_status(state: dict, slot: str) -> str:
    return state.get(f"SLOT_{slot}_STATUS", "").upper()


def read_log(img: Path, name: str) -> str:
    return mread(img, DATA_START * 512, "/var/log/" + name).decode("utf-8", "replace")


# ---------------------------------------------------------------- QEMU

class Vm:
    def __init__(self, work: Path, img: Path, tag: str):
        self.serial = work / f"serial-{tag}.log"
        self.qmp_path = Path(tempfile.gettempdir()) / f"zq-ota-{tag}-{os.getpid()}.sock"
        if self.qmp_path.exists():
            self.qmp_path.unlink()
        vars_copy = work / "OVMF_VARS.fd"
        if not vars_copy.exists():
            shutil.copy(OVMF_VARS, vars_copy)
        accel = (["-enable-kvm", "-cpu", "host"] if os.access("/dev/kvm", os.R_OK | os.W_OK)
                 else ["-accel", "tcg", "-cpu", "Nehalem,+rdrand,+rdseed"])
        cmd = ["qemu-system-x86_64", "-machine", "q35", *accel, "-m", "1024M", "-smp", "1",
               "-vga", "std",
               "-drive", f"if=pflash,format=raw,readonly=on,file={OVMF_CODE}",
               "-drive", f"if=pflash,format=raw,file={vars_copy}",
               "-device", "ich9-ahci,id=ahci0",
               "-drive", f"file={img},if=none,id=hd0,format=raw,cache=directsync",
               "-device", "ide-hd,drive=hd0,bus=ahci0.0",
               "-display", "none", "-serial", f"file:{self.serial}",
               "-qmp", f"unix:{self.qmp_path},server=on,wait=off", "-no-reboot"]
        self.proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self.chan = None

    def text(self) -> str:
        return self.serial.read_text(errors="ignore") if self.serial.exists() else ""

    def wait_for(self, marker: str, timeout: float) -> bool:
        deadline = time.time() + timeout
        while time.time() < deadline:
            if marker in self.text():
                return True
            if self.proc.poll() is not None:
                return marker in self.text()
            time.sleep(0.5)
        return False

    def _qmp(self, obj):
        if self.chan is None:
            sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            sock.settimeout(20)
            sock.connect(str(self.qmp_path))
            self.sock = sock
            self.chan = sock.makefile("rwb", buffering=0)
            json.loads(self.chan.readline())
            self._qmp({"execute": "qmp_capabilities"})
        self.chan.write((json.dumps(obj) + "\r\n").encode())
        while True:
            reply = json.loads(self.chan.readline())
            if "error" in reply:
                raise RuntimeError(reply["error"])
            if "return" in reply:
                return reply["return"]

    KEYS = {" ": ("spc", False), "-": ("minus", False), "_": ("minus", True),
            ".": ("dot", False), "/": ("slash", False), ">": ("dot", True),
            "=": ("equal", False), "\n": ("ret", False)}

    def type(self, text: str, delay=0.06):
        for c in text:
            if c.islower() or c.isdigit():
                keys = [c]
            elif c.isupper():
                keys = ["shift", c.lower()]
            else:
                code, shift = self.KEYS[c]
                keys = ["shift", code] if shift else [code]
            self._qmp({"execute": "send-key", "arguments": {
                "keys": [{"type": "qcode", "data": k} for k in keys], "hold-time": 60}})
            time.sleep(delay)

    def stop(self):
        if self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait()
        if self.chan is not None:
            self.sock.close()
        if self.qmp_path.exists():
            self.qmp_path.unlink()


KERNEL_READY = "[Kernel] Calling Run()"


def boot_and_run(work, img, tag, first_boot, done_file, timeout):
    """Boot, log in on the console and run /var/log/run.sh; wait for done_file."""
    vm = Vm(work, img, tag)
    try:
        if not vm.wait_for(KERNEL_READY, 240):
            raise AssertionError(f"[{tag}] kernel never started:\n{vm.text()[-1500:]}")
        time.sleep(12)
        if first_boot:                       # initial root password setup
            vm.type(PASSWORD + "\n"); time.sleep(1.5)
            vm.type(PASSWORD + "\n"); time.sleep(4)
        vm.type("root\n"); time.sleep(1.5)
        vm.type(PASSWORD + "\n"); time.sleep(4)
        vm.type("sh /var/log/run.sh\n")
        deadline = time.time() + timeout
        while time.time() < deadline and vm.proc.poll() is None:
            time.sleep(3)
            # The script writes done_file last; FAT reads of a live image are
            # safe enough for polling because QEMU uses cache=directsync.
            if read_log(img, done_file).strip():
                time.sleep(2)
                break
        return vm.text()
    finally:
        vm.stop()


def boot_until_bootguard(work, img, tag, timeout=120) -> str:
    """Boot and kill the VM right after the kernel starts: an unconfirmed boot."""
    vm = Vm(work, img, tag)
    try:
        vm.wait_for(KERNEL_READY, timeout)
        return vm.text()
    finally:
        vm.stop()


# ---------------------------------------------------------------- scenarios

STATUS_SCRIPT = ("zupdate status > /var/log/{p}status.txt\n"
                 "zupdate check --force > /var/log/{p}check.txt\n"
                 "zupdate apply > /var/log/{p}apply.txt\n"
                 "zupdate status > /var/log/{p}status_after.txt\n"
                 "echo DONE > /var/log/{p}done.txt\n")


def scenario_reject(work, args):
    bundle = make_bundle(work, "foreign", args.kernel_b, args.version, args.build_b,
                         args.foreign_private_key)
    img = build_disk(work, args, args.kernel_a, bundle, STATUS_SCRIPT.format(p="r_"))
    serial = boot_and_run(work, img, "reject", True, "r_done.txt", 300)
    apply = read_log(img, "r_apply.txt")
    state = boot_state(img)
    log("reject apply output: " + apply.strip().replace("\n", " | ")[:300])
    assert read_log(img, "r_done.txt").strip(), "script did not finish:\n" + serial[-1500:]
    check = read_log(img, "r_check.txt")
    assert "signature is invalid" in check, "package was not rejected for its signature:\n" + check
    assert "Update installed" not in apply, "foreign-signed update was installed"
    assert not mexists(img, DATA_START * 512, "/boot/slot_b/ZonderqOS.elf"), "slot B was written"
    assert state.get("ACTIVE_SLOT") == "A" and not state.get("PENDING_SLOT"), state
    log("PASS reject: foreign-key package refused, slot B untouched")


def scenario_update(work, args):
    bundle = make_bundle(work, "signed", args.kernel_b, args.version, args.build_b, args.private_key)
    script = STATUS_SCRIPT.format(p="u_")
    img = build_disk(work, args, args.kernel_a, bundle, script)
    serial = boot_and_run(work, img, "update-1", True, "u_done.txt", 600)
    apply = read_log(img, "u_apply.txt")
    log("update apply output: " + apply.strip().replace("\n", " | ")[:400])
    assert "Update installed" in apply, "apply failed:\n" + apply + "\n" + serial[-1500:]
    slot_b = mread(img, DATA_START * 512, "/boot/slot_b/ZonderqOS.elf")
    assert hashlib.sha256(slot_b).hexdigest() == sha256(args.kernel_b), "slot B ELF differs"
    state = boot_state(img)
    assert state.get("PENDING_SLOT") == "B" and state.get("ACTIVE_SLOT") == "B", state
    log("phase 1 OK: slot B staged and pending, state " + repr(state))

    # Phase 2: BootGuard must pick B; console login confirms health.
    snapshot = work / "after-stage.img"
    shutil.copy(img, snapshot)
    after = ("zupdate status > /var/log/u2_status.txt\n"
             "echo DONE > /var/log/u2_done.txt\n")
    (work / "seed" / "run2.sh").write_text(after)
    mcopy(img, DATA_START * 512, work / "seed" / "run2.sh", "/var/log/run.sh")
    serial2 = boot_and_run(work, img, "update-2", False, "u2_done.txt", 300)
    status = read_log(img, "u2_status.txt")
    state2 = boot_state(img)
    log("update status after reboot: " + status.strip().replace("\n", " | ")[:500])
    assert "BootGuard: choosing slot B" in serial2, serial2[-1500:]
    assert running_build(status) == args.build_b, "slot B selected but another kernel ran:\n" + status
    assert booted_slot(status) == "B", status
    assert slot_status(state2, "B") == "HEALTHY" and not state2.get("PENDING_SLOT"), state2
    limine = mread(img, DATA_START * 512, "/boot/limine/limine.conf").decode()
    assert "default_entry: 2" in limine, "confirmed slot B is not the Limine default:\n" + limine
    log("PASS update: BootGuard booted slot B, build %d confirmed HEALTHY" % args.build_b)
    return snapshot


def scenario_rollback(work, args, staged: Path):
    img = work / "rollback.img"
    shutil.copy(staged, img)
    (work / "seed").mkdir(exist_ok=True)
    for attempt in range(1, 4):
        serial = boot_until_bootguard(work, img, f"rollback-{attempt}")
        state = boot_state(img)
        log(f"unconfirmed boot {attempt}: attempts={state.get('BOOT_ATTEMPTS')} "
            f"fallback={state.get('BOOTGUARD_FALLBACK')}")
        assert "BootGuard: choosing slot B" in serial, serial[-1500:]
        assert slot_status(state, "B") != "HEALTHY", "slot B confirmed without a login"
    after = ("zupdate status > /var/log/rb_status.txt\n"
             "echo DONE > /var/log/rb_done.txt\n")
    (work / "seed" / "run3.sh").write_text(after)
    mcopy(img, DATA_START * 512, work / "seed" / "run3.sh", "/var/log/run.sh")
    serial = boot_and_run(work, img, "rollback-final", False, "rb_done.txt", 300)
    status = read_log(img, "rb_status.txt")
    state = boot_state(img)
    log("rollback status: " + status.strip().replace("\n", " | ")[:500])
    assert "BootGuard: choosing slot A" in serial, serial[-1500:]
    assert running_build(status) == args.build_a, status
    assert booted_slot(status) == "A", status
    assert state.get("ACTIVE_SLOT") == "A" and slot_status(state, "B") == "FAILED", state
    log("PASS rollback: three unconfirmed boots of B -> BootGuard fell back to A")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--kernel-a", type=Path, required=True)
    ap.add_argument("--kernel-b", type=Path, required=True)
    ap.add_argument("--build-a", type=int, required=True)
    ap.add_argument("--build-b", type=int, required=True)
    ap.add_argument("--version", default="1.0.2")
    ap.add_argument("--private-key", type=Path, required=True)
    ap.add_argument("--foreign-private-key", type=Path, required=True)
    ap.add_argument("--iso", type=Path, default=ROOT / "output-x64/ZonderqOS.iso")
    ap.add_argument("--bootguard", type=Path, default=ROOT / "tools/bootguard/build/bootguard.efi")
    ap.add_argument("--scenario", choices=["all", "reject", "update", "rollback"], default="all")
    ap.add_argument("--keep", type=Path, help="keep work files (disk images, serial logs) here")
    args = ap.parse_args()

    for tool in ("qemu-system-x86_64", "mcopy", "mtype", "mmd", "sfdisk", "mkfs.vfat", "xorriso", "openssl"):
        if shutil.which(tool) is None:
            raise SystemExit(f"missing tool: {tool}")
    for path in (OVMF_CODE, OVMF_VARS, args.kernel_a, args.kernel_b, args.iso,
                 args.private_key, args.foreign_private_key):
        if not path.exists():
            raise SystemExit(f"missing input: {path}")
    if not args.bootguard.exists():
        subprocess.run(["make", "-C", str(ROOT / "tools/bootguard"), "all"], check=True,
                       stdout=subprocess.DEVNULL)

    work = Path(tempfile.mkdtemp(prefix="zq-ota-e2e-")) if args.keep is None else args.keep
    work.mkdir(parents=True, exist_ok=True)
    # On the ISO, BOOTX64.EFI is Limine itself; the installer stores it as LIMINE.EFI.
    args.limine_efi = work / "LIMINE.EFI"
    subprocess.run(["xorriso", "-osirrox", "on", "-indev", str(args.iso), "-extract",
                    "/EFI/BOOT/BOOTX64.EFI", str(args.limine_efi)], check=True,
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        if args.scenario in ("all", "reject"):
            (work / "reject").mkdir(exist_ok=True)
            scenario_reject(work / "reject", args)
        staged = None
        if args.scenario in ("all", "update", "rollback"):
            (work / "update").mkdir(exist_ok=True)
            staged = scenario_update(work / "update", args)
        if args.scenario in ("all", "rollback"):
            (work / "rollback").mkdir(exist_ok=True)
            scenario_rollback(work / "rollback", args, staged)
        log("ALL SCENARIOS PASSED")
        return 0
    finally:
        if args.keep is None:
            shutil.rmtree(work, ignore_errors=True)
        else:
            log(f"work files kept in {work}")


if __name__ == "__main__":
    sys.exit(main())
