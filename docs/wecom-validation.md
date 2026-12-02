# 企业微信专项验收表（只读核验）

核验范围：只核对本机企业微信应用元信息、公开的企业微信会话内容存档开发文档，以及 Third Hand Windows 实现和测试夹具。未启动企业微信、未读取窗口标题/UIA 树/截图/消息、未访问企业后台、未使用账号凭证，也未调用任何会话存档 SDK 或接口。以下“待测”表示源码/fixture 不能证明在真实企业微信客户端或指定企业租户环境中通过。

## 本机企业微信安装信息

| 项目 | 结果 | 边界 |
|---|---|---|
| 应用 bundle | `/Applications/企业微信.app`，`CFBundleIdentifier=com.tencent.WeWorkMac` | 仅读取 Info.plist 元数据 |
| 版本 | `CFBundleShortVersionString=5.0.13`，`CFBundleVersion=95049` | 仅读取 Info.plist 元数据 |
| 进程名 | 未确认 | 系统拒绝 `ps` 进程枚举（Operation not permitted）；没有尝试其他方式，也未读取窗口标题 |
| 企业微信实际运行/登录状态 | 未确认 | 本次只确认应用包存在，未检查账户或客户端运行状态 |

## 官方会话内容存档文档核对

企业微信官方开发文档入口：

