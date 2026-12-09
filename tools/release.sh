#!/usr/bin/env bash
# Build a ZonderqOS x86_64 release from the current commit.
#
#   tools/release.sh            build, sign and collect artifacts
#   tools/release.sh --check    only run the preflight checks
#
# Produces output-release/<DisplayVersion>/ with:
#   ZonderqOS-x86_64.iso, ZonderqOS-x86_64.elf, ota/ (signed OTA bundle), SHA256SUMS
#
# Guarantees:
#   * the working tree is clean, so the commit stamped into the kernel is the
#     commit you tag (no "-dirty" kernels in releases);
#   * the kernel trusts keys/zonderq-release-ed25519.pub and the OTA bundle is
#     signed by the matching private key and verified before you see it;
#   * an existing tag for this version is never moved.
#
# Private key: $ZONDERQ_RELEASE_PRIVATE_KEY
#   (default ~/.config/zonderqos/release/zonderq-release-ed25519.private.pem)
# Nothing is pushed or published; the script prints the tag command at the end.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PUBLIC="$ROOT/keys/zonderq-release-ed25519.pub"
PRIVATE="${ZONDERQ_RELEASE_PRIVATE_KEY:-$HOME/.config/zonderqos/release/zonderq-release-ed25519.private.pem}"
INFO="$ROOT/source/Core/KernelBuildInfo.cs"
CHECK_ONLY=0
[[ "${1:-}" == "--check" ]] && CHECK_ONLY=1

fail() { printf '[RELEASE][ERROR] %s\n' "$*" >&2; exit 1; }
say() { printf '[RELEASE] %s\n' "$*"; }

cd "$ROOT"
for tool in git openssl python3 sha256sum; do
  command -v "$tool" >/dev/null 2>&1 || fail "Missing required tool: $tool"
done

# The x86_64 values: lines inside "#if ZONDERQ_RPI4 ... #else" (the Raspberry Pi 4 line) are skipped.
field() { awk '/^#if ZONDERQ_RPI4/{skip=1;next} skip&&/^#(else|endif)/{skip=0;next} !skip' "$INFO" | sed -n "s/.*$1 = \"\{0,1\}\([^\";]*\)\"\{0,1\};.*/\1/p" | head -1; }
DISPLAY_VERSION="$(field 'const string DisplayVersion')"
KERNEL_VERSION="$(field 'const string KernelVersion')"
KERNEL_BUILD="$(field 'const int KernelBuild')"
[[ "$DISPLAY_VERSION" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[a-z0-9.]+)?$ ]] || fail "Cannot read DisplayVersion from $INFO"
[[ "$KERNEL_VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail "Cannot read KernelVersion from $INFO"
[[ "$KERNEL_BUILD" =~ ^[0-9]+$ ]] || fail "Cannot read KernelBuild from $INFO"

# 1. Clean tree: tracked changes anywhere, or untracked files in build inputs.
[[ -z "$(git status --porcelain --untracked-files=no)" ]] || fail "Working tree has uncommitted changes"
[[ -z "$(git status --porcelain -- source keys tools Kernel.cs ZonderqOS.csproj | grep '^??' || true)" ]] \
  || fail "Untracked files in build inputs (source/ keys/ tools/)"
COMMIT_FULL="$(git rev-parse HEAD)"
COMMIT="$(git rev-parse --short=8 HEAD)"

# 2. Tag must not exist, or must already point at this commit.
if git rev-parse -q --verify "refs/tags/$DISPLAY_VERSION" >/dev/null; then
  tagged="$(git rev-parse "$DISPLAY_VERSION^{commit}")"
  [[ "$tagged" == "$COMMIT_FULL" ]] || fail "Tag $DISPLAY_VERSION already points at ${tagged:0:8}, not $COMMIT. Bump DisplayVersion/KernelBuild instead of moving a tag."
fi

# 3. Key pair present and matching.
[[ -f "$PUBLIC" ]] || fail "Missing $PUBLIC (run tools/release-keygen.sh)"
[[ -f "$PRIVATE" ]] || fail "Missing private key $PRIVATE (set ZONDERQ_RELEASE_PRIVATE_KEY)"
case "$(stat -c %a "$PRIVATE")" in
  600|400) ;;
  *) fail "Private key $PRIVATE must have mode 600 or 400" ;;
