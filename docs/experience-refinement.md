# 用匿名经验记录安排回归

先准备脱离本机托管状态目录的 schema v2 副本，再显式指定文件。Mac 副本保留数值结构及统计字段，将 `apps` 的键改为 `app-1`、`app-2` 等本次报告专用别名。Windows 每个输入文件是一份 v2 应用构建记录，保留 schema 要求的哈希字段。只提供匿名且去除额外字段的副本。脚本不进行导出，也不访问旧库、默认状态路径、目录或链接文件。

```sh
python3 -I -B scripts/refine-experience.py --mac /path/to/mac-anonymous.json --windows /path/to/windows-anonymous.json
```

报告用输入、应用和条目的序号定位线索。它检查路径与角色链是否匹配、计数与耗时是否合法，并列出 Mac 有记录的复用失败。耗时默认在达到 1,000 ms 时列入复核，可用 `--high-ms` 调整。Mac 仅用最近样本，Windows 每个元素仅存最近一次验证耗时，且不持久化失败次数。空白报告表示输入没有足够的异常信号，不能用来判断功能覆盖或建立延迟基线。

| 发现 | 验证入口 |
| --- | --- |
| Mac 结构异常或复用失败 | 先跑 `tests/run-all.sh unit`。如果需要验证窗口绑定、状态读回或候选经验复用，在专用桌面准备后台 TestTarget 后跑 `tests/run-all.sh bound`。 |
| Windows 结构异常 | 先跑 `dotnet test src-windows/Wbcu.Tests/Wbcu.Tests.csproj -c Release`。需要检查真实 UIA 选择或投递时，在专用 Windows 桌面运行打包的 `testapps\wbcu-guitests.exe`，参见 [Windows 安装与测试](windows-installation.md)。 |
| 高耗时样本 | 使用相应平台的夹具路径复现，在相同应用构建和桌面条件下重新测量。单次高耗时只决定优先核对哪条记录。 |

报告只写到标准输出。它不会运行验证命令、启动应用或修改经验库。退出码 0 表示报告已生成，即使存在待核对项。退出码 2 表示参数错误，或至少一个显式输入不可读取或不允许读取。脚本独立于产品启动与常规使用。

用 `python3 -I -B tests/unit/refine-experience.py` 验证合成样本、匿名输出和输入限制。桌面验证的前置条件与副作用见 [Mac 测试与验收](ci-acceptance.md)。
