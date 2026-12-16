# SpireLink · 四海联机

**四海之内，皆可爬塔。**\
*Across the world, up the Spire together.*

🌐 16 人联机　⚡ 智能加速　🔗 多路传输　🛡️ 多路冗余

💬 队内聊天　📜 战斗日志　🔄 快速 SL　👻 夺舍重生

[在 Steam 创意工坊订阅](https://steamcommunity.com/sharedfiles/filedetails/?id=3852874770) · [下载 GitHub 手动安装版](https://github.com/WeiMXi/sts2-easytier-multiplayer/releases/tag/v0.2.52) · [反馈问题](https://github.com/WeiMXi/sts2-easytier-multiplayer/issues)

SpireLink（原名 STS2 LAN Connect · EasyTier）是《杀戮尖塔 2》的非官方联机 Mod，支持最多 **16 人**（含房主）。同一局域网可以直接输入 IP 加入。异地联机可以用 Steam 邀请、好友房间列表或房间码。无需另开 EasyTier 客户端，也无需安装虚拟网卡。

在队内聊天里商量路线，或切到战斗日志查看队友出牌、伤害与格挡。续局时，经房主确认，Steam 好友可以接手尚未绑定的空席位。

**v0.2.52** 工坊订阅和 GitHub 手动安装使用同一套游戏文件。你和队友可以各选一种安装方式，只要游戏和 Mod 版本一致，就能一起爬塔。

## 选择一种安装方式

| 安装方式 | 安装方法 |
| --- | --- |
| Steam 创意工坊版 | 点击上方订阅链接，下载完成后在游戏中启用 |
| GitHub 手动安装版 | 下载 `sts2-lan-connect-v0.2.52-github.zip`，将整个 `sts2_lan_connect` 文件夹解压到游戏的 `mods/` 目录 |

**旧版保险箱用户请留意**　升级前请先用旧版取出需要的房间码。新版只在本次游戏运行期间记住房间码，不会读取或删除原有的加密文件。

全队请使用相同的游戏构建和同一版 Mod。游戏需支持 ModStorage。升级前备份存档和配置，移走手动安装的旧版，避免同时加载两份或叠加其他扩容 Mod。

## 和朋友开一局

1. **建房**　房主在「多人」菜单创建远程房间。局域网玩家也可以直接建局域网房间，无需中继。
2. **加入**　接受 Steam 邀请或从好友列表加入。看不到房间时，请房主私发完整房间码。10 位核对号仅用于排查问题。
3. **续局**　原房主从多人存档继续，展开席位查看角色、血量和归队情况。换中继后，房主可为同一存档生成新房间码，再邀请队友。
4. **快速 SL**　在暂停菜单回到上一个自动存档。按界面提示查看还有谁正在归队。

## 出现卡顿时怎么选

先按 **F9** 查看延迟、丢包和线路变化。加入者可在「多人 → 四海联机设置」展开高级选项，保存后重新入房。以下策略用于支持多路径的远程房间。

| 发包策略 | 适用情况 |
| --- | --- |
| 节省流量 | 每 5 个原包在主路额外补发 1 次，单路 1.2 倍 |
| 智能加速（默认） | 每路 2 倍起步，稳定后每 5 分钟降档。断流恢复后升一级（最低 2 倍、最高 3 倍），降档间隔翻倍 |
| 高可用 | 优先使用三条已验证线路，每路 1.5–3 倍，步长 0.25 倍 |
| 主备双发 | 用两条已验证线路，各发 1.2 倍；只有一条时按单路 1.2 倍 |

额外副本和校验包会增加流量。中继拥堵时建议先换节点。直连中断时，若游戏仍在线且中继可用，可切回中继。游戏已提示掉线时请重新入房。

## 连接与隐私

- 远程联机默认启用五个社区节点。双方至少需要一个共同可用的中继。可在节点设置中替换节点或关闭 P2P 直连。中继运营者和直连队友可能看到你的来源 IP。
- 无法入房时，先核对版本和完整房间码，再运行「四海联机设置 → 联机体检」。端口检查通过仍需实际入房验证。可选的 STUN 检查会向公共服务发送请求，对方可见来源 IP。
- 反馈时请附双方版本、发生时间、操作步骤和脱敏体检报告。请勿公开房间码、存档或完整游戏日志。
- 体检完成后，可以复制脱敏报告，或点击「保存脱敏报告和近期日志到游戏存储」。在游戏用户数据目录的 `mod_data` 下找到以 `sts2_lan_connect` 开头的文件夹，打开 `data/network-report.txt` 即可查看。每次保存会覆盖上一份报告。

[详细网络说明](docs/NETWORK.md) · [更新日志](CHANGELOG.md) · [本地构建](docs/BUILD.md) · [托管版说明](docs/MANAGED-CANDIDATE.md) · [第三方声明](THIRD_PARTY_NOTICES.md)

## English

🌐 16-player co-op · ⚡ Adaptive networking · 🔗 Multipath support · 🛡️ Packet recovery

💬 Team chat · 📜 Combat log · 🔄 Quick Reload · 👻 Character takeover

SpireLink (formerly STS2 LAN Connect · EasyTier) is an unofficial co-op mod for Slay the Spire 2, for up to 16 players including the host. Join over LAN, via Steam friends or with a private room code. Use matching game and mod builds. Choose either the [Workshop subscription](https://steamcommunity.com/sharedfiles/filedetails/?id=3852874770) or the [GitHub ZIP](https://github.com/WeiMXi/sts2-easytier-multiplayer/releases/tag/v0.2.52). Extract the ZIP's entire `sts2_lan_connect` folder into `mods/`. Only the GitHub ZIP supports encrypted room history. Remote play uses community relays and optional P2P. Relay operators and direct peers may see your IP address.

**v0.2.52** Steam and GitHub players can join the same room. Both installs use identical game files. If you used the old room code vault, retrieve any codes you need before upgrading. Your old encrypted files stay in place.

### Install and play

1. Use a game build with ModStorage. Back up saves and settings. Remove old manual installs and avoid other lobby expansion mods.
2. Subscribe on Steam or download `sts2-lan-connect-v0.2.52-github.zip` from the release above. Install only one copy. Room codes last for the current session only.
3. Host a remote room from Multiplayer. Accept an invite, pick a friend’s room or enter the full code privately. The ten-digit reference number is for troubleshooting only. For LAN play, connect by IP without a relay.
4. Plan moves in chat or switch to the combat log for cards played, damage and block. Quick Reload in the pause menu returns the group to the last autosave and shows who has rejoined.
5. To resume a save, the original host opens it and checks characters, HP and seat status. With approval, a Steam friend can take over an unbound empty seat. If changing relays, share the new code privately.

### Connection settings

Press **F9** to inspect latency, packet loss and route changes. Before joining a multipath room, choose a packet policy in the advanced SpireLink settings (四海联机设置). Save and rejoin to apply it.

| Policy | When to use it |
| --- | --- |
| Economy | One path; 1.2× on average |
| Smart (default) | Starts at 2× per path and steps down after each stable five-minute interval; after an outage, steps up at least one tier (2× minimum, 3× maximum) and doubles the interval |
| High availability | Uses up to three verified paths, at a selectable target of 1.5×–3× per path in 0.25× increments |
| Dual path | Up to two verified paths, 1.2× per path |

Copies and parity consume additional data. If a relay is congested, try another node. The connection may fall back to a relay if a direct route fails. Rejoin if the game has already disconnected.

### Privacy and troubleshooting

- Five community nodes are enabled by default. Remote players need a working relay in common. Change nodes or disable P2P in node settings. Optional STUN checks expose the source IP to the discovery service.
- Check versions and the full code, then run the network health check in node settings. A successful port check alone does not guarantee entry. Copy the redacted report or save it with recent mod events to game storage.
- [Report issues](https://github.com/WeiMXi/sts2-easytier-multiplayer/issues) with versions, time, steps and the redacted report. Keep room codes, saves and full logs private.
- Look for `data/network-report.txt` in the folder starting with `sts2_lan_connect` under `mod_data`. Each save replaces the previous report.

Based on [STS2 LAN Connect by Yang LIU](https://github.com/emptylower/Slay-the-Spire-2-multiplayer-LAN-mod) under MIT. Unaffiliated with Mega Crit or Valve.
