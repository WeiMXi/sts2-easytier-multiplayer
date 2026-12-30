# Changelog

## 0.2.66 (dev)
- 房主可在四海联机高级设置中开启默认关闭的「实验性：抢遗物手动猜拳」。宝箱房有两名及以上玩家选择同一件遗物时，由争夺者暗选石头 / 剪刀 / 布（支持快捷键 1 / 2 / 3，每轮 10 秒倒计时，断线宽限自动补拳，防连续平局死循环裁决，兼容观战围观与房主代操），决出胜者后再按原版手势演出颁发遗物。
- 内置 Twemoji COLR 彩色矢量 Emoji 字体（`twemoji-colr.ttf`，Apache-2.0 / CC-BY 4.0）与系统兜底回退，在不影响原版中英文字体的前提下，为猜拳面板、队内聊天、Steam 昵称和队伍 Ping 等所有 Mod 界面提供跨平台全彩 Emoji 支持。

## 0.2.65
- 可自定义战斗中「结束回合」下方 Ping 按钮的气泡台词，留空恢复角色原台词。F7 和聊天栏的四条短语独立设置。
- 观战及等待重连期间仍可聊天，无法发送回合 Ping。

## 0.2.64
- 远端光标或目标节点暂时缺失时跳过本帧意图更新。地图绘制遇到失效的续画事件时保留同包有效笔画。
- F9 网络报告汇总心跳、线路中断、直连协商和重试。为关键诊断事件预留日志队列空间。
- 已协商的直连重试计入部分探测耗时。持续拥塞时按队友独立降频，有备用线路时对频繁中断的中继延长退避。
- 高级网络设置新增默认关闭的实验性直连。双方启用后尝试多出口预测、TCP 直连和本机协议偏好学习。

## 0.2.63
- 在常规设置顶部附近加入整行金边入口，前三次看到入口时播放金色扫光。多人菜单同步突出显示四海联机设置。
- F7 可选择短语标记指针位置，聊天栏 Ping 可发纯文字提示。支持自定义四条短语、隐藏标记和聊天回看。
- 原地快速 SL 在准备阶段接管输入，等动作和保存结束后再确认。载入新场景期间暂停玩家意图更新，减少旧光标引用失效引起的异常。
- 减少 Steam 备用链路的重复查询和空轮询，分段记录慢帧，发送耗时较长时将剩余成员轮转到下一帧。
- 直连重试等待上限保持 60 秒，保留开头 1.5 秒的辅助探测频率，随后减少重复发包。房间共享辅助探测预算，网络变化后恢复重试。
- 保留普通文本日志，后台格式化日志批次并压缩 GZip 循环分页归档，降低重复线路日志频率。新增代操出牌提交和目标缺失诊断。

## 0.2.62
- F9 列表、拓扑图和节点设置在字体就绪后填入中文，减少首次打开和切换页签时的停顿。
- 优化界面监控，按控件进出场景更新列表，错开网络维护和界面刷新，合并相邻的 F9 重绘。
- 将直连地址发现移至后台，减少代管扫描和日志归档的临时分配。长帧日志新增监控耗时、最慢阶段及垃圾回收计数。
- 观战载入期间继续处理网络消息。快照失效后中止接入，避免用旧画面确认新地图。修复等待观战时聊天被归队过滤器拦截的问题。
- 修复代操提交失败后队友仍被接管的问题，避免事件翻页后访问旧选项。为参战成员保留网络结算与拓扑名额。
- 恐惧模式支持只读观战。房主开启观战后，观战者可先连接，等全队回到尚未投票的选路地图再进入。
- 增加标准与恐惧模式的观战接入测试，记录握手、等待地图、发送快照和激活阶段。

## 0.2.61
- 修复房主代打防御牌被取消、代结束回合后队友无法自动确认进入敌方回合的问题，清理接管提示条重复解绑事件。
- 原地 SL 允许客机等待动作与存档收尾，按种子、席位顺序和角色核对存档，细分失败原因。
- 开启观战后为非参战成员预留握手时间，显示大厅拒绝原因，等待地图安全点再接入。
- 缓存当前连接中提前到达的房主代打及借款设置，断线后清除。联机各端请统一更新到 0.2.61。

