#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
MODE="${1:-disk}"

export ZONDERQ_COSMOS_VERSION=3.0.100
export ZONDERQ_COSMOS_TAG=v3.0.100
export ZONDERQ_3095_NATIVE_STAGE4=true
export ZONDERQ_3100_SMP=true
export ZONDERQ_3095_WORK_DIR="${ZONDERQ_3095_WORK_DIR:-$HOME/.cache/zonderqos-cosmos-3100}"

exec bash "$ROOT/tools/build-cosmos-3095-local.sh" "$MODE"
