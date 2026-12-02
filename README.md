<div align="center">

# Third Hand

**WorkBuddy can think. Third Hand helps it act.**

WorkBuddy 的第三只手 —— 持续感知、精准操作、后台执行、经验学习。

<sub>macOS v0.6.8 · Windows v0.6.8　│　Native desktop automation for agents</sub>

</div>

---

## 它是什么

Third Hand 是 WorkBuddy 的桌面执行引擎。WorkBuddy 负责思考与决策，Third Hand 负责**看见界面、点准控件、验证结果**——并且尽量不打断你手上的工作。

有应用接口时，WorkBuddy 可直接调用接口；操作原生窗口时，Third Hand 优先使用 macOS Accessibility 或 Windows UI Automation。需要移动真实鼠标的前台兼容模式须显式授权。

调用方可指定预期状态并读回验证。结果有四种。

| 结果 | 含义 | 能否说「做完了」 |
|---|---|---|
| `success` | 确认产生了预期结果 | 可以 |
| `already_satisfied` | 操作前就已满足期望 | 只能说「已经是这个状态」 |
| `failure` | 实际与期望不符 | 必须如实说失败 |
| `inconclusive` | 证据不足 | 不能，需要补一个期望值 |

判断后台操作时，还要核对前台、鼠标和目标焦点。Windows 标准按钮的首次后台点击仍有一项严格保焦测试失败。[实机验收](docs/windows-0.6.8-acceptance.md)

---

## 实际操作演示

<div align="center">
<img src="docs/images/demo.gif" alt="Third Hand 在计算器中后台完成 7 + 8 = 15" width="460">
</div>

> 紫色光标是 Third Hand 的独立虚拟鼠标，与系统鼠标无任何关系。
> 这次录制为让画面可见临时把目标窗口置前，因此**不用于证明「不抢前台」**。
> 「不移动鼠标 / 不切换前台 / 不激活目标」由自动化测试逐项断言，见 [兼容性验证](docs/capability-matrix.md)。

---

## 核心能力

**语义优先 · Semantic-first**
按 AutomationId、控件类型或 AXIdentifier 定位。应用提供语义动作时，可对绑定窗口调用 UIA Pattern 或 AXPress。

**后台执行 · Background execution**
在绑定窗口操作并记录前台和鼠标变化。实测中，部分自绘界面需要前台模式。例如 Windows 企微的付款模板通过前台点击打开。

**结果验证 · Verified results**
操作后读回状态并做四分类裁决。`delivered`（事件是否进入目标）与 `verified`（界面是否真的变了）分开上报。

**经验复用 · Experience reuse**
v2 在本机保存经读回验证的控件结构、相对路径、次数和耗时。运行时用当前应用版本、窗口和本次提供的标识验证匹配。工作流可以保存参数槽，运行时再提供业务值。[经验格式](docs/experience-memory.md) · [工作流](docs/workflow-memory.md)

---

<h2 align="center">Windows Architecture</h2>
<p align="center">
<img src="docs/assets/windows-architecture.svg"
alt="Third Hand Windows Architecture"
width="900">
</p>
<p align="center">
<sub>Persistent perception. Precise interaction.
Continuous learning.</sub>
</p>

模块实现与当前验收范围如下。

- **已实现** —— UI Automation、WGC、Session、Experience、Verifier、Persistent Worker、Lightweight Client（`wbcuf`）。
  - UI Automation 已在 Windows 10 19045 真机验证：记事本后台写入 `success`（`uia_setvalue`，0.95），读回一致，`frontAppPreserved` 与 `physicalCursorPreserved` 均为 `true`。
  - WGC 的真机检查同时核对目标窗口、帧号、时间与合成画布颜色。历史报告仅比较两帧差异的项目保留为历史观察。[Windows 实测范围](docs/windows-0.6.8-acceptance.md)
  - 常驻 Worker 经 Named Pipe（`CurrentUserOnly`）复用 WGC 会话与帧池；轻量客户端 `wbcuf` 用结构化命令访问 Worker。守护进程不可达时会返回失败状态，调用方可根据任务选择后续路径。
  - 每张截图都带帧身份（`targetHwnd` / `frameId` / `frameAgeMs` / `isStale` 等），PrintWindow 兜底会强制标记 `isStale`。