## 0.2.60
- **PC ↔ 移动端 / 无 Steam 跨端直装联机**：支持社区移动端移植环境与无 Steam 运行时直装同一份 `sts2_lan_connect`，无需第三方 FRP/内网穿透即可通过四海房间码（多路中继 + P2P）或局域网 IP 与 PC 最多 16 人跨端混排联机；拦截原版无 Steam 下自动触发的 `FastMpJoin`（`127.0.0.1:33771`）与未扩容原生建房/读档入口并给出明确指引；PC 与无 Steam 队友混排时自动跳过无效的 Steam 备用探测并在 F9 明确展示「对端无 Steam」；补齐房间码软键盘输入（`NMegaLineEdit`）、窄屏加入侧栏默认展开与纵向滚动、剪贴板受限手动复制回退，以及 F9 网络浮窗与队内聊天面板的触屏拖拽支持。
- **聊天与网络面板体验优化**：队内聊天输入框支持方向键上/下浏览历史发送记录；非房主成员同样可查看全员相对房主的延迟；拓扑图中的各个节点卡片支持单独拖拽并实时重绘连线；F9 流量统计扩展为汇总全部链路（中继 + 直连 P2P + Steam 备用）。
- **托管直连 P2P 增强（P0 + P1）**：支持认证对端地址动态学习与 1-RTT 反向探测、多出口 CGNAT/IPv6 漫游、本地全局 IPv6 发现回退、房主/客机并行 `Gather()`、扩展 STUN 池与 NAT 分类，以及基于 NAT 类型的多 Socket 生日悖论与梳状端口探测。
- **跨链路自适应小窗口 GF(256) 系统 FEC（`SBT5`）**：利用智能加速冗余发包槽位发送 GF(256) 校验包（$K=2\dots4, M=2$），跨全部链路（含 Steam 备用）汇总解码恢复丢包，不影响智能优化挡位与发包预算。
- **实验性：房主代操与代结束回合（默认关闭）**：房主可在高级设置中开启，支持为队友代点/撤销结束回合、代出牌、代用/弃药水、跟随房主选路、投票下一幕、宝箱选/跳过遗物、处理挂起的选牌/选药水同步选择、篝火选项及个人/共享事件选项，并向被接管队友展示顶部接管横幅与一键夺回控制权按钮。
- **5–16 人篝火与商店角色占位重构**：篝火（`NRestSiteRoom`）与商店（`NMerchantRoom`）改为纯原版局部容器坐标排布（`BgContainer` / `%CharacterContainer`），消除 `_Ready()`/`Resized` 坐标塌缩与角色大小不一问题；5–8 人篝火完整保留原版木头坐姿并自动向两侧延展全幕木头，9–16 人采用统一等比缩放与交错排布、按 `Y` 升序修正遮挡层级，并为篝火角色查找增加空保护；商店保持全员落地、前排亮色、左侧不裁切与清晰排间景深。
- **测试扩充**：新增 `LanProxyTests`、`LanProxyWireTests`、P0/P1 直连与 GF(256) FEC 测试、`LanExpandedLobbyTests` 5–16 人篝火与商店布局测试，以及跨端无 Steam 入口守卫、窄屏侧栏布局与混排 Steam 备用状态回归测试。

## 0.2.59
- **修复退出游戏时 Steam 无法检测退出的问题**：`SteamBackupSession` 断开队友时补齐 `CloseSessionWithUser`，并在 `Entry.Init()` 中通过静态 Harmony 前置补丁挂钩 `SteamInitializer.Uninitialize()`，在 `SteamAPI.Shutdown()` 关闭 IPC 管道前先关闭全部 SteamNetworkingMessages 会话与传输层，彻底消除退出时的 Valve IPC 断言及挂起的 minidump 上传进程。
- **消除 F9 网络面板周期性主线程卡顿**：将 `EasyTierHudReader.ReadAsync` 改为后台线程池执行（`Task.Run`），并将 `EasyTierNetworkHud` 收到 `GameQuality` 更新时的同步重绘合并为 `RequestPaint()`，避免与 4 秒快照刷新重叠触发主线程卡顿。
- **修复原地快速 SL 后队友鼠标同步刷屏空引用**：`InPlaceNativeReload.RestoreScene` 重建前主动调用 `NRemoteMouseCursorContainer.Deinitialize()` 与 `NReactionContainer.DeinitializeNetworking()`，并新增 `NRemoteMouseCursorContainer.OnInputStateChanged` 前置空指针防护。
- **测试扩充**：新增 `EasyTierHudTests` 后台线程快照测试与 `LanQuickReloadTests` 中的光标/表情清理反射校验及 `SteamBackupSession` 关机守卫测试。