- [使用前帮助（官方文档 ID 91773）](https://developer.work.weixin.qq.com/document/path/91773)
- [获取会话内容（官方文档 ID 91774）](https://developer.work.weixin.qq.com/document/path/91774)
- [获取会话存档开启成员列表（官方文档 ID 91614）](https://developer.work.weixin.qq.com/document/path/91614)
- [获取会话同意情况（官方文档 ID 91782）](https://developer.work.weixin.qq.com/document/path/91782)

官方域名页面在本次检索环境中无法直接打开；文档标题和内容通过第三方 API 文档索引定位，并以其中指向的官方文档 URL 为准。不能据此确认当前租户的授权状态、试用期/可用额度、实际存档成员名单或客户同意状态。

| 项目 | 可确认的公开流程/字段 | 企业微信租户专项尚缺证据 |
|---|---|---|
| 启用和范围 | 管理员在管理后台申请/开启会话内容存档，设置存档成员范围、可信 IP 和消息加密公钥；成员登录后会收到存档告知。SDK/服务端流程包括初始化、分页拉取密文记录、解密、媒体文件分片拉取及释放资源。 | 是否已购买/试用、审批是否完成、Secret/IP/公钥配置均未核实。没有触碰凭证。 |
| 参与人/会话覆盖 | 有“获取会话存档开启成员列表”和“获取会话同意情况”接口；官方文档索引说明外部联系人不同意存档时，相关客户会话内容不可获取。应以企业后台当前配置、成员列表及客户同意状态逐会话判定。 | 未查试用授权范围，也未查当前成员或客户同意情况。公开 API 能力不等于该租户已授权或某段会话可取。 |
| 拉取记录 | `GetChatData(sdk, seq, limit, proxy, passwd, timeout, chatDatas)` 用游标分页拉取；公开 SDK 资料说明首次通常从 `seq=0` 开始，并沿用上次返回的最大 `seq` 继续。 | 未实际调用 SDK/API；未拉取任何消息。拉取窗口、数据保留政策与可回溯边界应回到官方当前文档核验。 |
| 密文/解密 | 拉取响应包含 `chatdata`，每项可包含 `seq`、`msgid`、`publickey_ver`、`encrypt_random_key`、`encrypt_chat_msg`。依消息 `publickey_ver` 选私钥，对随机密钥做 Base64 解码和 RSA 解密，再将得到的密钥与密文交给 SDK `DecryptData` 得到消息 JSON。 | 不读取、不保存、不打印实际密文、密钥或明文。上述字段依据官方文档对应的镜像索引确认，实施前必须以官方 SDK 头文件/当前官方文档复核。 |
| 明文消息字段 | 解密后按 `msgtype` 有类型化负载；常见公共字段示例包括 `msgid`、`action`、`from`、`tolist`、`roomid`、`msgtime`、`msgtype`。媒体消息可带 `sdkfileid`，再交 SDK 获取媒体分片。 | 字段随消息类型变化；不能假设纯文本 `content` 覆盖全部内容，也不代表取得了所有参与人的同意。未解析实际消息。 |
| 试用/价格/授权额度 | 本次官方文档可见部分未能确认试用期、试用人数、授权成员额度或购买条件。 | 全部待企业管理员/官方合同与管理后台核验。未采用服务商广告/第三方套餐页面替代官方规则。 |

## Windows 源码与测试证据

| 范围 / 源码位置 | 实际实现或现有断言 | 证据强度与边界 |
|---|---|---|
| Raw/Control/Content：`src-windows/Wbcu.Windows/Uia/UiaResolver.cs:83-124, 158-162` | `Walk()` 使用 `uia.RawViewWalker` 遍历节点，最多受 `maxDepth` / `maxNodes` 限制；指纹拼接节点 `ControlType`、`Name`、`Value`、矩形和 enabled 状态。 | 当前 walker 是 Raw View；源码未提供可选的 Control View 或 Content View 遍历及三种视图的对照测试。不能声称 Raw/Control/Content 均已适配。 |
| MSAA / LegacyIAccessible：`src-windows/Wbcu.Windows/Uia/UiaThread.cs:149-158`; `UiaResolver.cs:215-245` | 定义了 `LegacyIAccessiblePattern = 10018` 常量；`ProbePatterns()` 检查 Invoke/Value/Toggle/SelectionItem/ExpandCollapse/Scroll/Text/Window/RangeValue，不含 LegacyIAccessible。 | 有常量不等于读取或调用了 MSAA；没有找到 LegacyIAccessible 取得状态/动作的实现或专门断言。MSAA 兼容性待测。 |
| UIA 线程：`src-windows/Wbcu.Windows/Uia/UiaThread.cs:7-18, 39-79` | 单独建立名为 `wbcu-uia` 的后台 MTA 线程；创建 `CUIAutomation8`，通过队列在该线程执行委托，不把 COM 元素跨线程返回。 | 这是源码行为；项目单测未证明真实企业微信 UIA provider 在该线程可稳定返回/操作。目标 provider 卡住、超时、窗口关闭等仍需真机测。 |
| Worker 串行：`src-windows/Wbcu.Windows/Worker/WorkerDaemon.cs:118-123, 147-148` | worker 通过 `EngineGate` 串行执行 WGC/UIA dispatch；注释说明连接处理可并发、引擎操作串行。 | 未见本次检查范围内针对 WGC 与 UIA 同时争用的企业微信实机集成测试。 |
| WGC 新帧：`src-windows/Wbcu.Windows/Capture/LiveCapture.cs:80-120, 175-221, 230-290` | 创建 `GraphicsCaptureItem` 与 `CreateFreeThreaded` 帧池；回调进行 readback 后增加 frame count。Snapshot 检查帧龄，返回 `graphics_capture_live`、target HWND/PID、frameId、frameTimestamp、frameAgeMs、generation、stale 标志和 warning。 | WGC 标记可辅助判断采集路径/帧新鲜度；不能证明图像语义对应某条 UIA 元素或消息。LiveCapture 固定写 `Dpi=96`（287 行），因此不能用此结果宣称 WGC 输出携带目标窗口真实 DPI。 |
| 捕获降级标记：`src-windows/Wbcu.Windows/Capture/WindowCapture.cs:75-102, 124-152` | capture 结果补 HWND/PID；PrintWindow 成功会标 `IsStale=true` 并警告可能是缓存帧；WGC/live 失败时尝试一次性 WGC，再 PrintWindow。 | 若验收要求真实新帧，必须要求 `method=graphics_capture_live` 或经确认的一次性 WGC，且检查 `isStale=false`/帧龄。单看 PNG 存在或命令成功不足。 |
| Worker 帧元数据：`src-windows/Wbcu.Windows/Worker/WorkerDaemon.cs:184-211` | capture JSON 返回 method、target HWND/PID、frame id/timestamp/age、capture generation、contentSize、dpi、isStale。 | 元数据可以核对采集身份，但未经进程内交叉验证不能证明实际窗口语义内容，也不证明企业微信的当前会话/参与人。 |
| DPI：`src-windows/Wbcu.Windows/Discovery/WindowEnumerator.cs:128-149`; `src-windows/Wbcu.Tests/TextAndSelectorTests.cs:136-164`; `RenderTests.cs:210-224` | 窗口发现读取 `GetDpiForWindow` 并将值写入 `WindowInfo`；几何单测检查 96/144/192 DPI 缩放和 DIP/physical 互逆；序列化单测使用 144 DPI 测试数据往返。 | 单测是纯计算/合成记录，未覆盖 Windows 混合 DPI、多显示器、移动窗口后的真实 HWND 坐标。能力矩阵明确标注 multi-monitor DPI 实机未验收（`docs/windows-capability-matrix.md:29`）。 |
| 滚动：`src-windows/Wbcu.Windows/Uia/UiaResolver.cs:215-245, 329-336`; `src-windows/Wbcu.TestApp.Win32/Program.cs:194` | 若目标元素提供 `ScrollPattern`，执行大幅纵向 decrement；测试应用注明有滚动列表以覆盖 `ScrollPattern`。 | 注释/存在 fixture 不等于已测滚动前后内容语义；本次未发现与企业微信消息列表绑定的滚动回归断言。 |
| 动态截图夹具：`tests/fixtures/win/capture_fixture.py:1-48` | 每 300ms 更新画面文字、背景色、标题计数 `#N`，形成可识别动态画面。 | 是合成 Tk 窗口，明确写出标题也用于 UIA 对照；不是企业微信，标题访问本次也没有执行。 |
| 帧身份脚本：`tests/fixtures/win/frame_identity_test.py:1-10, 34-48, 58-110` | 脚本试图检查目标 HWND/PID、frameId 单调、frameAge≤600ms、标题计数推进；每次间隔 600ms。 | 是 Windows 手工脚本，不是自动化测试项目断言；失败只打印 ✓/✗，没有根据各判定设置失败退出码。测试脚本会枚举并读取合成夹具窗口标题；本次未运行它。 |
| Windows 控件 fixture：`src-windows/Wbcu.TestApp.Win32/Program.cs:13-20, 135-201, 218` | 设计有 UIA 可访问的 Static/BUTTON/输入框/复选框/下拉框/滚动列表，另有无 UIA 语义的自绘画布。 | 夹具源码声明测试意图；这不能证明企业微信等 Electron/自绘控件能提供相同 UIA/MSAA 行为。未在本机 Windows 跑测。 |

## 本次要求的验收表（均为待执行项）

所有内容使用明确合成的匿名文本，例如 `SYNTHETIC-A-001` 与 `SYNTHETIC-B-002`，禁止使用真实聊天、真实参与人姓名、群名、客户信息、截图或可复原的生产内容。建议先在隔离测试企业的测试帐号、告知并授权的成员范围中配置专门合成消息；若不存在授权测试租户，本表保持未测。

| 验收项 | 测试做法 | 通过标准 | 当前状态 |
|---|---|---|---|
| 授权范围与同意 | 管理员确认官方存档授权、开启成员名单及客户同意情况；记录仅用脱敏帐号别名/范围编号。 | 取数对象属于明确授权范围；无同意的客户会话不取数/不显示。 | 未测；未查管理后台/凭证 |
| Raw / Control / Content | 对隔离测试窗口分别枚举 UIA Raw、Control、Content view，比较指定合成控件是否出现、节点/层级/文本是否一致。 | 明确记录每视图的节点计数和预期合成控件结果；不存在的视图明确标为 unsupported。 | 未测；实现仅用 RawViewWalker |
| MSAA / LegacyIAccessible | 在合成原生控件与目标应用控件分别尝试 UIA LegacyIAccessiblePattern/MSAA 属性和动作，单独记录 HRESULT/可见结果。 | 仅将能重复读回并验证的属性/动作判为通过；缺少 pattern 记 unsupported。 | 未测；目前仅见常量，未见 pattern probe/assertion |
| DPI | 100%、150%、200% 与双显示器组合；捕获目标窗口，核对 HWND 矩形、GetDpiForWindow、返回 metadata、截图尺寸及滚动/点击命中。 | 所有坐标映射可逆且命中合成目标；移动窗口跨 DPI 屏后 metadata 更新正确。 | 部分纯计算单测；混合 DPI 实机未测，WGC live 输出 dpi 当前固定 96 |
| WGC 标记与新帧 | 动态合成窗口连续采集，检查 method、targetHwnd/PID、frameId、frameAge、generation、isStale；遮挡窗口后再测。 | WGC 路径标记正确；目标身份匹配；连续帧号推进、帧龄在约定阈值内；降级帧明确 stale，不冒充新帧。 | 有手工 fixture/script 意图；本次未运行，脚本无失败退出码保证 |
| 滚动前后合成内容 | 在长列表中放置多条仅合成消息 `SYNTHETIC-A-001…`、`SYNTHETIC-B-002…`，先截图和读 UIA，再用滚动操作，重新截图/读 UIA；比较前后可见条目和滚动位置。 | 滚动后可见合成条目集合按预期变化；动作返回成功且 UIA/截图/控件状态至少两种独立证据一致。 | 未测；现有 fixture 仅标注有 ScrollPattern，不包含此组前后断言 |
| 跨通道内容对应性 | 对隔离测试企业的合成消息，比对 UIA 可见内容与授权 SDK 解密后的合成消息字段；媒体另测 sdkfileid 分片完整性。 | 只比较合成 ID/类型/时间与明确授权测试记录；不保留真实内容。 | 未测；没有调用企业微信 SDK/API，也没有企业微信客户端集成 fixture |

## 结论边界

- 已证明的是源码中存在 WGC 帧身份字段、UIA 专线程、Raw View 遍历和合成窗口测试材料；这不是企业微信兼容性验收结果。
- 没有证据支持“企业微信当前租户已开通存档”“试用可覆盖某些人”“当前窗口消息已在存档范围”或“Raw/Control/Content、MSAA 均支持”等说法。
- 只有在获得企业管理员确认的测试租户授权及参与人同意后，才能执行验收表中的真实客户端集成项；本报告未进行任何消息拉取或凭证读取。

