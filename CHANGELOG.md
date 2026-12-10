# Changelog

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
