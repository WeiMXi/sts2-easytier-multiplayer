# STS2 LAN Connect · EasyTier

《杀戮尖塔 2》非官方联机 Mod。可以按 IP 局域网直连，也可以通过内置 EasyTier 跨网联机，不创建系统虚拟网卡。Steam 负责好友发现与邀请，远程房间的游戏流量走 EasyTier。

[下载发布包](../../releases) · [本地构建](docs/BUILD.md) · [第三方许可证](THIRD_PARTY_NOTICES.md) · [Changelog](CHANGELOG.md)

## 安装与开房

1. 使用与你同队的玩家相同的游戏版本和 Mod 版本。**v0.1.28 面向 Steam public-beta v0.114.0**。选择 Release 的 Windows x64 或 Linux x64 完整 ZIP；不需要另装 EasyTier。
2. 关闭游戏，将 ZIP 中的 **`sts2_lan_connect`** 文件夹完整放进游戏目录的 **`mods/`**。不要把旧版留在 `mods/` 里。更新时把原目录备份到游戏目录之外，并保留自己的 `config.json`。不要同时安装另一个也使用 `sts2_lan_connect` ID 的大厅 Mod。
3. 房主选「多人 → 创建远程房间」。普通与恐惧模式都可创建；恐惧沿用游戏本身的解锁与选角规则。队友接受 Steam 邀请、从好友列表加入，或私下输入房间码。不要公开房间码。
4. **续局**：同一存档通过「继续远程联机」重开。已入过该房间的队友可在列表选择「EasyTier 续局」。完全重启后，只要同一系统账号仍保有原房间记录，也可复用房间码。
5. **快速 SL**：房主在暂停菜单确认后，全队回到上一处游戏自动存档。原队友可自动重连并准备；交接期间会尝试保留 EasyTier 路由，只重建游戏连接。

跨网联机前先打开「多人 → EasyTier 节点设置」。默认不连接任何社区节点；可手动选择或点击「勾选推荐社区节点」后保存，也可添加自建节点。第三方节点运营方可能看到连接来源 IP，直连失败时也可能中继游戏流量。升级保留玩家已保存的节点；旧版未经修改的随包默认地址不会自动启用。局域网 IP 直连无需配置节点。

新开普通或恐惧房间时，即使 C 不是房主 A 的好友，也可以通过已经入房的好友 B 找到房间。续局时仅原存档成员可加入，且从队友发现续局需要本机仍记得该房间的房间码；换机器或清掉缓存后可向房主私下重新取得房间码。

网络面板用 **F9** 打开，支持拓扑、连接列表、延迟和丢包。可在设置中启用、停用或添加 EasyTier 引导节点。局域网模式仍可按 IP 直连。

最多 9 人的序列化与布局通过本地测试；不代表所有人数、所有节点、所有 Beta 版本均做过实玩。公开引导节点可能变化、转发受限。可用自建节点替代。

## 诊断与隐私

诊断日志只记连接阶段与统计，不记房间码、Steam ID、IP 或网络载荷。Windows：`%APPDATA%\SlayTheSpire2\logs\sts2-lan-connect-debug.log`；Linux：`$XDG_DATA_HOME/SlayTheSpire2/logs/`（默认 `~/.local/share/`；Flatpak Steam 在其沙盒目录下）。反馈问题请附两端日志、时间及版本，不要贴房间码或游戏存档。游戏自身的 `godot.log` 不适合直接公开。

最近房间码本地保存、不走 Steam Cloud：Windows 使用当前用户的系统加密，Linux 使用仅当前用户可读写的文件权限。

## English

Unofficial co-op mod for Slay the Spire 2. LAN/IP and bundled EasyTier multiplayer (no virtual adapter), Steam discovery/invites, room-code fallback, save-and-resume, quick reload, lobby and in-game diagnostics. Download the platform ZIP from Releases and extract its `sts2_lan_connect` directory to the game's `mods/` directory. Players must use matching game and mod versions. Tested game build: Steam public-beta v0.114.0.

Community bootstrap nodes are opt-in. To play remotely, select them or add a trusted self-hosted endpoint under Multiplayer → EasyTier node settings. Operators may see connecting IPs and may relay traffic. LAN/IP play does not require this setup. Existing explicit selections are preserved.

The Mod is based on [STS2 LAN Connect by Yang LIU](https://github.com/emptylower/Slay-the-Spire-2-multiplayer-LAN-mod) under the MIT license. Bundled EasyTier has separate licensing and sources. Neither project is affiliated with Mega Crit or Valve.
