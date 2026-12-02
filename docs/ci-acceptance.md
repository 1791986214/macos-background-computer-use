# macOS 测试与验收

`./tests/run-all.sh` 默认执行 `unit`。在 Mac 构建候选引擎后运行，另需 Node.js 18+ 和 Python 3.9+。该组运行原生纯逻辑与代码检查、隔离安装目录的版本漂移测试、Node MCP 模拟引擎和 Python 工作流模拟引擎。

测试汇总的退出码为 0（所选组均通过）、1（至少一组失败）、77（无失败，但有组跳过或部分未验证）、2（参数错误）。测试会保留各组原始输出。通过的原生自检或模拟测试只覆盖对应的测试范围。

## 实机测试入口

| 参数 | 条件和范围 |
| --- | --- |
| `bound` | 使用预先打开的 `com.tencent.wbcu.lab` 测试夹具。保证它在后台，候选引擎已有辅助功能权限和应用授权，保持键鼠静止。该测试重置计数、写入合成文本并测试工作流重放和计时。 |
| `ghost` | 使用候选引擎和同版本 Overlay。默认使用预先打开的 TestTarget，可通过 `WBCU_GHOST_TEST_APP` 指定专用测试应用。屏幕录制用于像素检查，辅助功能用于会话生命周期检查。会测试关闭、暂停及重启隔离守护进程。 |
| `fixture` | 会重建 TestTarget 和 Cover，并反复启动、关闭、激活或遮挡夹具。需要专用桌面、辅助功能及夹具应用授权，部分用例也需要屏幕录制和 Automation。保持键鼠静止，避免同时跑其他夹具或使用正在运行的虚拟光标。 |
| `desktop` | 会操作 Calculator、切换真实应用前台并启停追踪。需要专用桌面、现成的 WorkBuddy、辅助功能和屏幕录制、相关应用授权及 Automation 权限。 |
| `all` | 依次运行 `unit`、`bound`、`ghost`、`fixture` 和 `desktop`。先构建并打开 TestTarget，切至另一应用，保持桌面空闲。 |
| `interactive` | 实际键鼠输入与夹具后台操作并发。参加者只在专用测试窗口活动。脚本可能切换到 Finder，且会记录输入事件时间线。 |
| `app-matrix` | 旧版真实应用诊断。会重启 Calculator、向选中的 TextEdit 文稿写字，并读取 Finder 树。只能在专用、无用户文稿的环境使用。旧格式经验库里的坐标是部分用例的前置条件，完整矩阵还有未覆盖项。 |

推荐先执行 `./tests/integration/build-fixture.sh` 并从 `tests/integration/build/TestTarget.app` 启动合成夹具，再按需要运行 `bound` 和 `ghost`。这两组可独立执行。`bound` 和 `app-matrix` 的内部命令使用仓库的 `bin/wbcu`，请在该路径构建候选引擎。历史脚本和夹具会访问固定的 `/tmp/wbcu-lab`，各实机组按顺序运行。

## 历史脚本的副作用

| 脚本 | 显著副作用与限定条件 |
| --- | --- |
| `integration/build-fixture.sh` | 删除并重建测试目录下的两个 App bundle，重新编译和签名。先结束正在使用这些构建的测试实例。 |
| `integration/background-demo.sh` | 对 TestTarget 坐标点击三次并显示光标，依赖新鲜的临时窗口坐标。使用 `fixture` 入口可加上计数、鼠标位移和目标激活证据检查。 |
| `regression/cursor-window-bounds.sh` | 重启夹具，显示、移动、隐藏虚拟光标并验证窗口尺寸。使用专用桌面，避免与其他光标任务并行。 |
| `regression/background-targeted-click.sh` | 重启夹具、打开 Cover、强制定向点击并最小化和恢复夹具。空闲桌面运行。 |
| `regression/window-switch-isolation.sh` | 重启夹具、反复人为激活目标 App，与测试点击并发。使用专用桌面和 Automation 授权。 |
| `regression/occlusion-behavior.sh` | 启动 Cover 覆盖测试窗口，显示或隐藏光标、点击计数器并关闭 Cover。保持桌面空闲。 |
| `regression/occlusion-layers.sh` | 重启夹具、调整多个可见浮层与第二测试窗口、点击并可能强制终止 Cover。独占这些夹具，保证基线窗口可见。 |
| `integration/session.sh` | 启动 Calculator、写应用授权、操作计算状态、捕获到 `/tmp/wbcu-sess-cap.png`，并可能隐藏当前光标。使用专用账号和干净 Calculator。 |
| `regression/no-reactivation.sh` | 退出及重启 Calculator、激活 WorkBuddy，再切换 Safari 或 Finder。启停追踪与光标进程。先清空现有测试任务，保留独占桌面。 |
| `regression/verify.sh` | 对正在运行的 Calculator 操作 AX 和键盘、写 `/tmp/wbcu-verify.png` 并启动短时持续捕获。需要测试计算器和相应捕获权限。 |
| `concurrency/user-concurrent.sh` | 重启夹具、记录键鼠事件与前台变化元数据，并可能打开 Finder；在 `/tmp/wbcu-lab` 生成日志和报告。仅在参加者知情、专用测试窗口无需输入私密数据时运行。 |
| `regression/app-matrix.sh` | 重启 Calculator，可能修改 TextEdit 已打开的文稿，读取 Finder 可访问性树，并写入临时报表。需专用账号、合成文稿和空闲桌面。 |
| `regression/no-focus-steal.sh` | 单独使用的历史演示。激活 WorkBuddy，向 Calculator 发操作，添加应用授权，并显示测试光标。需专用桌面。 |
| `integration/agent-cursor-experiment.sh` | 单独使用的历史演示。移动 Calculator 窗口、激活 WorkBuddy、启动捕获及光标，依赖旧的本地辅助程序。运行前检查环境，选用专用桌面。 |
| `integration/matrix-v042.sh` | 单独使用的历史演示。退出并重启两个夹具，强制切换或遮挡窗口，将投递结果写入固定临时路径。使用专用桌面。 |
| `integration/no-disturb-demo.sh` | 单独使用的历史演示。改写指定应用里的计算状态，采样鼠标和前台；`--strict` 在鼠标持续移动时会转为普通模式。仅使用干净计算器。 |
