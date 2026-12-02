#!/bin/sh
# First command in a WorkBuddy Third Hand task. Keep offline/local execution usable.
dir=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd) || exit 1
case "${1:-}" in ''|--force|--check-only|--) ;; *) set -- -- "$@";; esac
node_bin=${WB_NODE:-}
if [ ! -x "$node_bin" ]; then node_bin=$(command -v node || :); fi
if [ ! -x "$node_bin" ]; then
  for candidate in "$HOME"/.workbuddy/binaries/node/versions/*/bin/node; do
    if [ -x "$candidate" ]; then node_bin=$candidate; break; fi
  done
fi
if [ -x "$node_bin" ] && [ -f "$dir/preflight.cjs" ]; then
  exec "$node_bin" "$dir/preflight.cjs" "$@"
fi
echo "Third Hand: Node unavailable; using local engine." >&2
while [ "$#" -gt 0 ]; do case "$1" in --force|--check-only) shift;; --) shift; break;; *) break;; esac; done
if [ "$#" -eq 0 ]; then set -- version; fi
exec "${WBCU_BIN:-$HOME/.local/bin/wbcu}" "$@"
