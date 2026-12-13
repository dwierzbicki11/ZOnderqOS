#!/usr/bin/env python3
"""Write a complete bootable ISO to a uniquely identified, idle USB disk."""
import argparse
import json
import os
import re
from pathlib import Path
import shutil
import stat
import subprocess
import sys


def inventory():
    return json.loads(subprocess.check_output([
        "lsblk", "--json", "--tree", "--bytes", "--paths", "--output",
        "PATH,TYPE,TRAN,MODEL,SIZE,SERIAL,WWN,MAJ:MIN,MOUNTPOINTS,FSTYPE,PARTTYPE",
    ]))["blockdevices"]


def validate(devices, path):
    matches = [disk for disk in devices if disk["path"] == path]
    if len(matches) != 1:
        raise ValueError("Target must resolve uniquely to a whole disk.")
    disk = matches[0]
    if disk["type"] != "disk" or disk["tran"] != "usb":
        raise ValueError("Target must be a whole USB disk.")
    field = "wwn" if disk["wwn"] else "serial"
    identifier = (disk[field] or "").strip()
    if (not re.fullmatch(r"[A-Za-z0-9_.:+-]+", identifier) or
            not identifier.lower().removeprefix("0x").strip("0") or
            sum((item[field] or "").strip().casefold() == identifier.casefold()
                for item in devices) != 1):
        raise ValueError("Missing or ambiguous USB hardware identifier.")
    partitions = disk.get("children", [])
    if any(item["type"] != "part" or item.get("children") for item in partitions):
        raise ValueError("Target has dependent block devices.")
    for item in [disk, *partitions]:
        if any(item["mountpoints"] or []):
            raise ValueError("Target contains a mounted filesystem or active swap.")
        if item["fstype"] in {"swap", "LVM2_member", "crypto_LUKS", "linux_raid_member",
                              "zfs_member", "btrfs"}:
            raise ValueError("Target contains system or multi-device storage metadata.")
        if (item["parttype"] or "").lower() in {"0xef", "c12a7328-f81f-11d2-ba4b-00a0c93ec93b"}:
            raise ValueError("Target contains an EFI system partition.")
    return disk, identifier


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("device", type=Path)
    parser.add_argument("iso", type=Path)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--apply", action="store_true", help="Ask for confirmation and write the ISO")
    mode.add_argument("--dry-run", action="store_true", help="Validate the target without writing (default)")
    opts = parser.parse_args()
    path = str(opts.device.resolve(strict=True))
    with opts.iso.open("rb") as image:
        info = os.fstat(image.fileno())
        if not stat.S_ISREG(info.st_mode) or info.st_size <= 512:
            raise ValueError("ISO must be a nonempty regular disk image.")
        disk, identifier = validate(inventory(), path)
        if info.st_size > disk["size"]:
            raise ValueError("Image exceeds target capacity.")
        print(f'{path} | model={disk["model"] or "unknown"!r} | {disk["size"]} bytes | '
              f'serial={disk["serial"] or "unavailable"!r} | WWN={disk["wwn"] or "unavailable"!r}')
        if not opts.apply:
            print("Dry run. No data written.")
            return
        token = f"ERASE {path} {identifier}"
        if not sys.stdin.isatty() or input(f"Type {token} to overwrite this disk: ") != token:
            raise ValueError("Write cancelled.")
        # Linux rejects an exclusive open while a partition is mounted or held.
        fd = os.open(path, os.O_WRONLY | os.O_EXCL | os.O_NOFOLLOW)
        with os.fdopen(fd, "wb") as target:
            device = os.fstat(target.fileno())
            if (not stat.S_ISBLK(device.st_mode) or
                    f"{os.major(device.st_rdev)}:{os.minor(device.st_rdev)}" != disk["maj:min"] or
                    validate(inventory(), path) != (disk, identifier)):
                raise ValueError("Target changed during confirmation.")
            shutil.copyfileobj(image, target, 1024 * 1024)
            target.flush()
            os.fsync(target.fileno())
    print("ISO write completed.")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, EOFError, subprocess.SubprocessError) as error:
        sys.exit(f"Flash failed: {error}")