## 0.2.58
- **修复启动报错 (`DuplicateModelException`)**：移除 `Entry.Init()` 阶段在 `ModelDb.Init()` 之前对 `LanTaxCurseCard` 的提前注入，改为交由游戏本体 `ModelDb.Init()` 自动发现注册，并为运行时兜底注入与卡面路径增加 `ModelDb` 初始化守卫。
- **修复借钱与 `[税务]` 诅咒细节**：在 `LanConnectRuntimeMonitor` 定时扫描中补齐 `[税务]` 牌本地化订阅（主菜单/战绩历史等非联机场景同样生效）；修复 `LanChatPanel` 借钱页签因共用 `_lastProfileVersion` 导致的待处理按钮每帧重建闪烁；房主侧新增出借人金币预占与跨局代际校验，防止并发审批超发或跨局提交；补充线协议 `TaxTotal` 上限校验与客户端战斗中同意拦截。
- **测试扩充**：在 `LanLoanWireTests` 中补充启动顺序回归测试、兜底注入测试与 `TaxTotal` 边界测试，在 `LanLoanTests` 中补充出借人金币预占并发测试。

## 0.2.57
- **实验性：队友之间借钱（仅非战斗时，默认关闭）**：房主可在「多人 → 四海联机设置 → 高级选项」开启；开启后局内聊天面板新增「借钱」页签，支持选择队友、填写金额发起借款请求、一键同意/拒绝，并由房主二次校验非战斗状态与金币余额后广播全队串行同步转账（观战者自动屏蔽）。
- **实验性：可选 `[税务]` 诅咒牌（默认关闭）**：房主可随借钱开关一并启用；每次借款向借款人主牌组塞入一张新的不可打出且带有「永恒」词条（专属悬停提示：`没人可以逃税。`）的 `[税务]` 诅咒牌，总税额为借款的 5% 并向 10 上取整（只多不少），回合结束仍在手牌中时按实际失金量每次扣 10 金币，税款收齐后自动从手牌与主牌组永久删除，进度支持存档与快速 SL 持久化。
- **直连与探测优化**：纳入托管直连 P2P / UPnP 端口预测、拓扑备用链路标签与 EasyTier 握手探测优化。
- **测试扩充**：新增 `LanLoanTests` 纯逻辑测试与基于 `sts2.dll` 的 `LanLoanWireTests` 协议与卡牌集成测试。

## 0.2.56
- **网络结算勋章视觉升级**：采用赛博朋克霓虹描边 ×《杀戮尖塔 2》双层斜角石板风格重制结算勋章与悬停卡片（金色标题、完整描述、实测遥测数据条与悬停缩放发光效果）。
- **Steam 备用线路全状态展示**：F9 顶部状态栏实时显示 Steam 备用状态（待命 / 探测中 / 就绪计数 / 未登录 / 单线未启用），队友详情卡新增独立 Steam 备用状态行，精简卡片新增 `+ Steam` 标识。
- **战斗中聊天人物气泡**：战斗内收发队内聊天时，同步在对应角色头顶弹出原生语音气泡（自动转义 BBCode、按码点截断不撕裂 emoji、同人连续发言自动替换旧气泡）。
- **全员平铺透明背景卡片**：F9 精简玩家卡片改为自适应多列全员平铺，半透明背景样式且交互 100% 穿透底层游戏，不再使用滚动条隐藏队友，并限制在右上角安全带避免遮挡操作区。
- **游戏内封面更新**：将多人界面内置封面替换为新版「SpireLink · 四海联机」美术图并重新打包 PCK。
- **实验性原生 3D 只读观战（阶段 1，默认关闭）**：房主可在高级网络设置中开启「允许观战」；观战者可随时输入房间码提前加入网络与队内聊天室并自动等待，待房主进入选路地图安全点后自动切入只读 3D 画面并支持切换视角，完全不占玩家席位、不影响存档/锁步/重连/快速 SL。