esac
derived="$(openssl pkey -in "$PRIVATE" -pubout -outform DER | od -An -tx1 | tr -d ' \n')"
committed="$(openssl pkey -pubin -in "$PUBLIC" -outform DER | od -An -tx1 | tr -d ' \n')"
[[ "$derived" == "$committed" ]] || fail "Private key does not match keys/zonderq-release-ed25519.pub"
KEY_HEX="${committed: -64}"

say "Version $DISPLAY_VERSION (kernel $KERNEL_VERSION build $KERNEL_BUILD) from commit $COMMIT"
say "Release key ed25519:${KEY_HEX:0:16}"
if [[ $CHECK_ONLY -eq 1 ]]; then
  say "Preflight: PASS"
  exit 0
fi

# 4. Build with the key required.
"$ROOT/tools/build-cosmos-x64.sh" -p:ZonderqRequireReleaseKey=true

ISO="$ROOT/output-x64/ZonderqOS.iso"
ELF="$ROOT/output-x64/ZonderqOS.elf"
[[ -s "$ISO" && -s "$ELF" ]] || fail "Build did not produce ISO and ELF"

# 5. The kernel must carry this commit (not -dirty) and this key.
python3 - "$ELF" "$COMMIT" "$KEY_HEX" <<'PY'
import sys
data = open(sys.argv[1], "rb").read()
def has(text):
    return text.encode("ascii") in data or text.encode("utf-16-le") in data
commit, key = sys.argv[2], sys.argv[3]
if not has(commit) or has(commit + "-dirty"):
    raise SystemExit(f"[RELEASE][ERROR] Kernel is not stamped with clean commit {commit}")
if not has(key):
    raise SystemExit("[RELEASE][ERROR] Kernel does not embed the release public key")
print(f"[RELEASE] Kernel stamp {commit} and release key: PASS")
PY

# 6. Collect artifacts and sign the OTA bundle.
OUT="$ROOT/output-release/$DISPLAY_VERSION"
rm -rf "$OUT"
mkdir -p "$OUT"
cp "$ISO" "$OUT/ZonderqOS-x86_64.iso"
cp "$ELF" "$OUT/ZonderqOS-x86_64.elf"
python3 "$ROOT/tools/build-ota-release.py" \
  --version "$KERNEL_VERSION" --build "$KERNEL_BUILD" --arch x86_64 \
  --kernel "$ELF" --private-key "$PRIVATE" --out-dir "$OUT/ota" \
  --title "ZonderqOS $DISPLAY_VERSION" >/dev/null
python3 "$ROOT/tools/verify-release-bundle.py" verify --bundle "$OUT/ota" --public-key "$PUBLIC" \
  || fail "Signed OTA bundle failed verification"

(cd "$OUT" && find . -type f ! -name SHA256SUMS -printf '%P\n' | LC_ALL=C sort | xargs sha256sum > SHA256SUMS)
cat > "$OUT/RELEASE-INFO.txt" <<EOF
version=$DISPLAY_VERSION
kernel_version=$KERNEL_VERSION
kernel_build=$KERNEL_BUILD
commit=$COMMIT_FULL
release_key=ed25519:${KEY_HEX:0:16}
EOF

say "Artifacts: $OUT"
cat "$OUT/SHA256SUMS"
say "Next steps (nothing was pushed):"
say "  git tag -a $DISPLAY_VERSION $COMMIT_FULL -m \"ZonderqOS $DISPLAY_VERSION\""
say "  git push origin $DISPLAY_VERSION"
say "  Upload ZonderqOS-x86_64.iso, ota/update.manifest, ota/update.manifest.sig, ota/ZonderqOS.elf and SHA256SUMS"
