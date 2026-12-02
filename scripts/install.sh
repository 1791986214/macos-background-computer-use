#!/bin/bash
# install.sh — 把引擎装到用户目录，并（可选）注册 MCP 与技能
#
#   ./scripts/install.sh              # 装引擎、工具、MCP 启动器和技能
#   ./scripts/install.sh --no-skill   # 装引擎与工具，不动技能
#   ./scripts/install.sh --mcp        # 顺带写入 ~/.workbuddy/mcp.json（会先备份）
#
# 为什么技能改成默认装：v0.5.0 出过事故 —— 默认不装技能，结果二进制升到 0.5.0、
# SKILL.md 还是 0.4.2，技能里教着不存在的命令。安装完会自动跑 wbcu doctor 核对。
set -euo pipefail

REPO="$(cd "$(dirname "$0")/.." && pwd)"
INSTALL_HOME="${DESTDIR:-}$HOME"
BIN_DST="$INSTALL_HOME/.local/bin"
SHARE="$INSTALL_HOME/.local/share/wbcu"
OVERLAY="$REPO/build/ThirdHandOverlay.app"
WITH_SKILL=1
WITH_MCP=0
for a in "$@"; do
  case "$a" in
    --skill) WITH_SKILL=1 ;;
    --no-skill) WITH_SKILL=0 ;;
    --mcp)   WITH_MCP=1 ;;
    -h|--help) sed -n '2,8p' "$0"; exit 0 ;;
  esac
done

[ -x "$REPO/bin/wbcu" ] || { echo "先构建：./scripts/build.sh" >&2; exit 1; }

VERSION="$("$REPO/bin/wbcu" version)"
# Signing the App again changes the embedded binary, but preserves its Mach-O UUID.
ENGINE_UUID="$(dwarfdump --uuid "$REPO/bin/wbcu" | awk '{print $2, $3}')"
OVERLAY_UUID="$(dwarfdump --uuid "$OVERLAY/Contents/MacOS/wbcu" | awk '{print $2, $3}')"
if [ "$WITH_SKILL" = "1" ] &&
   [ "$(awk '/^version:/ { print $2; exit }' "$REPO/skills/workbuddy-third-hand/SKILL.md")" != "$VERSION" ]; then
  echo "引擎与技能版本不一致，请重新构建。" >&2
  exit 1
fi
if [ "$ENGINE_UUID" != "$OVERLAY_UUID" ] || [ -z "$ENGINE_UUID" ] ||
   [ "$(plutil -extract CFBundleShortVersionString raw "$OVERLAY/Contents/Info.plist")" != "$VERSION" ]; then
  echo "引擎与覆盖层不一致，请重新构建。" >&2
  exit 1
fi
for harness in discover textutil workflow; do
  [ -f "$REPO/harnesses/$harness.py" ] || { echo "缺少 $harness 工具" >&2; exit 1; }
done

mkdir -p "$BIN_DST" "$SHARE/docs"
install -m 0755 "$REPO/bin/wbcu" "$BIN_DST/wbcu"
for harness in discover textutil workflow; do
  install -m 0755 "$REPO/harnesses/$harness.py" "$BIN_DST/wbcu-$harness"
done
install -m 0644 "$REPO/docs/office-harness.md" "$REPO/docs/workflow-memory.md" "$SHARE/docs/"
install -m 0644 "$REPO/mcp/wbcu-mcp.mjs" "$SHARE/wbcu-mcp.mjs"

# 覆盖层 helper bundle（LSUIElement）：虚拟光标 daemon 必须以此身份运行，
# 否则它启动时会把自己变成前台应用，把用户正在用的 App 顶掉。
rm -rf "$SHARE/ThirdHandOverlay.app"
cp -R "$OVERLAY" "$SHARE/"
echo "   已安装覆盖层：$SHARE/ThirdHandOverlay.app（LSUIElement）"

