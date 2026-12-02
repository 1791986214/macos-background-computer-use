# macOS 应用经验记忆

`session click --identifier` 可以重用此前验证过的控件路径。引擎先按应用版本和会话窗口查找，再使用本次调用提供的标识符核对当前 AX 元素。路径、祖先角色、子节点数量、控件角色及可按状态都相符时，动作使用当前元素和坐标。任一条件不满足时，引擎重新遍历 AX 树。

## 学习条件

```sh
wbcu session click --id "$SID" --identifier Seven \
  --expect 7 --expect-el role:AXStaticText --json
wbcu experience list --app com.apple.calculator --json
```

引擎只有在明确的值期望通过直接状态读取验证，并且**同一会话窗口中的同一状态源由未满足变为满足**时，才写入经验。一般 UI 指纹变化、AXPress 返回成功、操作前已经满足期望、期望值出现在其他元素、验证不确定，都不会新增经验。`--no-experience` 跳过读写。`--no-verify` 跳过学习。`--text`、`--element` 和坐标点击使用常规定位。

`candidate` 表示至少有一次验证成功，`verified` 表示至少三次，`stable` 表示至少六次成功且没有验证失败。已重用的路径遇到明确值不匹配时记失败。失败达到三次且多于成功次数时删除该路径。版本变化后旧路径不会被重用，下次成功学习时写入新版本的经验。

## 保存的数据

当前经验文件是 `~/.wbcu/experience/v2.json`，存放在本机私有目录。记录包含应用 bundle identifier、版本、窗口内的相对 AX 索引、固定角色及结构数据、验证次数和耗时。文件没有 AX 标识符、选择器文案、窗口标题、输入或显示值、截图、坐标及完整操作步骤。用于 `--element` 的快照缓存与经验库独立，新快照只存索引和路径。点击性能日志只存应用、动作种类、验证及耗时等元数据。

| 命令 | 用途 |
|---|---|
| `wbcu experience list [--app BUNDLE_ID]` | 查看当前版本库中的应用或路径 |
| `wbcu experience stats [--app BUNDLE_ID]` | 查看验证次数分布及耗时 |
| `wbcu experience clear --app BUNDLE_ID` | 清理当前库中的指定应用 |
| `wbcu experience clear --all` | 清理当前库 |
| `wbcu experience clear --legacy` | 删除以前的 `experience.json` 和对应的 `.v*.bak` 文件 |

旧文件可能包含控件或用户界面文本。新代码保留原文件，既不读取内容，也不自动迁移或复制。若检测到旧文件，`experience list` 会提醒，可使用上表中的专用命令清理。`bench --cold` 为本次基准单独使用空经验库。

## 范围

当前 macOS 实现重用单次点击的定位经验。工作流录制、参数化和重放尚未实现。