## 0.2.55
- 修复 Mega Crit 工坊 Rule 2 拒审触发点：将 `EasyTierPlayerNameBridge.Install()` 的反射查找拆分为显式字面量 `GetPlayerName` / `GetPlayerNameRaw`，并清理全仓其余 4 处动态反射与 `AccessTools.TypeByName` 调用，确保所有反射与 Harmony 补丁注册均编译为静态字面量（`ldstr`）。
- 在 `PackageChecks` 中新增源码级与编译后 IL 字节码级的 `ReflectionPolicy` 策略校验，防止动态反射或 `TypeByName` 回归。
- 为所有 Harmony `Install()` 入口补齐幂等保护，避免重复打补丁。
- 修复传输与并发层问题：`LoopbackTransport` 的 `hostSockets` 改为并发字典；`ManagedDirectRendezvous` 超时与重复 `Dispose` 延迟释放保护；`Peer.Run` 补齐 `InvalidDataException` 重连捕获及跨线程原子读写；`BondTransport.Retire` 同步清理旧 `steamBackup` 条目，并扩展 `BondTransport`/`ManagedDirectLane` 瞬态 UDP 错误过滤；`ManagedStun` IPv6 解析补齐 `UriFormatException`/`NetworkInformationException` 捕获；`EasyTierConnectProgress` 补齐取消与释放竞态保护。
- 修复对局生命周期与 UI/配置问题：原地 Quick SL 中途失败时主动断开残留 `NetService` 防止 `EasyTierSession` 卡死；`LanConnectConfig` 读取失败时禁止回写覆盖本机持久化 `ClientNetId`；对 `LanChatMessage`/`LanPlayerProfileMessage` 入口加长度上限且按 Unicode 码点截断不撕裂代理对；补齐 `EasyTierNetworkHud.Layout`、`EasyTierHealth`、`EasyTierSteamInvites` 及 `RunManager.Instance` 判空与生命周期保护。
- 新增 `ReflectionPolicy`、`EasyTierPlayerNameBridgeTests`、`LanPlayerProfileGameWireTests` 及 `TransportAuditChecks` 回归测试；已在私有工坊条目完成 Mega Crit 审核通过验证。

## 0.2.52
- 统一 Steam 和 GitHub 的运行文件，移除房间码保险箱。已有加密文件保留在原处，不再自动读取。
- 联机体检可将脱敏报告和近期 Mod 日志保存到游戏 ModStorage 的 network-report.txt。仍可单独复制脱敏报告。
- 日志批次写入失败后将重试，保留最近约 16 KiB 的分类事件供导出。
- Steam 备用链路作为常驻独立备用线路始终启用，不再受智能加速影响，也不计入智能加速及中继退避线路。
- 移除正式版 DLL 中的 `Godot.OS` 与实验环境变量读取，收紧本地进程策略校验以适配 Mega Crit 工坊审核规则。
- 修复传输层握手溢出、Windows UDP `ConnectionReset`/`WSAEMSGSIZE`、直连关闭竞态、Harmony 补丁回滚、截断消息反序列化及续局面板残留等问题，并补充回归测试。

## 0.2.51
- 修正多人战斗回放头部不完整时的读取异常，覆盖 2 至 16 人的回放进度与状态摘要。
- 修复乱序到达的重连请求可能使新签发的席位凭证提前失效的问题。
- 补充断线重连、战斗回放、快速读档、拓扑和网络结算的短消息检查。
- 新增单机弱网模拟、满房并发认领和存档分片压力测试，详见 docs/LocalRegression-051.md。

## 0.2.50
- 已验证的原队友自动认回仅授权当前续局，不再写成永久席位绑定；关闭开关后可单次确认。房主明确分配的席位优先于旧归队记录。
- 满员房的 Steam 备用发送预算轮流分配给各玩家；预算耗尽不跳过其余玩家的线路探测。
- EasyTier 全断但 Steam 备用仍通时，智能加速不再误判掉线、升档或延长降档时间。
- 实验性战斗归队等待安全点时，不再每帧重新扫描回放。常规测试入口纳入快速 SL、战斗回放协议、Steam 备用与结算回归。

## v0.2.49 原队友续局

