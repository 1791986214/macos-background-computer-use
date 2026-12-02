#!/bin/bash
# pack.sh — 打「发给别人」的分发包
#
#   ./scripts/pack.sh            # 产出 dist/third-hand-v<ver>-full.zip 与 -skill-only.zip
#
# 两个包的区别：
#   full      = 二进制 + 覆盖层 + 技能 + Python 工具 + 安装脚本 + 文档
#   skill-only= 只有 SKILL.md / examples / references（对方自己 clone 仓库装二进制）
#
# 为什么要打包脚本：手工 zip 容易漏文件、容易把绝对路径打进包里（解压出来是 Users/lang/...），
# 也容易忘记先跑 install.sh 把技能同步到本地。这里把三件事一起做掉。
set -euo pipefail

REPO="$(cd "$(dirname "$0")/.." && pwd)"
[ -x "$REPO/bin/wbcu" ] || { echo "先构建：./scripts/build.sh" >&2; exit 1; }
VER="$("$REPO/bin/wbcu" version)"
[ -n "$VER" ] || { echo "读不到版本，先 ./scripts/build.sh" >&2; exit 1; }

SKILL_SRC="$REPO/skills/workbuddy-third-hand"
OVERLAY="$REPO/build/ThirdHandOverlay.app"
# Signing the App again changes the embedded binary, but preserves its Mach-O UUID.
ENGINE_UUID="$(dwarfdump --uuid "$REPO/bin/wbcu" | awk '{print $2, $3}')"
OVERLAY_UUID="$(dwarfdump --uuid "$OVERLAY/Contents/MacOS/wbcu" | awk '{print $2, $3}')"
if [ "$(awk '/^version:/ { print $2; exit }' "$SKILL_SRC/SKILL.md")" != "$VER" ] ||
   [ "$ENGINE_UUID" != "$OVERLAY_UUID" ] || [ -z "$ENGINE_UUID" ] ||
   [ "$(plutil -extract CFBundleShortVersionString raw "$OVERLAY/Contents/Info.plist")" != "$VER" ]; then
  echo "引擎、覆盖层与技能版本必须一致，请重新构建。" >&2
  exit 1
fi
if ! lipo "$REPO/bin/wbcu" -verify_arch arm64; then
  echo "完整包需要 Apple Silicon (arm64) 引擎。" >&2
  exit 1
fi

STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT
PKG="$STAGE/third-hand-v$VER"
mkdir -p "$PKG/bin" "$PKG/skill" "$PKG/harnesses" "$PKG/docs" "$PKG/mcp"
cp "$REPO/mcp/wbcu-mcp" "$REPO/mcp/wbcu-mcp.mjs" "$PKG/mcp/"

cp "$REPO/bin/wbcu" "$PKG/bin/wbcu"
cp -R "$SKILL_SRC" "$PKG/skill/"
cp -R "$OVERLAY" "$PKG/"
for harness in discover textutil workflow; do
  install -m 0755 "$REPO/harnesses/$harness.py" "$PKG/harnesses/$harness.py"
done
cp "$REPO/docs/office-harness.md" "$REPO/docs/workflow-memory.md" "$PKG/docs/"
cp "$REPO/dist-src/README.md" "$PKG/README.md"
install -m 0755 "$REPO/dist-src/install.command" "$PKG/install.command"

FULL="third-hand-v$VER-full.zip"
SKILL_ONLY="third-hand-v$VER-skill-only.zip"
( cd "$STAGE" && zip -qr "$FULL" "third-hand-v$VER" -x "*.DS_Store" )
( cd "$SKILL_SRC/.." && zip -qr "$STAGE/$SKILL_ONLY" "workbuddy-third-hand" -x "*.DS_Store" )
mkdir -p "$REPO/dist"
mv "$STAGE/$FULL" "$STAGE/$SKILL_ONLY" "$REPO/dist/"

echo "✅ 产物："
ls -lh "$REPO/dist"/third-hand-v"$VER"-*.zip | awk '{print "   "$5"  "$9}'
echo
shasum -a 256 "$REPO/dist"/third-hand-v"$VER"-*.zip | sed 's/^/   /'
