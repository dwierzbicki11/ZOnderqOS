#!/usr/bin/env bash
# Assemble the Raspberry Pi 4 (ARM64) release package:
#   dist/rpi4/ZonderqOS-<version>-rpi4-sdcard.zip   (+ .sha256; a trailing -rpi4 in <version> is not repeated)
#
#   tools/rpi4/package-rpi4-release.sh <version> [kernel.elf]
#
# Contents: the ZonderqOS kernel (default: output-rpi4-diag/ZonderqOS.elf from
# tools/build-rpi4-diag.sh), Limine BOOTAA64.EFI from the Cosmos build
# tools, the pftf RPi4 UEFI firmware v1.53 (downloaded, sha256-pinned) with the
# ZonderqOS HDMI settings appended to config.txt, limine.conf, make-rpi4-sd.sh.
# Refuses a dirty work tree so the package matches a commit.
set -euo pipefail
VERSION="${1:?usage: $0 <version> [kernel.elf]}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
KERNEL="${2:-$ROOT/output-rpi4-diag/ZonderqOS.elf}"
FW_URL="https://github.com/pftf/RPi4/releases/download/v1.53/RPi4_UEFI_Firmware_v1.53.zip"
FW_SHA="ca9973e2a7a546b3df871cfb7382e656829114b6dfa424f40dc67cc90a217d88"
COSMOS_VERSION="$(sed -n 's/.*Sdk="Cosmos\.Sdk\/\([0-9.]*\)".*/\1/p' "$ROOT/ZonderqOS.csproj" | head -1)"
LIMINE="$HOME/.nuget/packages/cosmos.build.common/$COSMOS_VERSION/tools/Limine/BOOTAA64.EFI"
die() { echo "[RPI4-PKG][ERROR] $*" >&2; exit 1; }

cd "$ROOT"
[[ -z "$(git status --porcelain --untracked-files=no)" ]] || die "work tree has uncommitted changes"
[[ -s "$KERNEL" ]] || die "missing kernel $KERNEL (run tools/build-rpi4-diag.sh)"
[[ -s "$LIMINE" ]] || die "missing $LIMINE"
COMMIT="$(git rev-parse --short=8 HEAD)"

WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT
curl -fsSL -o "$WORK/fw.zip" "$FW_URL"
ACTUAL="$(sha256sum "$WORK/fw.zip" | cut -d' ' -f1)"
[[ "$ACTUAL" == "$FW_SHA" ]] || die "pftf firmware sha256 mismatch: $ACTUAL"

PKG="ZonderqOS-${VERSION%-rpi4}-rpi4-sdcard"
D="$WORK/$PKG"; mkdir -p "$D/fw"
(cd "$D/fw" && unzip -q "$WORK/fw.zip")
sed -i '/^hdmi_force_hotplug=1$/d' "$D/fw/config.txt"
cat "$ROOT/tools/rpi4/config.txt.append" >> "$D/fw/config.txt"
cp "$KERNEL" "$D/ZonderqOS.elf"
cp "$LIMINE" "$D/BOOTAA64.EFI"
cp "$ROOT/tools/rpi4/limine.conf" "$ROOT/tools/rpi4/make-rpi4-sd.sh" "$ROOT/tools/rpi4/README.md" "$D/"
chmod +x "$D/make-rpi4-sd.sh"
printf 'ZonderqOS %s (Raspberry Pi 4, ARM64)\nsource commit: %s\n' "$VERSION" "$COMMIT" > "$D/VERSION.txt"
(cd "$D" && find . -type f ! -name SHA256SUMS -print0 | sort -z | xargs -0 sha256sum > SHA256SUMS)

mkdir -p "$ROOT/dist/rpi4"
OUT="$ROOT/dist/rpi4/$PKG.zip"; rm -f "$OUT"
(cd "$WORK" && zip -q -r -X "$OUT" "$PKG")
(cd "$ROOT/dist/rpi4" && sha256sum "$PKG.zip" > "$PKG.zip.sha256")
echo "[RPI4-PKG] $OUT"
cat "$ROOT/dist/rpi4/$PKG.zip.sha256"
echo "[RPI4-PKG] kernel sha256: $(sha256sum "$KERNEL" | cut -d' ' -f1)  commit $COMMIT"
