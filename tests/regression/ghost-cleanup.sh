#!/bin/bash
# Ghost v2 regression. Use a candidate build and isolated daemon/session state.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"

exec python3 -I -u "$HERE/ghost-lifecycle.py" \
  "${WBCU_BIN:-$ROOT/bin/wbcu}" \
  "${WBCU_GHOST_OVERLAY_BUNDLE:-$ROOT/build/ThirdHandOverlay.app}" \
  "${WBCU_GHOST_TEST_APP:-com.apple.calculator}" \
  "${WBCU_GHOST_TEST_VERSION:-}"