- **实验性** —— Ghost Cursor。渲染与窗口属性已核对，DWM 合成观感待验收。
- **备选方案（暂不可行）** —— NativeAOT / C++ 客户端：当前环境缺 MSVC 与 clang，无法产出二进制；且余下 ~300 ms 几乎全是 .NET runtime 初始化，换原生运行时才有意义。
- **规划中** —— 经验库扩展、更多应用兼容。已实现同一应用的显式重绑定。

细节见 [Windows 架构](docs/windows-architecture.md) 与 [Windows 能力矩阵](docs/windows-capability-matrix.md)。

---

<h2 align="center">macOS Architecture</h2>
<p align="center">
<img src="docs/assets/macos-architecture.svg"
alt="Third Hand macOS Architecture"
width="900">
</p>
<p align="center">
<sub>Accessibility · ScreenCaptureKit · Targeted input.
Same semantics as Windows.</sub>
</p>

macOS 侧不拆分轻量客户端与常驻进程：引擎随命令启动，覆盖层是独立的 `LSUIElement` 进程。语义通道是 Accessibility（`AXUIElement`），捕获用 ScreenCaptureKit，定向输入用 `CGEvent postToPid`（带窗口上下文，实际消费情况需读回验证）。

两个平台共享动作与验证结果的契约。元素定位和本地经验文件按平台实现。[跨平台契约](contract/README.md)

---

## 安装与使用

| 安装来源 | 版本与适用范围 |
|---|---|
| 本项目的升级分支 | Mac 与 Windows 源码和本地完整包均为 `0.6.8`，已在两台实机安装。技能包含调用前更新检查。[Mac 验收](docs/mac-0.6.8-acceptance.md) · [Windows 验收](docs/windows-0.6.8-acceptance.md) |
| 已发布的历史包 | 下方 npm 示例使用 `v0.6.6-rc1` 发布的 `workbuddy-third-hand@0.6.6`。这一历史包要先换装带启动入口的技能，才能获得自动检查。 |

### WorkBuddy 什么时候检查更新？

每次新任务载入此版 Third Hand，首条工具调用会核对本地引擎、技能，以及 Mac 覆盖层或 Windows 轻量客户端。默认先通过镜像读取 GitHub `main` 的技能版本，镜像超时或返回无效内容才直连 GitHub。两路都失败时，原任务继续使用本地引擎。

上游有更高版本或本机组件版本错位时，入口查找对应平台的完整发布包，核对可信 SHA-256 和包内版本后再替换。本地版本领先、或上游只有源码尚未有可验证的包时，保持本地版本。成功检查缓存 6 小时，失败缓存 5 分钟；一次任务内后续点击可直接执行。

主动重查可在 Mac 上运行：

```sh
bash "$HOME/.workbuddy/skills/workbuddy-third-hand/scripts/enter.sh" --force
```

Windows PowerShell：

```powershell
& "$env:USERPROFILE/.workbuddy/skills/workbuddy-third-hand/scripts/enter.cmd" --force
```

默认镜像为 `gh-proxy.org`。可用 `WBCU_UPDATE_MIRROR` 指定兼容的 HTTPS 镜像；元数据和程序包分开校验。Mac 的标准 MCP 启动器也在新连接加载前检查。自定义技能目录使用实际安装路径。[更新、镜像与发布索引说明](updates/README.md)

**npm（Windows / macOS，需 Node 18+）**

```bash
npm i -g https://github.com/1791986214/macos-background-computer-use/releases/download/v0.6.6-rc1/workbuddy-third-hand-0.6.6.tgz
wbcu doctor
```

**Windows 本地候选包**

先校验 ZIP 的 SHA-256，再安装用户级引擎和技能。受限 PowerShell 环境可直接解包并运行已校验的程序。[Windows 安装与验证](docs/windows-installation.md)

**macOS 源码安装**

