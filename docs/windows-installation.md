# Windows 安装与验证

## 0. 版本与来源

| 来源 | 版本 | 用途 |
| --- | --- | --- |
| 本地 Windows 候选 ZIP | 引擎、轻量客户端与技能均为 `0.6.8` | 从当前源码交付的候选包 |
| GitHub 预发布资产 | `v0.6.6-rc1`，内含引擎 `0.6.5` | 历史版本 |
| GitHub Release 上的 npm tarball | `workbuddy-third-hand@0.6.6`，内含引擎 `0.6.5` | 历史 npm 安装入口 |

候选不使用旧 Release 的 URL 或 SHA256。安装前从交付方取得候选 ZIP 和对应 SHA256。历史 Release 渠道的当前包 SHA256：`508f9f2d4ba6cd767cd1d93ecd499dd30be9222ffb649f2f0a6cc9f7722d7acd`。与 `npm/lib/platform.js` 一致。

### 历史 npm 入口（Node 18+）

```powershell
npm i -g https://github.com/1791986214/macos-background-computer-use/releases/download/v0.6.6-rc1/workbuddy-third-hand-0.6.6.tgz
wbcu doctor
```

npm 包本身只有 7 KB：postinstall 会按当前平台下载对应的原生引擎（Windows 是 `wbcu.exe`），
**校验 sha256 后**才解压，并顺手把 `SKILL.md` 装进 WorkBuddy 技能目录。
失败时不会静默：会打印期望路径、平台与三种处理办法。

离线/内网：

```powershell
$env:WBCU_LOCAL_ZIP = "D:\wbcu-windows-win-x64-0.6.6.zip"
npm i -g https://github.com/1791986214/macos-background-computer-use/releases/download/v0.6.6-rc1/workbuddy-third-hand-0.6.6.tgz
```

> 本包尚未发布到 npm registry（`npm i -g workbuddy-third-hand` 暂时不可用），
> 目前走 GitHub Release 的 tarball URL；registry 发布只需把同一个 tgz 推上去，无需改代码。

旧预发布资产的下载地址是 `https://github.com/1791986214/macos-background-computer-use/releases/download/v0.6.6-rc1/wbcu-windows-win-x64-0.6.6.zip`。允许执行脚本的环境可用源码中的 `install-windows.ps1` 验证并解包。它只准备历史文件，现有安装路径不会随下载而改变。

## 1. 环境要求

Windows 10 22H2 或 Windows 11，候选 ZIP 的架构应与主机匹配。普通用户即可安装。框架依赖版引擎需要 .NET 8 基础运行时，自包含版随包提供。使用 WPF 夹具或 GUI 验收套件时，框架依赖版另需 .NET 8 Desktop 运行时。

## 2. 从源码生成候选包

Windows 上使用 .NET SDK 8+。在允许执行脚本的 PowerShell 会话中运行：

```powershell
.\src-windows\build.ps1 -Runtime win-x64
# 自包含包可追加 -SelfContained
```

输出 `dist\win-x64`，包含 `wbcu.exe`、`wbcuf.exe`、完整技能与测试应用。在 macOS/Linux 可通过 `./scripts/pack-windows.sh win-x64` 生成同布局候选 ZIP；生成另一架构时使用 `win-arm64`。

## 3. 安装与回滚

### 允许执行脚本的 PowerShell

先核对候选 ZIP 的 SHA256，再解压到新目录并运行包内安装器。

```powershell
.\install.ps1 -Source 'D:\packages\wbcu-0.6.8'
# 可用 -SkillDir 指定 WorkBuddy 中确认过的技能目录，-AddToPath 可选。
```

默认引擎目录是 `%LOCALAPPDATA%\Programs\wbcu`。脚本探测已存在的 WorkBuddy 技能目录，安装 `SKILL.md`、`references/`、`examples/` 及包内其他技能文件。复制前后核对双程序与技能版本。自检失败时会尝试恢复已替换文件，并报告备份位置。`-SkipSmoke` 仅跳过自检，保留版本核对。`-NoSkill` 仅用于明确要求跳过 WorkBuddy 技能更新的安装。

备份位于安装目录同级的 `wbcu-install-backups`，包含原始文件和 `rollback.json`。此前存在的包内同名文件会被备份，未被安装包触及的用户文件继续保留。若手动回滚，先关闭项目进程并核对清单，把原备份复制到对应的 `Target`。对清单中 `Existing=false` 的文件，先确认未被后续任务修改，再按需移除。仅在此次安装修改了用户 PATH 且之后没有其他调整时，还原清单中的 `PreviousUserPath`。

### 交互式命令安装（含 Restricted 环境）

请将下面命令逐段在现有 PowerShell 窗口执行。将候选留在独立用户目录，并使用打印的完整路径，方便保留旧安装供回切。

