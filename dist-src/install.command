#!/bin/bash
# Third Hand 安装脚本（双击即可运行）
set -euo pipefail
cd "$(dirname "$0")" || exit 1
HERE="$(pwd)"
INSTALL_HOME="${DESTDIR:-}$HOME"
BIN_DST="$INSTALL_HOME/.local/bin"
SHARE="$INSTALL_HOME/.local/share/wbcu"
SKILLS="$INSTALL_HOME/.workbuddy/skills"
OVERLAY="$HERE/ThirdHandOverlay.app"
SKILL="$HERE/skill/workbuddy-third-hand"

# 1) 架构检查
ARCH="$(uname -m)"
if [ "$ARCH" != "arm64" ]; then
  echo "❌ 这个包里的二进制是 arm64（Apple Silicon），当前机器是 ${ARCH}。"
  echo "   Intel Mac 请从仓库自行编译：git clone 后 bash scripts/build.sh"
  echo
  if [ -t 0 ]; then read -r -p "按回车退出..." _ || true; fi
  exit 1
fi

# 2) 去掉隔离标记（未签名二进制必须做，否则会被 Gatekeeper 拦）
echo "· 移除隔离标记…"
xattr -dr com.apple.quarantine "$HERE" 2>/dev/null || true

# 3) 在替换用户目录中的文件前校验包内容
VERSION="$("$HERE/bin/wbcu" version)"
if [ -z "$VERSION" ] ||
   [ "$(awk '/^version:/ { print $2; exit }' "$SKILL/SKILL.md")" != "$VERSION" ] ||
   [ "$(plutil -extract CFBundleShortVersionString raw "$OVERLAY/Contents/Info.plist")" != "$VERSION" ] ||
   [ "$("$OVERLAY/Contents/MacOS/wbcu" version)" != "$VERSION" ]; then
  echo "❌ 完整包的引擎、技能与覆盖层版本不一致。" >&2
  exit 1
fi
for harness in discover textutil workflow; do
  [ -f "$HERE/harnesses/$harness.py" ] || { echo "缺少 $harness 工具" >&2; exit 1; }
done

echo "=== Third Hand $VERSION 安装 ==="
mkdir -p "$BIN_DST" "$SHARE/docs" "$SKILLS"
install -m 0755 "$HERE/bin/wbcu" "$BIN_DST/wbcu"
install -m 0755 "$HERE/mcp/wbcu-mcp" "$BIN_DST/wbcu-mcp"
install -m 0644 "$HERE/mcp/wbcu-mcp.mjs" "$SHARE/wbcu-mcp.mjs"
for harness in discover textutil workflow; do
  install -m 0755 "$HERE/harnesses/$harness.py" "$BIN_DST/wbcu-$harness"
done
install -m 0644 "$HERE/docs/office-harness.md" "$HERE/docs/workflow-memory.md" "$SHARE/docs/"
echo "· 已安装 wbcu 与 wbcu-{discover,textutil,workflow} → $BIN_DST"

# 4) 覆盖层（虚拟光标的宿主，LSUIElement，不参与应用切换）
rm -rf "$SHARE/ThirdHandOverlay.app"
cp -R "$OVERLAY" "$SHARE/"

# 5) 技能
rm -rf "$SKILLS/workbuddy-third-hand"
cp -R "$SKILL" "$SKILLS/"

if [ -n "${DESTDIR:-}" ]; then exit 0; fi
echo
echo "=== 自检 ==="
"$BIN_DST/wbcu" doctor || true

echo
echo "=== 还需要你手动做两件事 ==="
echo "1) 系统设置 → 隐私与安全性 → 辅助功能：勾上你用来运行命令的终端 App"
echo "   （或运行：~/.local/bin/wbcu perm --prompt）"
echo "2) 给要操作的应用授权："
echo "   ~/.local/bin/wbcu guard --app com.apple.calculator --allow"
echo
echo "验证一次后台点击："
echo "   ~/.local/bin/wbcu launch --app com.apple.calculator --json"
echo "   ~/.local/bin/wbcu session click --app com.apple.calculator --identifier One --expect 1 --expect-el role:AXStaticText --json"
echo
if [ -t 0 ]; then read -r -p "按回车关闭..." _ || true; fi