```bash
git clone --branch fix/third-hand-upgrade https://github.com/1791986214/macos-background-computer-use.git
cd macos-background-computer-use && ./scripts/build.sh && ./scripts/install.sh --skill
```

**Windows 最小工作流**

```powershell
# 已打开计算器；先绑定，再用本次返回的会话 ID 检查窗口，最后释放自己的会话。
$sessionId = (wbcu.exe attach --app calc --new --no-ghost --json | ConvertFrom-Json).data.session.id
if ($sessionId) {
    wbcu.exe inspect --id $sessionId --max 200 --json
    wbcu.exe session end --id $sessionId --json
}
```

操作验收以预期状态读回为准；要求后台执行时也要核对真实鼠标和前台。Mac 使用 `wbcu session start --app <bundle-id>` 建立会话。[命令行参考](skills/workbuddy-third-hand/references/api.md) · [跨平台技能](skills/workbuddy-third-hand/SKILL.md)

---

## 性能表现

0.6.8 实机数据，每项 100 次，单位毫秒。各行的计时起止和任务不同。

| 操作 | 环境 | P50 | P95 |
|---|---|---:|---:|
| 合成控件点击与语义读回（含 CLI 启动） | macOS arm64 | 366.37 | 518.24 |
| 完整引擎调用、捕获并写 PNG | Windows 10 x64 | 202.39 | 252.31 |
| 轻量客户端调用、捕获并写 PNG | 同一 Windows 机器 | 147.02 | 163.61 |
| 复用现有 IPC 连接读取捕获元数据 | 同一 Windows 机器 | 0.10 | 0.61 |

更多计时口径、P99 与失败项见两端的实测记录。[Mac](docs/mac-0.6.8-acceptance.md) · [Windows](docs/windows-0.6.8-acceptance.md)

---

## 兼容性

| 维度 | 支持 | 明确不支持 |
|---|---|---|
| 系统 | macOS 14+（Apple Silicon）、Windows 10 22H2 / 11 x64 | Windows 7/8、无交互桌面的 Server 会话 |
| 目标应用 | 原生 Win32、WPF/WinUI、AppKit/Cocoa | 受 DRM 保护内容、最小化窗口截图 |
| 权限边界 | 普通用户即可 | 提权绕过 UIPI / UAC（不做） |
| 网页内容 | 交给 WorkBuddy Browser Use | 不做 Chromium 自动化 |

- macOS 能力矩阵：[docs/capability-matrix.md](docs/capability-matrix.md)
- Windows 能力矩阵：[docs/windows-capability-matrix.md](docs/windows-capability-matrix.md)
- 真机回执与处置：[docs/receipt-v0.6.0-windows-real-machine.md](docs/receipt-v0.6.0-windows-real-machine.md)

已知限制（如实记录，不美化）：Electron 默认关闭无障碍树时只能退化为窗口消息；自绘界面无 Pattern 时成功率不保证；目标以管理员身份运行时消息会被 UIPI 静默丢弃。

---

## Roadmap

| 方向 | 状态 | 说明 |
|---|---|---|
| Windows GUI 验收套件跑绿 | 进行中 | 实机 12 项通过、1 项严格焦点检查失败、2 项缺少环境 |
| 原生运行时客户端（NativeAOT / C++） | 备选 | 当前用户级安装使用 .NET 轻量客户端 |
| 经验库扩展 | 规划中 | 跨版本迁移、失败样本回收、按应用版本淘汰 |
| 目标窗口自动重绑定 | 规划中 | 目标重启或换窗口后自动接续会话，而不是报 `session_stale` |
| npm registry 正式发布 | 待授权 | 包已构建并校验，待 npm 账号授权后推送 |

---

<div align="center">
<sub>

Third Hand is a tool sharpener, not a gatekeeper. 不加审批、不加阻塞、不做前台守卫。

[架构](docs/architecture.md) · [安装](docs/installation.md) · [Windows 安装](docs/windows-installation.md) · [跨平台契约](contract/README.md) · [排错](docs/troubleshooting.md)

</sub>
</div>