- 续局准备大厅在「续局席位」下方增加「原队友自动认回角色」，默认开启，仅对当前大厅生效。
- 仅凭房主保存、Steam 验证过的本局原席位记录免确认；玩家自报席位仅供人工核对，旧存档没有验证记录时不自动认人。
- 席位已在线或已明确转给其他账号时不覆盖；接手未绑定空位仍要房主确认。未变更游戏存档格式。


## v0.2.47 对局重连实验候选

- 普通模式仅一名原队友掉线时，实验性允许在奖励结算后的可选路地图认回原席位；战斗与待选项不支持。
- 好友房间、房间码、上次房间入口均可查找运行中的房间；游戏继续使用四海联机，Steam 只确认原席位。新设备要求同一个已验证的 Steam 好友账号。
- 只有客机应用该关口快照且房主确认状态没改变后才开放游戏消息；失败只结束该客机的归队尝试。


## v0.2.32 多线路切换与角色昵称

- 同时维护多条可用路径。主线失效时可切换到健康备线，智能加速按需补发和纠错。建议先选两三个不同运营商的中继，维持备线也会消耗流量。
- F9 连接详情显示可用线路数、直连进度和重试信息，内置中继优先显示地区和服务商。
- 修复战斗角色脚下显示 Test Host 或数字 ID 的问题，以及直连恢复后立即退房可能占用席位的问题。

## v0.2.27 SpireLink · 四海联机

- 更新模组名称、设置入口、F9 标题、队内聊天和提示框。沿用原有 Mod ID、存档和配置路径。

## v0.2.26 多人弱网回归与诊断

- 修复乱序时纠错缓存过早淘汰，限制额外中继包数和字节数，跳过过期副本。

- 加入单发对照、独立丢失与连续中断仿真，体检显示会话副本和校验计数，扩展多人重进测试。

## v0.2.25 实验性弱网纠错

- 极端弱网模式启用双发与两包一组 XOR 校验，复用加密通道和去重窗口。

## v0.2.24 自适应冗余与限流

- 智能模式根据探测结果选择 1 至 3 份，拥塞退让，额外流量设置每人和会话上限。

## v0.2.23 单线路错峰补发

- 稳定优先模式可在单线路延后补发，扩展每人去重窗口。保留原主备双发偏好与单发默认值。

## v0.2.22 双版本构建与回归

- 按提交构建两个独立版本，检查共用源码差异、清单、DLL、资源包路径和内容，统一生成校验和。新增可选双分支 CI。

## v0.2.21 多人房间优化

- 角色分配带席位号和准备人数。F9 卡片复用控件并保持滚动位置，聊天记录改用定长队列，共用只读聊天和战斗日志快照。

## v0.2.20 节点设置与入门引导

- 常用操作留在首页，折叠高级参数并展示当前状态。恢复推荐设置保留自定义节点、P2P 选择与凭据偏好，点击保存后生效。增加常见网络失败处理建议。

## v0.2.19 续局席位与快速 SL

- 房主可展开续局席位，查看角色、血量、归队、准备与绑定状态。好友接手时再核对指定席位，已有绑定继续按原 Steam 账号认回。快速 SL 显示归队和等待进度。

## v0.2.18 弱网恢复

- 为已连接远程大厅的客机沿用对局恢复选项。网络变化或备用中继失效时提前重拨。
- 优先直连遇到严重质量下降时允许切换至更优中继，恢复后避免马上反复切换。
- F9 详情和体检报告新增线路中断、切换及恢复统计。新增地址变化、单中继重启、静默断流和多人卡顿回归。

## v0.2.17 角色兼容性

- F9 三种视图支持愚者与符合命名规则的原生头像，缺少图片时保留角色标记。
- 愚者可在已解锁且未准备时分配，续局选座显示中文名。保留原角色编号，请全队升级至同一版本。

## v0.2.16 会话状态与持续集成测试版

- 将解析、启动、等待游戏绑定、握手、活跃、快速 SL 暂存、退出缓冲和停止设为互斥阶段。按租约对象区分新旧会话，退出时取消尚未完成的节点解析或启动等待。
- 保留独立的 P2P 协商状态，单独跟踪游戏心跳是否在等待恢复。房间码和联机协议不变。
- 感谢 @horseman314159 的 PR #8、#9 和 #10。针对本分支改造了 STUN 与 DNS 兼容性、传输启停、诊断日志、房间码保险箱和菜单焦点处理。F9 会标明首跳中继。
- 保险箱已开启但锁定时，留空口令可单独保存节点选项。重新启用加密保存需要原口令，创建新保险箱需要两次输入相同的口令。
- GitHub Actions 在推送、PR 和手动触发时运行无需游戏的检查。提供本地双进程回环测试和发布包校验命令，详见构建说明。

