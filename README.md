# SpireLink · 四海联机

[![GitHub 最新发布](https://img.shields.io/github/v/release/WeiMXi/sts2-easytier-multiplayer?include_prereleases&label=GitHub&logo=github)](https://github.com/WeiMXi/sts2-easytier-multiplayer/releases)
[![主分支测试](https://github.com/WeiMXi/sts2-easytier-multiplayer/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/WeiMXi/sts2-easytier-multiplayer/actions/workflows/ci.yml)
[![非游戏环境测试的 Mod 代码行覆盖率门槛 50%](https://github.com/WeiMXi/sts2-easytier-multiplayer/actions/workflows/coverage.yml/badge.svg?branch=main)](https://github.com/WeiMXi/sts2-easytier-multiplayer/actions/workflows/coverage.yml)
[![GitHub 下载量](https://img.shields.io/github/downloads/WeiMXi/sts2-easytier-multiplayer/total?label=Downloads&logo=github)](https://github.com/WeiMXi/sts2-easytier-multiplayer/releases)
[![Mega Crit 对 0.2.27 上传包的审核状态](https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fmodstatus.megacrit.com%2Fv1%2F3852874770-08e9df7f9cddd02f5c85133256dfd71d0ae09226da12ee82e6ef636e5c0f3cad.json&query=%24.state&label=Mega%20Crit%20v0.2.27&logo=steam&color=blue&cacheSeconds=300)](https://modstatus.megacrit.com/v1/3852874770-08e9df7f9cddd02f5c85133256dfd71d0ae09226da12ee82e6ef636e5c0f3cad.json)

**四海之内，皆可爬塔。**\
*Across the world, up the Spire together.*

🌐 16 人联机　⚡ 智能加速　🔗 多路传输　🛡️ Steam 备用

💬 聊天气泡　📜 战斗日志　🔄 快速 SL　👻 夺舍重生　👁 实验观战　💰 实验借钱

[在 Steam 创意工坊订阅](https://steamcommunity.com/sharedfiles/filedetails/?id=3852874770) · [下载 GitHub 手动安装版](https://github.com/WeiMXi/sts2-easytier-multiplayer/releases) · [反馈问题](https://github.com/WeiMXi/sts2-easytier-multiplayer/issues)

SpireLink（原名 STS2 LAN Connect · EasyTier）是《杀戮尖塔 2》的非官方联机 Mod，支持最多 **16 人**（含房主）。同一局域网可以直接输入 IP 加入。异地联机可以用 Steam 邀请、好友房间列表或房间码。无需另开 EasyTier 客户端，也无需安装虚拟网卡。

在队内聊天里商量路线——战斗中发出的消息还会直接以**人物语音气泡**浮现在对应角色头顶；切到战斗日志可查看队友出牌、伤害与格挡；对局结束时展示融合赛博朋克与尖塔风格的**网络结算勋章**。续局时，经房主确认，Steam 好友可以接手尚未绑定的空席位。房主还可在高级设置中开启**实验性原生 3D 只读观战**，观战者随时连入聊天室并自动等待房主进入选路地图安全点后切入画面。

**v0.2.62** 优化了 F9 网络面板和节点设置的中文显示，修复代队友出牌、结束回合和原地快速 SL 的问题。房主可在高级设置中开启实验性代操或观战。标准和恐惧模式都支持只读观战，观战者会在全队回到尚未投票的选路地图后进入。工坊和 GitHub 安装包使用相同的游戏文件，请全队和观战者统一游戏及 Mod 版本。

<details>
<summary>工坊审核记录与测试范围 · Workshop review & test coverage</summary>

[Mega Crit](https://megacrit.com/sts2-mod-rules/) 按每次上传的文件内容提供审核结果。点击徽章可查看对应上传包的官方记录。顶部徽章对应已核实的 0.2.27 上传包，不能代表后续版本。未列出的版本请勿视为已通过。徽章可能因缓存延迟更新。

| 上传包 | Mega Crit 审核状态 |
| --- | --- |
| 0.2.50 | [![0.2.50 审核状态](https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fmodstatus.megacrit.com%2Fv1%2F3852874770-ac8506dbdafa0e9e4d3b4724a7c8011c930ccb8f5921c6312cf57df5431d4694.json&query=%24.state&label=Mega%20Crit%20v0.2.50&logo=steam&color=blue&cacheSeconds=300)](https://modstatus.megacrit.com/v1/3852874770-ac8506dbdafa0e9e4d3b4724a7c8011c930ccb8f5921c6312cf57df5431d4694.json) |
| 0.2.32 | [![0.2.32 审核状态](https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fmodstatus.megacrit.com%2Fv1%2F3852874770-6e36530ff95a3973e9130e9715297a660f14f356085e6e84f918e229c82998bf.json&query=%24.state&label=Mega%20Crit%20v0.2.32&logo=steam&color=blue&cacheSeconds=300)](https://modstatus.megacrit.com/v1/3852874770-6e36530ff95a3973e9130e9715297a660f14f356085e6e84f918e229c82998bf.json) |
| 0.2.27 | [![0.2.27 审核状态](https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fmodstatus.megacrit.com%2Fv1%2F3852874770-08e9df7f9cddd02f5c85133256dfd71d0ae09226da12ee82e6ef636e5c0f3cad.json&query=%24.state&label=Mega%20Crit%20v0.2.27&logo=steam&color=blue&cacheSeconds=300)](https://modstatus.megacrit.com/v1/3852874770-08e9df7f9cddd02f5c85133256dfd71d0ae09226da12ee82e6ef636e5c0f3cad.json) |

覆盖率徽章显示主分支是否达到 50% 的行覆盖率门槛。仅统计无需游戏即可测试的 Mod 源文件，排除测试代码，跨项目重复行只计算一次。点击徽章打开最近一次运行的 Summary，可查看实测百分比和行数。

Each review badge tracks one specific Workshop upload. Approval does not carry over to later builds. The coverage check measures mod source lines linked into portable tests only. Open the latest workflow summary for the measured percentage.

</details>

## 选择一种安装方式

| 安装方式 | 安装方法 |
| --- | --- |
| Steam 创意工坊版 | 点击上方订阅链接，下载完成后在游戏中启用 |
| GitHub 手动安装版（含移动端 / 无 Steam 跨端） | 在 Releases 下载对应版本的手动安装 ZIP（0.2.52 起以 `-github.zip` 结尾），将整个 `sts2_lan_connect` 文件夹解压到游戏的 `mods/` 目录；支持通过房间码或局域网 IP 与 PC 跨端联机 |

**旧版保险箱用户请留意**　升级前请先用旧版取出需要的房间码。新版只在本次游戏运行期间记住房间码，不会读取或删除原有的加密文件。

全队请使用相同的游戏构建和同一版 Mod。游戏需支持 ModStorage。升级前备份存档和配置，移走手动安装的旧版，避免同时加载两份或叠加其他扩容 Mod。

## 和朋友开一局

1. **建房**　房主在「多人」菜单创建远程房间。局域网玩家也可以直接建局域网房间，无需中继。
2. **加入**　接受 Steam 邀请或从好友列表加入。看不到房间时，请房主私发完整房间码。10 位核对号仅用于排查问题。
3. **续局**　原房主从多人存档继续，展开席位查看角色、血量和归队情况。换中继后，房主可为同一存档生成新房间码，再邀请队友。
4. **快速 SL**　在暂停菜单回到上一个自动存档。按界面提示查看还有谁正在归队。
5. **队伍 Ping**　把鼠标移到目标上按 **F7**，选择短语发送位置，按 Esc 取消。聊天栏的 **Ping** 只发文字。标记按屏幕比例定位，约 3 秒后淡出，聊天记录可回看。队友打开不同界面时位置可能有偏差。

   在「设置 → 常规」靠上方的金边 **四海联机设置** 或「多人 → 四海联机设置」打开「自定义 Ping」。第一栏设置战斗中「结束回合」下方 Ping 按钮的气泡台词，留空沿用角色原台词。下方四条短语用于 F7 和聊天栏，可单独关闭屏幕标记。每条最多 20 字，留空恢复默认。保存后立即生效。

6. **查看队友**　联机对局中按 **F8** 或打开「队内聊天 → 队友」，用下拉列表或左右箭头切换。可查看药水槽、战斗手牌、当前费用和能量。再次按 F8 收起。此页只读，无需开启代操。

## 出现卡顿时怎么选

进入战斗时，同步等待满 2.5 秒会显示人数（含自己）、等待时间和未同步的队友。所有人到齐后仍需等房主确认。面板不会自动踢人。

- **房主**已同步且只差一人时，开启远程断流保护须等 **95 秒**才可手动移除该玩家，其他情况等 **30 秒**。
- **加入者**已同步后，连续 **30 秒**无进展可自行离开。

两种操作都要在 **6 秒内再次点击**确认。同步有进展或名单变化时会撤销确认并重新计时。目标不再符合条件时也会撤销确认。

先按 **F9** 查看延迟、丢包和线路变化。加入者可在「多人 → 四海联机设置」展开高级选项，保存后重新入房。以下策略用于支持多路径的远程房间。

| 发包策略 | 适用情况 |
| --- | --- |
| 节省流量 | 每 5 个原包在主路额外补发 1 次，单路 1.2 倍 |
| 智能加速（默认） | 每路 2 倍起步，稳定后每 5 分钟降档。断流恢复后升一级（最低 2 倍、最高 3 倍），降档间隔翻倍 |
| 高可用 | 优先使用三条已验证线路，每路 1.5–3 倍，步长 0.25 倍 |
| 主备双发 | 用两条已验证线路，各发 1.2 倍；只有一条时按单路 1.2 倍 |

**Steam 备用链路**在 Steam 登录并完成双向验证后默认常驻启用（固定约 1.2 倍发包），独立于上述策略之外运行，不受智能加速升降档或限流影响，也不计入智能加速的可用/备用线路中。按 **F9** 可在顶部状态栏、队友详情卡和右上角全员平铺透明背景卡片（交互完全穿透游戏）中实时查看 Steam 备用与各路延迟状态。

额外副本和校验包会增加流量。中继拥堵时建议先换节点。直连中断时，若游戏仍在线且中继可用，可切回中继。

### 断流和自动归队

请全队使用同一构建。高级设置中的「断流时保留连接，掉线后尝试自动归队」默认开启，下次建房或入房生效。房主和加入者分别设置。在兼容的游戏版本中，开启保护会将远程大厅和对局中已建立的 ENet 连接的最小、最大超时参数分别设为 **80 秒和 95 秒**。实际断开时间取决于重传时机等因素。入房握手时限不变。心跳恢复后，战斗数据可能仍在重传。

标准远程对局中，开启保护的加入者意外掉线后会在主菜单尝试联系原 Steam 好友房主。**房主留在原局，战斗结算后停在可选路地图，全队先别投票。** 仅缺这一人、原房间和席位核验通过且地图可恢复时，加入者会加载房主的当前进度，无需全队重开。

从掉线起 **4 分钟**内最多发起 **3 次**连接，等待时可取消。每次收到快照后，恢复进度与等待房主确认共用 **25 秒**。若失败后需要返回主菜单，最多另等 **5 秒**。仍有加载任务未结束或返回菜单失败时，本次自动重试会停止。

主动退出、房主手动移除玩家和快速 SL 都不会触发自动归队，也不计入意外掉线。退出或被移除后再加入，仍不获全勤。

若房主已退出、无法核验身份、同时缺少多人或长时间无法回到可恢复的地图，请按提示尝试「重进上次远程房间」或由房主从存档续局。

## 连接与隐私

- 新安装默认自动管理，从 15 个内置候选来源中择优，常态最多维持 6 条中继。支持动态协商的自动管理房间可临时再开 1 条连接，验证双方均已启用的候选。旧配置保留原勾选，按手动管理读取。自动管理可取消勾选以禁用节点。双方至少需要一个共同可用的中继。可在节点设置中替换节点或关闭 P2P 直连。中继运营者和直连队友可能看到你的来源 IP。
- 高级网络设置中的实验性直连默认关闭。双方启用后才尝试多出口预测、TCP 映射测量与直连，并在本机记录协议偏好。入房失败时请先核对双方游戏及模组版本。
- 无法入房时，先核对版本和完整房间码，再运行「四海联机设置 → 联机体检」。端口检查通过仍需实际入房验证。可选的 STUN 检查会向公共服务发送请求，对方可见来源 IP。
- 反馈时请附双方版本、发生时间、操作步骤和脱敏体检报告。请勿公开房间码、存档或完整游戏日志。
- 体检完成后，可以复制脱敏报告，或点击「保存脱敏报告和近期日志到游戏存储」。在游戏用户数据目录的 `mod_data` 下找到以 `sts2_lan_connect` 开头的文件夹，打开 `data/network-report.txt` 即可查看。每次保存会覆盖上一份报告。

[详细网络说明](docs/NETWORK.md) · [更新日志](CHANGELOG.md) · [本地构建](docs/BUILD.md) · [托管版说明](docs/MANAGED-CANDIDATE.md) · [第三方声明](THIRD_PARTY_NOTICES.md)

## English

🌐 16-player co-op · ⚡ Adaptive networking · 🔗 Multipath & Steam backup · 🛡️ Packet recovery

💬 Chat bubbles · 📜 Combat log · 🔄 Quick Reload · 👻 Seat takeover · 👁 Experimental spectate · 💰 Experimental loans

SpireLink (formerly STS2 LAN Connect · EasyTier) is an unofficial co-op mod for Slay the Spire 2, for up to 16 players including the host. Join over LAN, via Steam friends or with a private room code—including cross-platform play between PC and non-Steam / community mobile runtimes using the same ModStorage-enabled game build. Use matching game and mod builds. Choose either the [Workshop subscription](https://steamcommunity.com/sharedfiles/filedetails/?id=3852874770) or the [GitHub ZIP](https://github.com/WeiMXi/sts2-easytier-multiplayer/releases). Extract the ZIP's entire `sts2_lan_connect` folder into `mods/`. Remote play uses community relays and optional P2P. Relay operators and direct peers may see your IP address.

**v0.2.62** reduces stutter in the F9 panel and network settings, and fixes proxy play, end-of-turn handling and in-place Quick Reload. Hosts can enable experimental proxy play or spectating in advanced settings. In standard and Dread runs, spectators enter a read-only view at the next map before voting starts. Steam and GitHub installs use identical game files. All players and spectators should use matching game and mod versions.

### Install and play

1. Use a game build with ModStorage. Back up saves and settings. Remove old manual installs and avoid other lobby expansion mods.
2. Subscribe on Steam or download the manual install ZIP from Releases (ending in `-github.zip` from 0.2.52 onward). Install only one copy. Room codes last for the current session only.
3. Host a remote room from Multiplayer. Accept an invite, pick a friend’s room or enter the full code privately. The ten-digit reference number is for troubleshooting only. For LAN play, connect by IP without a relay.
4. Plan moves in chat or switch to the combat log for cards played, damage and block. Quick Reload in the pause menu returns the group to the last autosave and shows who has rejoined.
5. To resume a save, the original host opens it and checks characters, HP and seat status. With approval, a Steam friend can take over an unbound empty seat. If changing relays, share the new code privately.
6. **Team Ping** — Point at a location and press **F7** to pick a phrase, or use **Ping** in chat for text only. Press Esc to cancel. Positions are relative to the screen and may differ across views. Under General → 四海联机设置 → 自定义 Ping, the first field sets the speech bubble for the Ping button below End Turn. Leave it blank for native dialogue. The four F7 and chat phrases are separate.

7. Press **F8** or open **Team** in chat to inspect a teammate's potions, combat hand, card costs and energy. Switch teammates with the arrows or picker. Press F8 again to close. The view is read-only and works independently of host control.

### Connection settings

After 2.5 seconds of combat sync, the panel shows who is still loading. The count includes you. Once everyone has synced, clients wait for host confirmation. The panel never kicks anyone automatically.

- **Hosts** who have synced can remove the sole pending player after **95 seconds** without progress if remote recovery is enabled, or **30 seconds** otherwise.
- **Guests** who have synced can leave their own session after **30 seconds** without progress.

Both actions require a second click within **6 seconds**. Sync progress or a roster change cancels confirmation and restarts the timer. Confirmation also expires if the selected player is no longer eligible.

Press **F9** to inspect latency, packet loss and route changes. Before joining a multipath room, choose a packet policy in the advanced SpireLink settings (四海联机设置). Save and rejoin to apply it.

| Policy | When to use it |
| --- | --- |
| Economy | One path; 1.2× on average |
| Smart (default) | Starts at 2× per path and steps down after each stable five-minute interval; after an outage, steps up at least one tier (2× minimum, 3× maximum) and doubles the interval |
| High availability | Uses up to three verified paths, at a selectable target of 1.5×–3× per path in 0.25× increments |
| Dual path | Up to two verified paths, 1.2× per path |

**Steam Backup** stays always-on as an independent permanent backup lane once both Steam peers verify reachability (~1.2×), unaffected by Smart acceleration tiers or throttling and not counted among Smart acceleration's routes.

Copies and parity consume additional data. If a relay is congested, try another node. The connection may fall back to a relay if a direct route fails.

### Recovering from an outage

Use the same build on every machine. Recovery is on by default in advanced settings. Each player controls their own setting, which takes effect the next time they host or join. On compatible game builds, recovery sets ENet's minimum and maximum timeouts to **80 and 95 seconds** for established connections in remote lobbies and runs. Actual disconnect times depend on retransmission timing. Initial join deadlines stay unchanged. Combat data may arrive after heartbeats resume.

If a guest with recovery enabled loses connection in a standard remote run, the mod tries to reach the original host through Steam Friends after returning to the main menu. **Keep the run open and wait on the route map after combat. Hold off on voting.** The guest loads the host's current progress once only one player is missing, the room and original seat are verified and a consistent snapshot is available.

Up to **three** connection attempts can start within **four minutes** of the disconnect. Guests may cancel while waiting. Restoring a snapshot and waiting for host confirmation share a **25-second** deadline. After a failure, the mod waits up to **5 more seconds** for the main menu. An unfinished load or failed menu transition stops automatic retries for this disconnect.

Quitting, being kicked by the host and Quick Reload never trigger automatic rejoin or count as accidental disconnects. Players who quit or are kicked lose eligibility for perfect attendance even if they return.

If the host leaves, multiple seats are missing or verification fails, try the last-room button when conditions permit or resume from the host's save.

### Privacy and troubleshooting

- Five community nodes are enabled by default. Remote players need a working relay in common. Change nodes or disable P2P in node settings. Optional STUN checks expose the source IP to the discovery service.
- Check versions and the full code, then run the network health check in node settings. A successful port check alone does not guarantee entry. Copy the redacted report or save it with recent mod events to game storage.
- [Report issues](https://github.com/WeiMXi/sts2-easytier-multiplayer/issues) with versions, time, steps and the redacted report. Keep room codes, saves and full logs private.
- Look for `data/network-report.txt` in the folder starting with `sts2_lan_connect` under `mod_data`. Each save replaces the previous report.

Based on [STS2 LAN Connect by Yang LIU](https://github.com/emptylower/Slay-the-Spire-2-multiplayer-LAN-mod) under MIT. Unaffiliated with Mega Crit or Valve.
