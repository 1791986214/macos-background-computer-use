# Third Hand 技能启动与版本对齐

WorkBuddy 每次首次调用技能时按技能开头运行 enter.sh 或 enter.cmd。macOS 的标准 MCP 启动器也会在加载适配器前自动检查。这个检查发生在技能执行首条命令时；WorkBuddy 宿主先读取 SKILL.md。直接在终端运行原生点击不触发额外联网。

默认取 GitHub main 中共享技能的版本，访问顺序为 gh-proxy.org 镜像、GitHub 官方原始文件。可用 WBCU_UPDATE_MIRROR 指定另一个支持「前缀/https://原地址」的 HTTPS 镜像。curl 使用系统现有的网络代理。元数据请求每条最多 3 秒。成功 6 小时内用缓存，失败 5 分钟后再试；本地安装的版本组合变化会提前失效。入口带 --force 会立即重查。

若本机引擎、技能和配套组件已一致或本地版本领先，则直接使用本地。上游较新或同版组件错位时，先查独立的仓库 CDN（jsDelivr）或 GitHub 原始文件中的发布索引。没有索引时，再用 GitHub 官方同版本正式 Release API 的 digest。通用下载镜像不能自己放行二进制；文件名、版本、平台、SHA-256 和包内版本都必须匹配。

完整包也先走镜像再走 GitHub。校验失败时换路重取，两路都失败时继续本地；网络故障、包滞后和安装失败均可从入口 JSON 看到。安装失败时回滚，程序中断时下一次入口会检查事务记录。不会降级本地较新的组件。自动替换支持标准用户级安装目录，Mac arm64 和 Windows x64/arm64 还须有对应真实产物。

## 发布包关联

正式 tag vX.Y.Z 可直接使用官方 Release 提供的 SHA-256。要支持仅可访问镜像和仓库 CDN 的用户，或明确选用项目的预发布包，在相应版本的工作树生成索引：

```sh
mkdir -p updates/releases
node scripts/make-update-index.cjs vX.Y.Z > updates/releases/X.Y.Z.json
```

把有效索引随发布维护提交到 main。发布者明确列入索引的同版本 RC 也可被采用。Mac 资产名为 third-hand-vX.Y.Z-full.zip，Windows 为 wbcu-windows-win-x64-X.Y.Z.zip 或对应 win-arm64 包。未发布或没有可信校验值时，入口返回 no_verified_release 并保留本地。

诊断时可加 --force --check-only，只查版本不安装。需要通过一次调用完成预检和原生命令时，可用 Node 执行技能内 scripts/preflight.cjs -- <引擎参数>；原生命令的 stdout 和退出码保持原样。检查状态存于用户自己的更新缓存，不写入项目源码。
