import copy
import importlib.util
from pathlib import Path
import subprocess

import pytest

TOOLS = Path(__file__).resolve().parents[1] / "tools"


def load(name):
    spec = importlib.util.spec_from_file_location(name, TOOLS / (name + ".py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


flash = load("flash-clean-to-usb")
ota = load("zupdate-cloud-sync")


def disk():
    return dict(path="/dev/test", type="disk", tran="usb", model="Test", size=1000,
                serial="unique", wwn=None, mountpoints=[], fstype=None, parttype=None)


@pytest.mark.parametrize("condition", ["mounted", "efi", "lvm", "holder", "duplicate", "internal", "missing-id"])
def test_flash_rejects_unsafe_target(condition):
    device = disk()
    partition = dict(device, type="part")
    device["children"] = [partition]
    inventory = [device]
    if condition == "mounted":
        partition["mountpoints"] = ["/boot"]
    elif condition == "efi":
        partition["parttype"] = "0xef"
    elif condition == "lvm":
        partition["fstype"] = "LVM2_member"
    elif condition == "holder":
        partition["children"] = [{"type": "crypt"}]
    elif condition == "duplicate":
        inventory.append(dict(copy.deepcopy(device), path="/dev/other"))
    elif condition == "internal":
        device["tran"] = "sata"
    else:
        device["serial"] = None
    with pytest.raises(ValueError):
        flash.validate(inventory, device["path"])


def test_flash_accepts_idle_identified_usb():
    device = disk()
    assert flash.validate([device], device["path"]) == (device, "unique")


@pytest.mark.parametrize("condition", ["valid", "corrupt", "unsigned", "bad-signature", "wrong-arch", "old", "interrupted"])
def test_ota_publishes_only_verified_new_bundle(tmp_path, monkeypatch, condition):
    key, public = tmp_path / "test.key", tmp_path / "test.pub"
    subprocess.run(["openssl", "genpkey", "-algorithm", "ED25519", "-out", key], check=True)
    subprocess.run(["openssl", "pkey", "-in", key, "-pubout", "-out", public], check=True)
    release = tmp_path / "release"
    release.mkdir()
    (release / "kernel.elf").write_bytes(b"test kernel")
    digest, _ = ota.bundle.digest_file(release / "kernel.elf")
    (release / "update.manifest").write_text(
        f"UPDATE_FORMAT=2\nSIGNATURE_ALG=ED25519\nARCH=x86_64\nVERSION=1.0.2\n"
        f"BUILD=42\nKERNEL_IMAGE=kernel.elf\nKERNEL_SHA256={digest}\nPAYLOAD_DIR=payload\n")
    ota.bundle.openssl("sign", release, key)
    if condition == "corrupt":
        (release / "kernel.elf").write_bytes(b"corrupted")
    if condition == "unsigned":
        (release / "update.manifest.sig").unlink()
    if condition == "bad-signature":
        signature = release / "update.manifest.sig"
        data = bytearray(signature.read_bytes())
        data[0] ^= 1
        signature.write_bytes(data)

    def download(base, relative, output, limit):
        if condition == "interrupted" and str(relative) == "kernel.elf":
            raise KeyboardInterrupt
        output.parent.mkdir(parents=True, exist_ok=True)
        output.write_bytes((release / relative).read_bytes())

    monkeypatch.setattr(ota, "download", download)
    volume = tmp_path / "volume"
    volume.mkdir()
    arch = "arm64" if condition == "wrong-arch" else "x86_64"
    current = (1, 0, 2, 42 if condition == "old" else 41)
    if condition == "valid":
        assert ota.stage("https://example.test/release", volume, public, arch, current)["BUILD"] == "42"
        assert (volume / "updates/kernel.elf").read_bytes() == b"test kernel"
    else:
        with pytest.raises((OSError, ValueError, subprocess.CalledProcessError, KeyboardInterrupt)):
            ota.stage("https://example.test/release", volume, public, arch, current)
        assert not list(volume.iterdir())