# MCP 启动器：动态解析 node，不硬编码版本号路径，WorkBuddy 升级 node 不会断链
cat > "$BIN_DST/wbcu-mcp" <<'LAUNCHER'
#!/bin/bash
DIR="$HOME/.local/share/wbcu"
NODE="${WB_NODE:-}"
if [ -z "$NODE" ] || [ ! -x "$NODE" ]; then NODE="$(command -v node 2>/dev/null || true)"; fi
if [ -z "$NODE" ]; then
  NODE="$(ls -d "$HOME"/.workbuddy/binaries/node/versions/*/bin/node 2>/dev/null | head -1)"
fi
if [ -z "$NODE" ]; then
  echo "找不到 node（可设 WB_NODE 指向 node 可执行文件）" >&2
  exit 1
fi
exec "$NODE" "$DIR/wbcu-mcp.mjs" "$@"
LAUNCHER
chmod 0755 "$BIN_DST/wbcu-mcp"

echo "✅ 已安装："
echo "   $BIN_DST/wbcu"
echo "   $BIN_DST/wbcu-mcp"
echo "   $BIN_DST/wbcu-{discover,textutil,workflow}"
echo "   $SHARE/wbcu-mcp.mjs"

if [ "$WITH_SKILL" = "1" ]; then
  mkdir -p "$INSTALL_HOME/.workbuddy/skills"
  # 迁移：清掉旧名字的技能目录，避免同一个引擎被两个技能描述、触发时打架
  for legacy in macos-background-computer-use; do
    if [ -d "$INSTALL_HOME/.workbuddy/skills/$legacy" ]; then
      rm -rf "$INSTALL_HOME/.workbuddy/skills/$legacy"
      echo "   已移除旧技能：${legacy}（已改名 workbuddy-third-hand）"
    fi
  done
  rm -rf "$INSTALL_HOME/.workbuddy/skills/workbuddy-third-hand"
  cp -R "$REPO/skills/workbuddy-third-hand" "$INSTALL_HOME/.workbuddy/skills/"
  echo "✅ 技能已装：$INSTALL_HOME/.workbuddy/skills/workbuddy-third-hand"
fi

if [ "$WITH_MCP" = "1" ]; then
  CFG="$INSTALL_HOME/.workbuddy/mcp.json"
  [ -f "$CFG" ] && cp "$CFG" "$CFG.bak.$(date +%Y%m%d%H%M%S)" && echo "   已备份原配置"
  python3 - "$CFG" "$HOME/.local/bin/wbcu-mcp" "$HOME/.local/bin/wbcu" <<'PY'
import json, pathlib, sys
cfg_path, mcp, binp = sys.argv[1], sys.argv[2], sys.argv[3]
p = pathlib.Path(cfg_path)
cfg = json.loads(p.read_text()) if p.exists() else {"mcpServers": {}}
cfg.setdefault("mcpServers", {})
cfg["mcpServers"]["wbcu"] = {"command": mcp, "args": [], "env": {"WBCU_BIN": binp}}
p.parent.mkdir(parents=True, exist_ok=True)
p.write_text(json.dumps(cfg, indent=2, ensure_ascii=False) + "\n")
print("   已写入 mcpServers.wbcu")
PY
  echo "⚠️  MCP 不会自动生效：需在 WorkBuddy 连接器管理页右上角「自定义连接器」点「信任」"
fi

echo
echo "下一步："
echo "  wbcu perm --prompt                              # 授权（按提示去系统设置勾选）"
echo "  wbcu guard --app com.apple.calculator --allow    # 授权一个应用"
echo "  wbcu selftest                                    # 自检"
case ":$PATH:" in
  *":$BIN_DST:"*) ;;
  *) echo
     echo "⚠️  $BIN_DST 不在 PATH 里，请加入（要放在 /usr/bin 之前）："
     echo "    export PATH=\"\$HOME/.local/bin:\$PATH\"" ;;
esac

# ---- 安装后自检：引擎 / 技能 / 命令引用 / 会话堆积 ----
if [ -z "${DESTDIR:-}" ]; then
  echo
  echo "—— 安装自检 ——"
  # doctor 失败不阻断安装（安装本身已经完成），但必须把问题打出来
  if ! "$BIN_DST/wbcu" doctor; then
    echo "⚠️  自检发现不一致：按上面提示处理后重跑 doctor" >&2
  fi
fi
