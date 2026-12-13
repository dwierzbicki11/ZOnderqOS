#!/usr/bin/env python3
"""Stage a signed update on an explicitly selected, writable data volume."""
import argparse
import importlib.util
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import tempfile
from urllib.parse import quote, urlsplit

TOOLS = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("release_bundle", TOOLS / "verify-release-bundle.py")
bundle = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(bundle)


def download(base, relative, output, limit):
    output.parent.mkdir(parents=True, exist_ok=True)
    subprocess.run([
        "curl", "--disable", "--fail", "--silent", "--show-error", "--location",
        "--proto", "=https", "--proto-redir", "=https", "--connect-timeout", "15",
        "--max-time", "180", "--max-filesize", str(max(1, limit)),
        "--output", str(output), "--", base + "/" + quote(str(relative), safe="/"),
    ], check=True)
    if output.stat().st_size > limit:
        raise ValueError(f"Oversized artifact: {relative}")


def installed_version(version, build):
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version):
        raise ValueError("Expected a numeric major.minor.patch version.")
    parts = (*map(int, version.split(".")), int(build))
    if any(not 0 <= part <= 2147483647 for part in parts):
        raise ValueError("Version or build out of range.")
    return parts


def stage(base, root, key, arch, current):
    url = urlsplit(base)
    if url.scheme != "https" or not url.hostname or url.username is not None or url.query or url.fragment:
        raise ValueError("Configure an HTTPS release directory without credentials, query or fragment.")
    base = base.rstrip("/")
    target = root / "updates"
    if target.is_symlink() or (target.exists() and (not target.is_dir() or any(target.iterdir()))):
        raise ValueError("An existing update must be cleared or archived before staging another.")
    with tempfile.TemporaryDirectory(prefix=".zupdate-", dir=root) as temporary:
        package = Path(temporary) / "bundle"
        manifest = package / "update.manifest"
        signature = package / "update.manifest.sig"
        download(base, manifest.name, manifest, bundle.MAX_MANIFEST)
        download(base, signature.name, signature, 64)
        if signature.stat().st_size != 64:
            raise ValueError("Invalid Ed25519 signature length.")
        bundle.openssl("verify", package, key)
        values, files = bundle.parse_manifest(manifest.read_bytes())
        version = installed_version(values["VERSION"], values["BUILD"])
        if values["ARCH"] != arch or version <= current:
            raise ValueError("Update is not newer or targets a different architecture.")
        kernel = bundle.relative_path(values["KERNEL_IMAGE"])
        payload = bundle.relative_path(values["PAYLOAD_DIR"])
        paths = {manifest.name.casefold(), signature.name.casefold()}
        artifacts = [(kernel, 64 * 1024 * 1024)]
        for relative, _, size in files:
            if size > 32 * 1024 * 1024:
                raise ValueError(f"Payload exceeds size limit: {relative}")
            artifacts.append((payload / relative, size))
        for relative, limit in artifacts:
            name = str(relative).casefold()
            if name in paths or any(p.startswith(name + "/") or name.startswith(p + "/") for p in paths):
                raise ValueError(f"Conflicting artifact path: {relative}")
            paths.add(name)
            download(base, relative, package / relative, limit)
        bundle.check_files(package, values, files)
        subprocess.run(["sync", "-f", str(package)], check=True)
        package.rename(target)
        subprocess.run(["sync", "-f", str(root)], check=True)
    return values


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("volume", type=Path, help="Mount point of the ZonderqOS data volume")
    parser.add_argument("--source", default=os.environ.get("ZONDERQ_UPDATE_SOURCE"),
                        help="HTTPS directory containing the signed release artifacts")
    parser.add_argument("--arch", choices=["x86_64", "arm64"], required=True)
    parser.add_argument("--installed-version", required=True)
    parser.add_argument("--installed-build", required=True, type=int)
    args = parser.parse_args()
    if not args.source:
        parser.error("Configure --source or ZONDERQ_UPDATE_SOURCE.")
    root = args.volume.resolve(strict=True)
    if root == Path("/") or not root.is_mount():
        parser.error("Select an explicitly mounted data volume.")
    label = subprocess.check_output(
        ["findmnt", "--noheadings", "--raw", "--output", "LABEL", "--mountpoint", str(root)],
        text=True).strip()
    if label != "ZONDERQDATA":
        parser.error("Selected volume must have the ZONDERQDATA filesystem label.")
    current = installed_version(args.installed_version, args.installed_build)
    values = stage(args.source, root, TOOLS.parent / "keys/zonderq-release-ed25519.pub",
                   args.arch, current)
    print(f'Staged verified update {values["VERSION"]} (build {values["BUILD"]}).')


def interrupted(_signal, _frame):
    raise KeyboardInterrupt("Interrupted")


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, interrupted)
    try:
        main()
    except (OSError, ValueError, subprocess.SubprocessError, KeyboardInterrupt) as error:
        sys.exit(f"Update sync failed: {error}")