## v0.2.15 轻量网络诊断测试版

- F9 拓扑图和列表共用玩家详情。复用现有选路采样，在关闭面板时仍保留每秒一个样本和最近的主线路切换原因。保留精简和收起卡片。
- 节点设置增加联机体检，支持可选房间码匹配、UDP 绑定、节点解析、TCP/TLS 连接检查、可选 STUN 映射检查与手动脱敏导出。
- 房间码、联机协议和存档格式保持不变。

## v0.2.14 发送与中继性能测试版

- 用发送队列和探测计时器唤醒直连任务，移除空闲时每 5 毫秒轮询。保留原有的有限队列和中继回退。
- 为每名队友缓存主备路径，每次发送仍检查路径是否可用。主备均不可用或队列满时重新查找其他线路。
- 所有候选中继仍可加入。已验证且已有主备的额外线路交错降频探测。仅在存在其他可用中继时逐渐延长反复失败节点的重拨间隔，上限 8 秒。
- 按实际使用分配房主端探测记录，复用单条链路上内容未变化的路由通告。重新连接或获取新地址时重新构造通告。

## v0.2.13 直连恢复与地址回收

- P2P 失败时保留中继，客机按 15、30、60、120、300 秒退避重试，另加至多 1.5 秒随机延迟。房主等待新请求。直连验证成功后重置退避。仅在仍有共同中继、当前玩家身份可核对且双方允许直连时重新打洞。
- 收到系统地址变化通知后，缩短失败路径的等待时间。通知不可用时保留定时重试。已撤销的直连不会在同一配对中重启。
- 房主保留 120 秒不活跃地址，仍有直连的成员受保护。回收旧套接字、路由记录和序列窗口，避免排队数据发给复用地址的新玩家。早期单中继模式在收到后续租约请求时清理。
- 不改变房间码和存档格式。快速 SL 切换服务时清除原配对的重试计划。

## v0.2.12 智能选路测试版

- 每位队友独立比较已验证的 P2P 和中继，支持自动优化、优先稳定、优先直连和优先低延迟。保留关闭直连、双发和旧版低延迟设置。
- F9 区分当前主路径和备用直连，显示平滑 RTT、抖动和探测超时率。双发最多使用两条不同线路，接收端继续按序号去重。
- 房间码、游戏联机消息、存档和续局席位格式不变。所有成员请使用同一版本。

## v0.2.11 托管测试版

- 关闭房间码保存只锁定保险箱。清除磁盘记录需单独勾选确认并保存。
- P2P 和中继各自保留最近八次探测，按原发送时间计算 RTT，忽略重复和过期回应。
- 传输就绪等待上限调整为房主 12 秒、成员 24 秒。建房和续局超时会提示原因，主动取消仍可正常退出。
- 节点输入、导入、测试和连接统一限制 WS 仅用于本机回环。
- 常规测试改用托管传输，覆盖高延迟、保险箱锁定和本机无响应中继。

