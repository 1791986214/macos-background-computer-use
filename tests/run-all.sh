#!/bin/bash
# Test lanes. The default and "unit" require no desktop interaction.
set -uo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(cd "$HERE/.." && pwd)"
MODE="${1:-unit}"
PASS=0
FAIL=0
SKIPPED=0

usage() {
  cat <<'HELP'
Usage: tests/run-all.sh [unit|bound|ghost|fixture|desktop|all|interactive|app-matrix]
  unit         Native self-test, installation version check, Node MCP, Python workflow (default)
  bound        AX/workflow acceptance against an already-open background TestTarget
  ghost        Isolated overlay and session lifecycle against an already-open TestTarget
  fixture      Build and run legacy GUI tests using TestTarget and Cover
  desktop      Legacy Calculator and foreground activation tests
  all          unit + bound + ghost + fixture + desktop, on a dedicated Mac desktop
  interactive  User-input concurrency, with a participant at the Mac
  app-matrix   Legacy real-app compatibility, on a disposable desktop/workspace
Exit: 0 all selected groups passed, 1 failure, 77 incomplete, 2 invalid usage.
See docs/ci-acceptance.md for setup and side effects.
HELP
}

case "$MODE" in
  unit|bound|ghost|fixture|desktop|all|interactive|app-matrix) ;;
  -h|--help) usage; exit 0 ;;
  *) usage >&2; exit 2 ;;
esac
[ "$#" -le 1 ] || { usage >&2; exit 2; }

LOG="$(mktemp)" || exit 1
trap 'rm -f "$LOG"' EXIT
cd "$ROOT" || exit 1

# Some historical scripts return zero after skipping assertions. Read only the
# known summary formats, preserving the command exit status and original output.
run_check() {
  local name="$1" rc
  shift
  printf '\n######## %s ########\n' "$name"
  "$@" 2>&1 | tee "$LOG"
  rc=$?
  if { [ "$rc" -ne 0 ] && [ "$rc" -ne 77 ]; } ||
     grep -Eq '失败 [1-9][0-9]* 项|→ 记为 fail' "$LOG"; then
    FAIL=$((FAIL + 1))
    printf 'FAIL %s (exit %s)\n' "$name" "$rc"
  elif [ "$rc" -eq 77 ] ||
       grep -Eq '^SKIP([[:space:]]|$)|^INCOMPLETE([[:space:]]|$)|通过，但有 [1-9][0-9]* 项跳过|/ 警告 [1-9][0-9]*$|Safari / Electron / 多窗口应用：Not Tested|^# skipped [1-9][0-9]*$|^OK \(skipped=[1-9][0-9]*\)' "$LOG"; then
    SKIPPED=$((SKIPPED + 1))
    printf 'SKIP %s (incomplete)\n' "$name"
  else
    PASS=$((PASS + 1))
    printf 'PASS %s\n' "$name"
  fi
}

run_unit() {
  run_check native-unit "$HERE/unit/run.sh"
  run_check upstream-preflight node --test "$HERE/unit/third-hand-preflight.cjs" "$HERE/unit/third-hand-install-update.cjs"
  run_check version-consistency "$HERE/regression/version-consistency.sh"
  run_check mcp-stdio node --test "$HERE/unit/mcp-stdio.mjs"
  run_check workflow-unit python3 -I -B "$HERE/harness/test_workflow.py"
}

# This demo consumes the current fixture and historically asserts less in its
# exit code than it reports. Establish a fresh fixture and check its evidence.
background_demo() (
  source "$HERE/lib.sh"
  source "$HERE/lib-lab.sh"
  local evidence rc
  evidence="$(mktemp)" || exit 1
  trap 'lab_stop; rm -f "$evidence"' EXIT
  lab_start_target || exit 1
  lab_cover_far
  "$HERE/integration/background-demo.sh" | tee "$evidence"
  rc=$?
  [ "$rc" -eq 0 ] || exit "$rc"
  grep -Eq '^计数器 .*变化 \+3$' "$evidence" &&
    grep -Eq '^鼠标位移[[:space:]]+0 px$' "$evidence" &&
    grep -Eq '^目标应用是否被激活[[:space:]]+✅ 否$' "$evidence"
)

run_fixture() {
  local passed_before="$PASS" test_name
  run_check fixture-build "$HERE/integration/build-fixture.sh"
  if [ "$PASS" -eq "$passed_before" ]; then
    run_check fixture-gui printf 'SKIP fixture targets unavailable\n'
    return
  fi
  run_check background-demo background_demo
  for test_name in cursor-window-bounds background-targeted-click window-switch-isolation \
      occlusion-behavior occlusion-layers; do
    run_check "$test_name" "$HERE/regression/$test_name.sh"
  done
}

# These historical entry points have nested calls that resolve the checkout
# engine independently of WBCU_BIN.
require_checkout_engine() {
  if [ -n "${WBCU_BIN:-}" ] && ! [ "$WBCU_BIN" -ef "$ROOT/bin/wbcu" ]; then
    echo "This lane uses the checkout bin/wbcu for both top-level and nested calls." >&2
    return 1
  fi
}

bound_workflow() {
  require_checkout_engine || return 1
  python3 -I -B "$HERE/regression/mac-bound-workflow.py"
}

app_matrix() {
  require_checkout_engine || return 1
  "$HERE/regression/app-matrix.sh"
}

run_ghost() {
  WBCU_GHOST_TEST_APP="${WBCU_GHOST_TEST_APP:-com.tencent.wbcu.lab}" \
    run_check ghost-cleanup "$HERE/regression/ghost-cleanup.sh"
}

run_desktop() {
  run_check desktop-session "$HERE/integration/session.sh"
  run_check no-reactivation "$HERE/regression/no-reactivation.sh"
  run_check legacy-verify "$HERE/regression/verify.sh" com.apple.calculator
}

case "$MODE" in
  unit) run_unit ;;
  bound) run_check bound-workflow bound_workflow ;;
  ghost) run_ghost ;;
  fixture) run_fixture ;;
  desktop) run_desktop ;;
  all)
    run_unit
    run_check bound-workflow bound_workflow
    run_ghost
    run_fixture
    run_desktop
    ;;
  interactive) run_check user-concurrent "$HERE/concurrency/user-concurrent.sh" 8 26 ;;
  app-matrix) run_check app-matrix app_matrix ;;
esac

printf '\n%s: %d passed, %d failed, %d skipped or incomplete\n' "$MODE" "$PASS" "$FAIL" "$SKIPPED"
[ "$FAIL" -eq 0 ] || exit 1
[ "$SKIPPED" -eq 0 ] || exit 77
