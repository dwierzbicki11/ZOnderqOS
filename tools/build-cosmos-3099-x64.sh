#!/usr/bin/env bash
# Compatibility name: the x64 build now follows the Cosmos version pinned in
# ZonderqOS.csproj. Use tools/build-cosmos-x64.sh.
exec "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/build-cosmos-x64.sh" "$@"