## v0.1.49
- 房主的左侧队友标签与 F9 玩家行使用同一次游戏心跳采样，延迟和丢包每 4 秒刷新。没有新鲜数据时显示「—」，中继节点和连接链路的 EasyTier 读数单独显示。
- 原版淡出、拉黑加载及淡入期间隐藏 F9 网络悬浮层，加载后恢复之前的状态；快速 SL 和加入进度仍照常显示。
- EasyTier CLI 的概览和详细统计独立读取，单项超时或失败时尽量保留另一项可用数据。采纳 [PR #6](https://github.com/WeiMXi/sts2-easytier-multiplayer/pull/6) 中通过验证的部分。
- 聊天收起时显示未读数，输入框按 Esc 可退出焦点；多人拓扑布局减少标签重叠。节点设置支持复制所勾选地址、批量导入及手动检查已勾选节点的端口／TLS；检查结果不代表游戏路线可用。采纳 [PR #7](https://github.com/WeiMXi/sts2-easytier-multiplayer/pull/7) 中通过验证的部分。感谢 @horseman314159。
- EasyTier 版本、公共节点默认值、存档格式、续局席位绑定、联机协议与本地设置位置均不变。

## v0.1.48
- Take selected improvements from PR #5 (thanks to horseman314159): build only the active expanded treasure layout and improve controller focus navigation; clearer network route and quality badges; reset topology zoom to 100%.
- Reduce HUD text and traffic formatting allocations. Keep the v0.1.47 room, EasyTier defaults, save format, and player binding behavior unchanged.

## v0.1.47
- Leave a short forwarding drain after a guest quits the EasyTier preparation lobby so the host can retire the old peer before the same player joins again. Preserve the in-run and Quick SL paths.
- Dock chat below the network button, retaining saved placements. Align expanded campfire seating with the original background and leave more clearance for the merchant in expanded shops.
- Enable a community EdgeOne WSS 443 and a Beijing Tencent Cloud TCP relay in the default list. Shanghai Telecom `tcp://225284.xyz:11010` becomes opt-in; saved choices stay unchanged.
- Include the UI preview changes below. Save format, Steam seat bindings, and EasyTier version are unchanged.

## v0.1.46 — private UI preview
- Keep the network graph background fixed while nodes, links and labels pan and zoom. Drag the network panel by its title; double-click the title to restore its default position. Polling, room creation and save behavior are unchanged.

## v0.1.45 — private UI preview
- Restyle LAN chat, network views, join controls and mod dialogs with a warm charcoal-and-brass palette. Replace the custom room badge icon with the EasyTier app icon. Networking, refresh cadence and save/seat logic are unchanged.

## v0.1.44
- Let the original host explicitly bind a verified Steam friend to a free old multiplayer seat once per save. Later requests from the same Steam account use that seat on a different computer without rewriting the save or personal config. Quick SL retains the admitted native seat.

## v0.1.43 — private test
- Show an open resume lobby of a visible Steam host friend without requiring a cached room code. In that case request the code privately via Steam after explicit host approval for an original roster seat; gameplay and existing save validation still use EasyTier and native LAN.

## v0.1.42 — private test
- Make full room-code copy/paste distinct from the diagnostic check number. Accept one complete code from common chat formatting, give specific feedback on missing/check-only/ambiguous inputs, and leave room credentials and roster validation unchanged.

## v0.1.41 — private test
- Fit EasyTier node settings to the game viewport. Keep Save and Cancel visible in a fixed footer while the settings body scrolls. Retain the v0.1.40 resume option.

## v0.1.40 — private test
- Resume the original multiplayer save with a newly generated EasyTier room code when reuse fails. Normal reuse, original roster, native join validation and Quick SL stay intact.
- Add a non-joinable room check number and bounded host bootstrap diagnostics to distinguish mismatched codes from missing routes.

## v0.1.39
- During in-run EasyTier guest grace, check existing game heartbeats once a second, display elapsed recovery time, and offer native exit after five seconds of waiting. Existing EasyTier and ENet peers stay alive unless the game times out or the member leaves.
- Keep native timeout, original-roster validation, Quick SL and opt-out behavior. After native teardown, show a manual rejoin hint; do not automatically enter a lobby, load saves or replay combat.

## v0.1.38 — private test
- Enable the existing in-run EasyTier guest recovery window by default for new settings and upgrades without a saved choice. Preserve explicitly saved on/off choices, node settings, and native host/join/Quick SL behavior.

## v0.1.37 — private test
- Use a four-second refresh for network topology, connection list, compact view, dock metrics, and player badges. Tab changes, opening/closing, connection diagnostics, and recovery notices remain responsive.
- Launch the bundled EasyTier core with multithreading. Leave the core version, worker-count defaults, NAT traversal, and P2P settings unchanged.
- Replace the default EdgeOne WSS bootstrap with the existing Shanghai Telecom TCP relay entry. Keep EdgeOne WSS as an option, and retain saved choices and custom lists.

## v0.1.36 — private test
- Adopt the steady-state player-profile changes from PR #1: send a reliable refresh every 60 seconds, retain HUD identity for up to 180 seconds, and coalesce immediate guest replies for newly seen players or replacement tokens.
- Preserve immediate host broadcasts for newly ready identities, local name-cache checks and nickname priority. Clear cached profile/HUD identity on a new LAN service, actual disconnect, or Quick SL rebind.

## v0.1.35 — private test
- Add an opt-in ENet recovery window for active EasyTier guests; preserve the host timeout, join behavior, explicit disconnect, Quick SL, and existing public nodes.
- Show passive in-game warnings and recovery using existing round-trip game heartbeats (no extra probes). Record last game-packet age and observed EasyTier route changes without addresses or credentials.

## v0.1.34
- Incorporate parts of [horseman314159's stability contribution (PR #1)](https://github.com/WeiMXi/sts2-easytier-multiplayer/pull/1): atomic settings writes, better UDP forwarding error handling, read-only listener detection with address checks, consistent EasyTier process encoding and environment, and reduced leaf-node scanning. Refresh the host profile immediately when a new ready identity replaces an old one.
- Retain the four default bootstrap nodes, 2-second detailed HUD refresh, original NAT traversal defaults, and partial HUD snapshots. Do not change the EasyTier binary or nickname cadence pending live testing.
- Includes the tested 16-player expansion, room layouts and the resume, discovery and HUD improvements from v0.1.30 through v0.1.33.

## v0.1.33 — private test
- Raise the LAN/EasyTier room ceiling to 16, including the host. This is a new multiplayer wire format; every client and host must run the same version.
- Reflow big groups in rest sites and shops, and add safe relic layouts for larger treasure rooms, without changing the native small-room layouts.
- Use the installed game’s native enemy HP, block and power scaling with the actual large-party roster, without stacking custom multipliers or changing profiles.

## v0.1.32 — private test
- Do not use the requesting Steam friend's visible in-game presence to authorize an otherwise valid EasyTier room request. Keep the existing live-room, verified friend, and join-token checks.
- Show categorized local EasyTier reader errors in F9; the error does not by itself mean the game disconnected.

## v0.1.31 — private test
- Show EasyTier friend rooms alongside native room controls in the middle of the join screen, with EasyTier markers and distinct resume labels. Hide unused placeholder text in remote Dread lobbies.
- Show opening and joining stages; allow one bounded, cancellable extension while looking for a host route. Never replay a failed version or original-roster handshake.
- Add timestamped, credential-free connection, disconnect and combat-action diagnostics. These events can be correlated but do not prove the cause of a disconnect.
- Share known EasyTier names through the same game display-name API queried by DamageMeter; do not replace game, save, or Steam IDs.
- Add an opt-in latency-first EasyTier route preference for new sessions, off by default. The game still uses ENet/UDP and does not use EasyTier's TCP-only KCP proxy.

## v0.1.30 — private test
- Decouple LAN and EasyTier continue buttons from the original Steam button. This preserves the game's original save/roster validation and avoids a Steam-ID mismatch locking all three buttons for a LAN save.

## v0.1.29
- Restores the original four default community nodes for out-of-the-box remote play; preserves explicit preferences, including all nodes disabled.
- Keeps friend-of-member discovery for fresh lobbies and original-save resumes.

## v0.1.28
- Community nodes no longer activate by default. The first attempt to play remotely without configured peers opens node settings; local LAN play is unchanged. Explicitly saved choices and custom bootstrap files are preserved.
- A Steam friend of a current member can discover and join a fresh Standard or Dread lobby, even without a direct friendship with the host. The host authorizes fresh joins.
- Original save members can discover a resumed lobby through a current Steam friend with the remembered room code. Joins still use the host's EasyTier connection and the original save roster.

## v0.1.25 — initial public release

- LAN/IP and bundled no-adapter EasyTier, Steam friend discovery and invitations.
- Save-and-resume with remembered room code; host-triggered Quick SL keeps the EasyTier route during a successful handoff.
- Vanilla Dread lobby and unlock rules; up to nine-player room layout and serialization.
- Network topology, route list, chat and combat log; teammate latency and loss below the HP bar for the host.
- Room dialogs use the installed game's Simplified Chinese font. Name priority: custom nickname, local Steam friend alias, Steam persona, then fallback.
- Diagnostic logs omit room codes, addresses and Steam IDs.

Compatible test baseline: **Steam public-beta v0.114.0, Windows x64 and Linux x64**. The latest changes were checked with local logic, serialization, native-font and multi-row GUI fixtures. Not every configuration has been tested in live Steam multiplayer.
