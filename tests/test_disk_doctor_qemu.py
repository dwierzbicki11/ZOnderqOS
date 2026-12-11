"""Boot the Cosmos ISO and run Disk Doctor against isolated SATA FAT32 images."""
import hashlib
import json
import socket
import struct
import subprocess
import tempfile
import time
from pathlib import Path

from test_beta_sprint2_storage_qemu import (
    ELF_PATH,
    ISO_PATH,
    create_fat32_mbr_disk,
    kvm_args,
    make_settings_cfg,
    qmp_cmd,
    qmp_type_text,
)

PARTITION_SECTOR = 2048
SECTOR_BYTES = 512
PARTITION_OFFSET = PARTITION_SECTOR * SECTOR_BYTES


def make_target(image, large_file, damaged):
    size_mib = 128 if damaged else 1024
    with image.open("wb") as disk:
        disk.truncate(size_mib * 1024 * 1024)
        mbr = bytearray(SECTOR_BYTES)
        mbr[450] = 0x0C
        struct.pack_into("<II", mbr, 454, PARTITION_SECTOR,
                         size_mib * 2048 - PARTITION_SECTOR)
        mbr[510:512] = b"\x55\xaa"
        disk.write(mbr)

    subprocess.run(["mkfs.fat", "-F", "32", "-s", "1" if damaged else "4",
                    "-n", "DDFAULT" if damaged else "DDCLEAN",
                    "--offset", str(PARTITION_SECTOR), str(image)],
                   check=True, stdout=subprocess.DEVNULL)
    target = f"{image}@@{PARTITION_OFFSET}"
    if not damaged:
        subprocess.run(["mmd", "-i", target, "::/Nested directory"], check=True)
        subprocess.run(["mcopy", "-i", target, str(large_file),
                        "::/Nested directory/Large test file.bin"], check=True)
        return

    with image.open("r+b") as disk:
        disk.seek(PARTITION_OFFSET)
        bpb = disk.read(SECTOR_BYTES)
        reserved = struct.unpack_from("<H", bpb, 14)[0]
        copies = bpb[16]
        fat_size, _, _, root = struct.unpack_from("<IHHI", bpb, 36)
        fsinfo, backup = struct.unpack_from("<HH", bpb, 48)
        root_offset = PARTITION_OFFSET + (
            reserved + copies * fat_size + (root - 2) * bpb[13]) * SECTOR_BYTES

        def write_at(offset, data):
            disk.seek(offset)
            disk.write(data)

        def put_fat(copy, cluster, value):
            write_at(PARTITION_OFFSET + (reserved + copy * fat_size) * SECTOR_BYTES
                     + cluster * 4, struct.pack("<I", value))

        def put_entry(index, name, attr, cluster, size):
            entry = bytearray(32)
            entry[:11] = name
            entry[11] = attr
            struct.pack_into("<HI", entry, 26, cluster, size)
            write_at(root_offset + index * 32, entry)

        put_entry(1, b"LOOP    BIN", 0x20, 3, 1024)
        put_entry(2, b"SHARED  BIN", 0x20, 3, 512)
        put_entry(3, b"INVALID BIN", 0xE0, 7, 8192)
        put_entry(4, b"BROKEN  LFN", 0x0F, 5, 0)
        for copy in range(copies):
            # FAT[1] retains historical dirty-shutdown and drive I/O error flags.
            put_fat(copy, 1, 0x03FFFFFF)
            for cluster, value in ((3, 4), (4, 3), (6, 0x0FFFFFFF), (7, 0x0FFFFFFF)):
                put_fat(copy, cluster, value)
        put_fat(1, 6, 0)
        write_at(PARTITION_OFFSET + backup * SECTOR_BYTES + 13, b"\x02")
        write_at(PARTITION_OFFSET + fsinfo * SECTOR_BYTES + 488, struct.pack("<I", 12))
        write_at(PARTITION_OFFSET + fsinfo * SECTOR_BYTES + 492, struct.pack("<I", 1))


