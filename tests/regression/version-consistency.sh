#!/bin/bash
# Exercise doctor against a staged skill, including a deliberate version drift.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
BIN="${WBCU_BIN:-$ROOT/bin/wbcu}"
[ -x "$BIN" ] || { echo "找不到候选 wbcu：$BIN" >&2; exit 1; }
BIN="$(cd "$(dirname "$BIN")" && pwd)/$(basename "$BIN")"

sandbox="$(mktemp -d)"
trap 'rm -rf "$sandbox"' EXIT
export HOME="$sandbox"
export CFFIXED_USER_HOME="$sandbox"
skill="$sandbox/.workbuddy/skills/workbuddy-third-hand/SKILL.md"
mkdir -p "$(dirname "$skill")"
cp "$ROOT/skills/workbuddy-third-hand/SKILL.md" "$skill"
cd "$sandbox"

"$BIN" doctor --json | python3 -I -c '
import json, sys
from pathlib import Path
report = json.load(sys.stdin)
checks = {check["name"]: check for check in report["checks"]}
assert report["ok"] is True, report
assert Path(checks["skill_file"]["detail"]).samefile(sys.argv[1]), checks["skill_file"]
assert checks["version_match"]["level"] == "pass", checks["version_match"]
assert checks["skill_commands"]["level"] == "pass", checks["skill_commands"]
' "$skill"

python3 -I - "$skill" <<'PY'
import re
import sys
from pathlib import Path

skill = Path(sys.argv[1])
text, count = re.subn(r"^(version:[ \t]*).*$", r"\g<1>0.0.0-drift",
                      skill.read_text(encoding="utf-8"), count=1, flags=re.M)
assert count == 1
skill.write_text(text, encoding="utf-8")
PY

if "$BIN" doctor --json > "$sandbox/drift.json"; then
  echo "doctor 接受了版本漂移" >&2
  exit 1
fi
python3 -I - "$sandbox/drift.json" <<'PY'
import json
import sys
from pathlib import Path

report = json.loads(Path(sys.argv[1]).read_text())
assert report["verdict"] == "broken", report
assert any(check["name"] == "version_match" and check["level"] == "fail"
           for check in report["checks"]), report
PY
echo "doctor 通过同版本检查并检测到刻意引入的版本漂移。"
