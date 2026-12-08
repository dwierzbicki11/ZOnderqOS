#!/usr/bin/env bash
# Generate the ZonderqOS release signing key pair.
#
#   private key -> $ZONDERQ_RELEASE_KEY_DIR (default ~/.config/zonderqos/release), mode 600
#   public key  -> keys/zonderq-release-ed25519.pub (committed; compiled into every kernel)
#
# The private key is the root of trust for OTA updates: anyone holding it can
# ship code that installed systems will accept. Back it up offline. Losing it
# means installed systems can only move to a new key through a manual reinstall.
#
# Refuses to overwrite an existing key pair.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
KEY_DIR="${ZONDERQ_RELEASE_KEY_DIR:-$HOME/.config/zonderqos/release}"
PRIVATE="$KEY_DIR/zonderq-release-ed25519.private.pem"
PUBLIC="${ZONDERQ_RELEASE_PUBLIC_KEY_OUT:-$ROOT/keys/zonderq-release-ed25519.pub}"

fail() { printf '[RELEASE-KEYGEN][ERROR] %s\n' "$*" >&2; exit 1; }

command -v openssl >/dev/null 2>&1 || fail "openssl is required"
[[ -e "$PRIVATE" ]] && fail "Private key already exists: $PRIVATE (refusing to overwrite)"
[[ -e "$PUBLIC" ]] && fail "Public key already exists: $PUBLIC (refusing to overwrite)"
case "$KEY_DIR" in
  "$ROOT"|"$ROOT"/*) fail "Private key directory must be outside the repository" ;;
esac

umask 077
mkdir -p "$KEY_DIR" "$(dirname "$PUBLIC")"
chmod 700 "$KEY_DIR"
openssl genpkey -algorithm ED25519 -out "$PRIVATE"
chmod 600 "$PRIVATE"
openssl pkey -in "$PRIVATE" -pubout -out "$PUBLIC"
chmod 644 "$PUBLIC"

key_hex="$(openssl pkey -pubin -in "$PUBLIC" -outform DER | tail -c 32 | od -An -tx1 | tr -d ' \n')"
printf '[RELEASE-KEYGEN] Private key: %s (keep secret, back up offline)\n' "$PRIVATE"
printf '[RELEASE-KEYGEN] Public key:  %s (commit this file)\n' "$PUBLIC"
printf '[RELEASE-KEYGEN] Key id:      ed25519:%s (shown by "zupdate status")\n' "${key_hex:0:16}"