def checksum(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def wait_for(serial, proc, marker, seconds):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        assert proc.poll() is None, f"QEMU exited ({proc.returncode})"
        if serial.exists() and marker in serial.read_text(errors="replace"):
            return
        time.sleep(0.25)
    raise AssertionError(f"Timed out waiting for {marker!r}")


def read_report(system, name):
    return subprocess.check_output(
        ["mtype", "-i", f"{system}@@{PARTITION_OFFSET}", f"::/var/log/dd_{name}.txt"],
        text=True, stderr=subprocess.DEVNULL,
    )


def wait_for_report(system, proc):
    deadline = time.monotonic() + 180
    while time.monotonic() < deadline:
        assert proc.poll() is None, f"QEMU exited ({proc.returncode})"
        try:
            if "disk_doctor_done" in read_report(system, "done"):
                return
        except subprocess.CalledProcessError:
            pass
        time.sleep(1)
    raise AssertionError("Guest did not finish the Disk Doctor script")


def run_disk_doctor(work, inject_read_error=False):
    iso = ISO_PATH
    assert iso.is_file() and ELF_PATH.is_file(), "Build the x64 ISO and ELF first"
    clean = work / "clean.img"
    damaged = work / "damaged.img"
    system = work / "system.img"
    serial = work / "serial.log"
    qmp_socket = work / "qmp"
    large = work / "large.bin"
    with large.open("wb") as stream:
        stream.write(b"Disk Doctor sample")
        stream.truncate(16 * 1024 * 1024)
    make_target(clean, large, False)
    make_target(damaged, large, True)
    targets = [clean, damaged]
    fault_config = work / "read-error.conf"
    fault_lba = 52
    if inject_read_error:
        fault = work / "read-error.img"
        make_target(fault, large, True)
        targets.append(fault)
        fault_config.write_text(
            f'[inject-error]\nevent = "read_aio"\nerrno = "5"\n'
            f'sector = "{PARTITION_SECTOR + fault_lba}"\n'
        )
    originals = [checksum(image) for image in targets]
    commands = [
        "lsblk > /var/log/dd_lsblk.txt",
        "diskdoctor info 1 > /var/log/dd_info.txt",
        "diskdoctor scan 1 --read-data > /var/log/dd_clean.txt",
        "diskdoctor scan 2 > /var/log/dd_damaged.txt",
        "diskdoctor scan 1 > /var/log/dd_repeat.txt",
    ]
    if inject_read_error:
        commands.append("diskdoctor scan 3 > /var/log/dd_io.txt")
    commands.append("echo disk_doctor_done > /var/log/dd_done.txt")
    create_fat32_mbr_disk(
        system, 256, "ZONDERQDATA",
        extra_files={
            "/etc/zonderq/settings.conf": make_settings_cfg(boot_gui=False),
            "/var/log/doctor.sh": "\n".join(commands) + "\n",
        },
        is_zonderqdata=True,
    )
    command = [
        "qemu-system-x86_64", *kvm_args(), "-M", "q35", "-m", "512M", "-vga", "std",
        "-drive", f"file={iso},if=none,id=cd0,format=raw,readonly=on",
        "-device", "ide-cd,drive=cd0,bootindex=0", "-boot", "d",
        "-device", "ich9-ahci,id=ahci0",
        "-display", "none", "-nic", "none", "-serial", f"file:{serial}",
        "-qmp", f"unix:{qmp_socket},server=on,wait=off", "-no-reboot", "-no-shutdown",
    ]
    for index, image in enumerate([system] + targets):
        file = f"blkdebug:{fault_config}:{image}" if index == 3 else str(image)
        command += [
            "-drive", f"file={file},if=none,id=hd{index},format=raw,cache=directsync,rerror=report",
            "-device", f"ide-hd,drive=hd{index},bus=ahci0.{index}",
        ]

    with (work / "qemu.stderr").open("w") as stderr:
        proc = subprocess.Popen(command, stderr=stderr)
        try:
            wait_for(serial, proc, "[Kernel] Calling Run()", 90)
            time.sleep(3)
            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
                conn.settimeout(20)
                conn.connect(str(qmp_socket))
                with conn.makefile("rwb", buffering=0) as channel:
                    json.loads(channel.readline())
                    qmp_cmd(channel, {"execute": "qmp_capabilities"})
                    for line, delay in (("diskdoctor2026", 1.0), ("diskdoctor2026", 3.0),
                                        ("root", 1.0), ("diskdoctor2026", 3.0)):
                        qmp_type_text(channel, line + "\n")
                        time.sleep(delay)
                    qmp_type_text(channel, "sh /var/log/doctor.sh\n")
                    wait_for_report(system, proc)
                    stats = qmp_cmd(channel, {"execute": "query-blockstats"})
                    for index in range(1, len(targets) + 1):
                        name = f"hd{index}"
                        disk_stats = next(disk["stats"] for disk in stats if disk["device"] == name)
                        assert disk_stats["wr_operations"] == 0
                        assert disk_stats["rd_operations"] > 0
                        print(f"{name}: {disk_stats['rd_operations']} reads, 0 writes")
                        if index == 3:
                            assert disk_stats["failed_rd_operations"] > 0
        finally:
            proc.terminate()
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()

    assert [checksum(image) for image in targets] == originals
    reports = {}
    names = ["lsblk", "info", "clean", "damaged", "repeat", "done"]
    if inject_read_error:
        names.append("io")
    for name in names:
        report = read_report(system, name)
        (work / f"{name}.txt").write_text(report)
        reports[name] = report
        print(report.rstrip())
    assert "part2" in reports["lsblk"]
    assert "FAT32 | UUID" in reports["info"]
    assert "payload sectors read=32768" in reports["clean"]
    assert "payload sectors read=0" in reports["repeat"]
    for name in ("clean", "repeat"):
        assert "Progress 100%" in reports[name]
        assert "Disk Doctor | complete | errors=0 | warnings=0" in reports[name]
    for code in ("BACKUP_BOOT", "DIRECTORY_ENTRY", "DIRECTORY_LFN", "CHAIN_LOOP", "CHAIN_SHARED",
                 "FILE_LENGTH", "FAT_MIRROR", "FAT_DIRTY", "FAT_IO_FLAG", "ORPHAN_CLUSTERS",
                 "FSINFO_RANGE", "FSINFO_FREE"):
        assert code in reports["damaged"], f"Missing {code}"
    assert "orphaned=1" in reports["damaged"]
    assert "disk_doctor_done" in reports["done"]
    if inject_read_error:
        assert f"READ_IO | active FAT at partition LBA {fault_lba}:" in reports["io"]
        assert "Disk Doctor | incomplete" in reports["io"]


def test_disk_doctor_qemu():
    with tempfile.TemporaryDirectory(prefix="diskdoctor-") as directory:
        run_disk_doctor(Path(directory))


if __name__ == "__main__":
    import argparse

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("work", type=Path, help="Empty directory for images, serial log and reports")
    parser.add_argument("--inject-read-error", action=argparse.BooleanOptionalAction, default=True,
                        help="Add an AHCI disk with blkdebug EIO (default: enabled)")
    args = parser.parse_args()
    args.work.mkdir()
    run_disk_doctor(args.work, args.inject_read_error)
