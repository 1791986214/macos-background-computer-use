# macOS 办公文件 Harness

Mac 完整包和仓库安装脚本将下面三个工具安装在 `~/.local/bin`，使用 Python 3.9+ 标准库。办公文件处理调用 macOS 自带的 `/usr/bin/textutil`，只处理指定的本地文件，无需桌面会话。

```sh
"$HOME/.local/bin/wbcu-discover"
"$HOME/.local/bin/wbcu-textutil" extract './来稿.rtf'
"$HOME/.local/bin/wbcu-textutil" extract './来稿.docx' --json
"$HOME/.local/bin/wbcu-textutil" txt-to-rtf './稿件.txt' './稿件.rtf' --json
"$HOME/.local/bin/wbcu-workflow" --help
```

从仓库直接使用时，可分别运行 `python3 harnesses/discover.py`、`python3 harnesses/textutil.py` 和 `python3 harnesses/workflow.py`。工作流使用同目录的已安装引擎，操作前需要有效的 Mac 会话。详见随包提供的 `~/.local/share/wbcu/docs/workflow-memory.md`。

- `extract` 支持 `.txt`、`.rtf`、`.doc`、`.docx`、`.odt`、`.html`、`.wordml`。正文以 UTF-8 输出到 stdout。JSON 模式下正文位于 `text` 字段。
- `txt-to-rtf` 接受 UTF-8 编码（可带 BOM）的 `.txt` 和一个新建 `.rtf` 路径。先检查暂存的 RTF 文件，再用 `textutil` 回读并比较正文。比较时将 CRLF 和 CR 换行规范为 LF。校验通过后以原子的硬链接操作发布结果，要求输出目录的文件系统支持硬链接，已存在的输出路径（含符号链接）会保留并返回错误。JSON 成功返回 `output` 和 `verification: "textutil_round_trip"`。
- JSON 响应包含 `action`、`ok` 和实际发起的 `tool_calls`。运行失败返回 `ok: false`、`error` 和非零退出码。参数用法错误按命令帮助返回；可用子命令的 `--help` 查看参数。
- 可执行文件发现仅报告 `path` 和检测层级 `detection`。检测范围为系统路径 `system`、`PATH` 内的 `path`、LibreOffice 应用内的 `app_bundle`、WorkBuddy 安装目录下的 `workbuddy_installation`。找不到时为 `not_found`。发现脚本不启动程序，`agent-browser` 的路径也不提供 Browser Use MCP 注册证据。

## 复现实测

```sh
python3 tests/harness/benchmark_textutil.py --repetitions 100
```

2026-12-02，macOS 26.7.3（25G342）、arm64。合成样本含中英文字和 emoji，在临时目录逐项处理。测试同时覆盖空正文、BOM 和不同换行、含空格及前导短横线的路径、损坏 RTF、同名输出和并发发布。计时包含 Python 入口、原生转换、回读和发布。百分位取排序后相应分位的向上取整排名。

| 转换次数 | P50 | P95 | P99 | MAX | 失败率 | Harness 调用 | `textutil` 调用 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 100 | 51.05 ms | 56.34 ms | 73.44 ms | 81.67 ms | 0% | 100 | 200 |

本机检测到系统 `textutil` 和 WorkBuddy 的 `agent-browser`，未检测到 `soffice`。GUI 对照为 **BLOCKED**，本次运行环境的 `wbcu capabilities --json` 报告辅助功能和屏幕录制的 TCC 权限均不可用，因此无 GUI 延迟数据。
