# Mac 工作流记忆

工作流记忆是一项显式调用。它把一个具体版本的 macOS 应用中多次可验证的 AXPress 保存为模板，运行时由调用者提供控件标识和期望状态。使用 Python 3 标准库和支持工作流校验的原生 `wbcu`。开发环境优先使用仓库的 `bin/wbcu`，随后查找 `~/.local/bin/wbcu` 和 PATH。

## 学习与重放

针对具备授权的既有会话，用 `wbcu session state --id "$SID" --json` 确认 `session.bundleId`、`session.appVersion` 和 `session.appBuild`。学习会执行指定步骤，因此先把窗口置于第一个步骤的预期起始状态。以下示例使用仓库的测试夹具 TestTarget.app，初始计数为 0。

```sh
python3 harnesses/workflow.py learn counts --session "$SID" \
  --app com.tencent.wbcu.lab --version 1.0 --build 1 \
  --step button,display,zero,one --step button,display,one,two <<'JSON'
{"button":"btnCount","display":"id:countLabel","zero":"count = 0","one":"count = 1","two":"count = 2"}
JSON
```

每条 `--step` 按顺序接受四个槽名，分别对应动作控件的 AXIdentifier、状态元素选择器、动作前期望值和动作后期望值。状态选择器优先使用 `id:AXIdentifier`。也可使用原生工作流分支支持的 `role:AXStaticText` 等角色选择器。工作流名和槽名须为小写 ASCII 字母开头，后续只允许小写字母、数字或下划线，总长最多 32 个字符。标准输入是 JSON 对象，需提供模板引用的所有槽值。

把窗口恢复到初始状态，再向同一应用版本和构建的有效会话重放。若夹具已重启，先为新窗口取得会话 ID。

```sh
python3 harnesses/workflow.py replay counts --session "$SID" <<'JSON'
{"button":"btnCount","display":"id:countLabel","zero":"count = 0","one":"count = 1","two":"count = 2"}
JSON
```

一次调用内，所有步骤都绑定到同一个会话实例、进程和窗口。原生引擎在投递前核验绑定、版本及当前状态，在投递后核验同一个状态元素是否达到期望值。成功的记录包含各步骤最近一次完整运行的引擎计时，单位为毫秒。重放在所有步骤验证完成后才更新计时和成功次数。

若运行中断，JSON 输出的 `verified_steps` 和 `attempted_step` 会给出已确认的前缀长度和最后尝试的步骤。尝试过但未验证的动作仍可能已改变窗口内容。引擎中止后没有自动重试或回滚，重新执行前先核对窗口的实际状态。重放从第一步开始，并依赖每步的前置状态，适用于起点可以验证且已恢复的操作。

## 本地存储

模板保存在 `~/.wbcu/workflows/<name>.json`。可通过绝对路径环境变量 `WBCU_WORKFLOW_DIR` 指定测试目录，其父目录需要存在。同一个存储目录中的工作流串行执行。新模板只在完整验证后发布，已有模板通过原子替换更新。

模板只保存应用标识、版本和构建、步骤的固定操作及验收方法、槽名、成功次数和计时。槽名和工作流名请用通用名称，其中会包含在本地文件名称或内容中。槽值经标准输入进入 Python，再传给本次原生 CLI 子进程。它们会短暂出现在本地子进程参数中，能读取这些参数的进程可以看到。样例使用合成数据。
