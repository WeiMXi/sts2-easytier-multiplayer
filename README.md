# STS2 LAN Connect · EasyTier

《杀戮尖塔 2》非官方联机 Mod。可以按 IP 局域网直连，也可以通过内置 EasyTier 跨网联机，不创建系统虚拟网卡。Steam 负责好友发现与邀请，远程房间的游戏流量走 EasyTier。

[下载发布包](../../releases) · [本地构建](docs/BUILD.md) · [第三方许可证](THIRD_PARTY_NOTICES.md) · [Changelog](CHANGELOG.md)

> **当前分支：0.2.0 纯 C# 候选。** [构建、功能及测试说明](docs/MANAGED-CANDIDATE.md)。本分支并非正式发行；下方稳定版安装说明适用于旧版。

## 安装与开房

1. 使用与你同队的玩家相同的游戏版本和 Mod 版本。**v0.1.34 面向 Steam public-beta v0.114.0**。从 Release 或创意工坊安装，并确保全员使用同一版。无需另装 EasyTier。
2. 关闭游戏，将 ZIP 中的 **`sts2_lan_connect`** 文件夹完整放进游戏目录的 **`mods/`**。不要把旧版留在 `mods/` 里。更新时把原目录备份到游戏目录之外，并保留自己的 `config.json`。不要同时安装另一个也使用 `sts2_lan_connect` ID 的大厅 Mod。
3. 房主选「多人 → 创建远程房间」。普通与恐惧模式都可创建；恐惧沿用游戏本身的解锁与选角规则。队友接受 Steam 邀请、从好友列表加入，或私下输入房间码。不要公开房间码。
4. **续局**：同一存档通过「继续远程联机」重开。已入过该房间的队友可在列表选择「EasyTier 续局」。完全重启后，只要同一系统账号仍保有原房间记录，也可复用房间码。若双方连上共同中继却找不到房主，退出大厅后在原档选择「继续远程联机 → 换新房间码续局」。仍载入同一份存档，原队友使用本次的新码。
5. **快速 SL**：房主在暂停菜单确认后，全队回到上一处游戏自动存档。原队友可自动重连并准备；交接期间会尝试保留 EasyTier 路由，只重建游戏连接。

跨网联机开箱即用：默认使用五个社区节点，无需手动勾选。新增枣庄 EdgeOne WSS 和北京 TCP，上海电信 `tcp://225284.xyz:11010` 改为可选；EasyTier 多线程默认开启，NAT 打洞策略不变。在「多人 → EasyTier 节点设置」可禁用、替换或添加自建节点；升级不会覆盖已保存的选择；可点「恢复默认勾选 → 保存」切到新默认。第三方运营方可能看到连接来源 IP，直连失败时也可能中继游戏流量。局域网 IP 直连不使用这些节点。

新开普通或恐惧房间时，即使 C 不是房主 A 的好友，也可以通过已经入房的好友 B 找到房间。续局时仅原存档成员可加入。房主是 Steam 好友并可见时，加入页会显示正在开放的 EasyTier 续局；点击续局后，原房主可首次把经 Steam 验证的队友绑定到该旧档的原席位。绑定记录只保存在房主本机，不改游戏存档。以后同账号换机从该列表续局，无需迁移 config.json；房主换机时本地绑定不会自动同步。手输码或经中间队友的旧式续局仍依赖原来的联机身份。房主离线、房间关闭或隐身时，可私下使用房间码。

Steam 隐身不会被更改。若好友房间未显示，或 Steam 邀请没有送达，可请房主私下发房间码，在「多人 → 加入 → 用房间码加入」直接连接；续局仍要求原存档成员。不要为了加入房间公开房间码。

网络面板用 **F9** 打开；拖动标题可以移位，双击标题恢复位置。聊天默认停靠在网络按钮下方，原有手动摆放的位置保留。网络面板支持拓扑、连接列表、延迟和丢包。拓扑、连接列表、精简视图、网络按钮和队友质量标签每 4 秒刷新一次；展开、切换标签和断流提示不必等待这个周期。可在设置中启用、停用或添加 EasyTier 引导节点。局域网模式仍可按 IP 直连。

**短时断流（测试版）**：正在玩的 EasyTier 对局会在 F9 按钮附近被动提示心跳中断或恢复，提示本身不会重连，EasyTier 仍照常自动换路。v0.1.38 默认开启「对局短时断流时多等一会」。以前没保存过此项的玩家也会默认开启，已明确保存的开关不变；可在「EasyTier 节点设置」手动关闭，下次新开或加入房间生效。该选项只放宽已开始对局的成员端超时，房主保留原有超时设置。v0.1.39 会在等待期间每秒读取一次游戏现有的心跳状态，不另发探测包；等待提示出现 5 秒后，可取消等待并正常离开对局。此过程不新建游戏连接。如果原版已经判定掉线，仍通过「重联上次房间」尝试加入，必要时请房主先用原存档开启续局，不自动重进或读档。加入房间、主动退出、快速 SL 不变。长时间断网仍会掉线，开启此项时可能会稍晚提示掉线。可在 GitHub Releases 或 Steam 创意工坊安装；同一房间所有人都需使用相同的游戏版本和 Mod 版本。

v0.1.34 的远程联机及按 IP 联机大厅最多容纳 16 人。敌人的生命、格挡和支持人数缩放的能力沿用同一游戏版本的原版计算，不额外叠加倍率。人数及部分行动的数据格式有变化，所有队员必须使用同版 Mod，不要混装本版和旧版，也不要同时加载其他扩容 Mod。建议先用新开的普通房间验证，不要用唯一的六人旧档首测。公开引导节点可能变化、转发受限，可用自建节点替代。

## 诊断与隐私

诊断日志只记连接阶段与统计，不记房间码、Steam ID、IP 或网络载荷；只记录一个不能用于加入的房间核对号。Windows：`%APPDATA%\SlayTheSpire2\logs\sts2-lan-connect-debug.log`；Linux：`$XDG_DATA_HOME/SlayTheSpire2/logs/`（默认 `~/.local/share/`；Flatpak Steam 在其沙盒目录下）。反馈问题请附两端日志、时间及版本，不要贴房间码或游戏存档。游戏自身的 `godot.log` 不适合直接公开。

最近房间码本地保存、不走 Steam Cloud：Windows 使用当前用户的系统加密，Linux 使用仅当前用户可读写的文件权限。

## English

Unofficial co-op mod for Slay the Spire 2. LAN/IP and bundled EasyTier multiplayer (no virtual adapter), Steam discovery/invites, room-code fallback, save-and-resume, quick reload, lobby and in-game diagnostics. Download the platform ZIP from Releases and extract its `sts2_lan_connect` directory to the game's `mods/` directory. Players must use matching game and mod versions. Tested game build: Steam public-beta v0.114.0.

Remote play uses five community bootstrap nodes by default. You can disable or replace them under Multiplayer → EasyTier node settings. Operators may see connecting IPs and may relay traffic. LAN/IP play does not require this setup. Existing explicit selections are preserved.

The Mod is based on [STS2 LAN Connect by Yang LIU](https://github.com/emptylower/Slay-the-Spire-2-multiplayer-LAN-mod) under the MIT license. Bundled EasyTier has separate licensing and sources. Neither project is affiliated with Mega Crit or Valve.