```powershell
$zip = 'D:\packages\wbcu-windows-win-x64-0.6.8.zip'
$trustedSha = Read-Host 'Candidate SHA256 from the delivery'
if ($trustedSha -notmatch '^[a-fA-F0-9]{64}$' -or
    (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $trustedSha) {
    throw 'Candidate SHA256 mismatch.'
}

$tag = Get-Date -Format yyyyMMdd-HHmmss
$package = Join-Path $env:LOCALAPPDATA "Programs\wbcu-0.6.8-$tag"
if (Test-Path -LiteralPath $package) { throw 'Choose a new candidate directory.' }
Expand-Archive -LiteralPath $zip -DestinationPath $package

$exe = Join-Path $package 'wbcu.exe'
$fast = Join-Path $package 'wbcuf.exe'
$skill = Join-Path $package 'skill'
$version = & $exe version
if ($LASTEXITCODE -ne 0 -or $version -cne '0.6.8') { throw 'Invalid wbcu version.' }
$version = & $fast version
if ($LASTEXITCODE -ne 0 -or $version -cne '0.6.8') { throw 'Invalid wbcuf version.' }
foreach ($file in 'SKILL.md', 'references/api.md', 'examples/quickstart.md') {
    if (-not (Test-Path -LiteralPath (Join-Path $skill $file) -PathType Leaf)) {
        throw "Missing skill file: $file"
    }
}
if (-not (Select-String -LiteralPath (Join-Path $skill 'SKILL.md') -Pattern '^version: 0\.6\.8$' -Quiet)) {
    throw 'Skill version mismatch.'
}
$check = & $exe selftest --json
$testExit = $LASTEXITCODE
$receipt = $check | ConvertFrom-Json
if ($testExit -ne 0 -or $receipt.ok -ne $true -or $receipt.failed -ne 0 -or $receipt.version -cne '0.6.8') {
    throw 'Candidate selftest failed.'
}
```

按 WorkBuddy 实际配置确认技能路径后，把候选技能合并到一个临时副本。此前的技能目录保留完整备份。

```powershell
# Set this to the WorkBuddy skill directory actually used on this machine.
$target = Join-Path $env:USERPROFILE '.workbuddy\skills\workbuddy-third-hand'
$skillParent = Split-Path -Parent $target
$workBuddyRoot = Split-Path -Parent $skillParent
$backup = Join-Path $workBuddyRoot "third-hand-skill-backup-$tag"
$stage = Join-Path $workBuddyRoot "third-hand-skill-stage-$tag"
if ((Test-Path -LiteralPath $stage) -or (Test-Path -LiteralPath $backup)) { throw 'Choose a fresh install timestamp.' }
New-Item -ItemType Directory -Path $skillParent -Force -ErrorAction Stop | Out-Null
if (Test-Path -LiteralPath $target) {
    Copy-Item -LiteralPath $target -Destination $stage -Recurse -ErrorAction Stop
} else {
    New-Item -ItemType Directory -Path $stage -ErrorAction Stop | Out-Null
}
Get-ChildItem -LiteralPath $skill -Force | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $stage -Recurse -Force -ErrorAction Stop
}
if (Test-Path -LiteralPath $target) {
    Move-Item -LiteralPath $target -Destination $backup -ErrorAction Stop
}
try { Move-Item -LiteralPath $stage -Destination $target -ErrorAction Stop }
catch {
    if (Test-Path -LiteralPath $backup) { Move-Item -LiteralPath $backup -Destination $target -ErrorAction Stop }
    throw
}
$exe
$fast
$backup
```

需要回切时，关闭当前项目进程，改用原安装目录里的程序。如果有旧技能备份，先将本次技能目录移出 `skills`，再还原备份。将新旧目录保留为可核对的副本。

## 4. 安装后检查与经验库

以下将 `$exe` 和 `$fast` 设为刚安装的绝对路径。检查 WorkBuddy 调用的是同一目录下的程序。

```powershell
& $exe version
& $fast version
& $exe selftest --json
& $exe doctor --json
& $exe capabilities --json
& $exe experience list --json
```

Windows 控件经验通过普通 `click` 累积。推荐显式目标 AutomationId、状态 AutomationId 和期望值。应用构建、唯一性或前后读值不满足条件时，回执不会宣称命中。

```powershell
& $exe click --id $sid --automationid 101 --state automationid:106 --expect '结果: 按钮=1 画布=0' --match strict --json
& $exe experience list --json
& $exe workflow identity --id $sid --json
```

示例标识来自 Win32 测试夹具，操作前用 `inspect` 核对。工作流采用标准输入 JSON，实际的 `learn` 和 `replay` 示例见 [工作流说明](workflow-memory.md#windows-工作流)。

## 5. 真机 GUI 验收（必须做，且不能由 CI 代劳）

```powershell
# 建议先启动引擎的追踪器，好在报告里看到「谁抢了前台」
wbcu.exe trace start

cd dist\win-x64\testapps
.\wbcu-guitests.exe --wbcu ..\wbcu.exe --json gui-report.json
```

套件覆盖：

| 用例 | 断言 |
|---|---|
| `preflight` | 引擎自检通过 |
| `launch_testapp` | 后台启动 + attach 成功 |
| `click_uia` | UIA 语义点击后 **结果文本真的变了** |
| `click_background` | 目标不在前台时点击仍生效；前台不变；引擎自报与实测一致 |
| `click_occluded` | 用真实窗口盖住目标后点击仍生效（语义路径对遮挡免疫） |
| `click_wm_message` | 无 UIA 语义的自绘画布能通过窗口消息点中 |
| `type_background` | 文本写入并被读回验证 |
| `user_concurrency` | 用户持续移动真实鼠标期间，引擎点击仍然成功；无用户输入时鼠标零位移、前台不变 |
| `ghost_cursor` | 覆盖层起、动、点、停；**停止后 status 必须失败**（真的停了才算过） |
| `minimized_capture` | 最小化时如实报 `window_minimized`，不假装截到黑图 |
| `multi_monitor_dpi` | 单屏时 skip 并写明原因；多屏仅记录几何（自动化断言需人工确认落点） |

结论只有三种：`pass` / `fail` / `skip`。**skip 必须带原因**，不许吞掉。
只有全部 `pass` 且零 `skip`，脚本才写入 `%LOCALAPPDATA%\wbcu\gui-verified.json`，
`capabilities` 才会把对应能力从 `not_tested` 升级为 `supported`。

## 6. 卸载

关闭相关项目进程。删除或移出你确认的安装目录后，再按需要移除 WorkBuddy 中的对应技能。`%LOCALAPPDATA%\wbcu` 下的会话、经验及性能数据默认保留。

## 7. 历史真机回执（2026-11-17，Windows 10 19045）

第一次真机部署的结论与暴露的问题都在 [`receipt-v0.6.0-windows-real-machine.md`](receipt-v0.6.0-windows-real-machine.md)。
要点：

- 主链路成立：记事本 `inspect` 23 元素、`type` 中英文写入 `success`（`uia_setvalue`，0.95）、
  `capture` 992×624、`frontAppPreserved=true`、`physicalCursorPreserved=true`。
- **0.6.0 有个坑：不带 `--no-ghost` 会挂起**（守护进程继承 stdout）。0.6.1 已修，不再需要该参数。
- **GitHub Release 直连不通时的正确做法**：镜像取包 + `WBCU_LOCAL_ZIP` 注入，sha256 不被跳过。
  ```powershell
  $env:WBCU_LOCAL_ZIP = "D:\wbcu-windows-win-x64-0.6.6.zip"
  npm i -g https://github.com/1791986214/macos-background-computer-use/releases/download/v0.6.6-rc1/workbuddy-third-hand-0.6.6.tgz
  ```
- **运行时依赖分两层**：引擎只要 `Microsoft.NETCore.App` 8；`testapps\`（WPF 靶子 + 验收套件）
  还需要 `Microsoft.WindowsDesktop.App` 8。只想跑引擎可以不装 Desktop。

## 8. 常见问题

| 症状 | 原因 | 处理 |
|---|---|---|
| `uia_unavailable` | COM 初始化失败 / 会话非交互 | 换到交互式桌面；`wbcu.exe doctor` 看详情 |
| `element_not_found` | 选择器不匹配 / 界面还没刷新 | `wbcu.exe inspect --id <sid>` 看真实 automationId |
| `delivered=true` 但 `verified=false` | 目标框架忽略窗口消息 | 换语义选择器；或用 `--state` 给一个可读的状态元素 |
| `window_minimized` | 最小化窗口无合成表面 | 先还原窗口 |
| `permission_denied` | 目标是管理员进程（UIPI） | **不提权**；请用户以同权限运行或改用手动操作 |
| 截图全黑 | DRM 保护内容 | 不支持，如实报 `capture_failed` |
| 安装后技能版本不匹配 | 只装了引擎没装技能 | 按本文件核对候选两项程序和所在技能目录，重新安装同版本 |

## 9. 版本与发布

- 引擎版本：`wbcu.exe version`；技能版本：`SKILL.md` 的 `version:` 字段；两者必须一致。
- v0.6.0 是**跨平台首个开发版本**：macOS 侧保持 v0.5.x 的成熟行为（仅新增 `contract` 命令），
  Windows 侧为新实现。
- 正式 tag 只在本文件第 5 节的真机验收跑通、且报告归档之后才打。
