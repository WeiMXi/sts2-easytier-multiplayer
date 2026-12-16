# Build / 构建

Requirements: .NET 9 SDK (9.0.3xx as pinned in `global.json`), Godot 4.5.1 (Mono), and a locally installed, supported Slay the Spire 2 build. The game assemblies are **not** included in this repository. The build references your own installed `sts2.dll`, Harmony and Steamworks.NET.

## Linux / macOS shell

```sh
GODOT=godot ./scripts/build.sh "/path/to/Slay the Spire 2"
```

## Windows PowerShell

```powershell
./scripts/build.ps1 -GameRoot "C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2" -Godot "C:\tools\Godot_v4.5.1-stable_mono_win64_console.exe"
```

Both scripts stage only the Mod's DLL, manifest and generated PCK into `dist/sts2_lan_connect/` by default; they do not modify the game installation. The game’s assets and DLLs must not be redistributed. Use a game build with ModStorage. Do not include legacy EasyTier executables or peers files.

Standalone source tests (no game process): `./scripts/test.sh`. To include supported game-assembly serialization tests, pass the installed `data_sts2_…` directory as the first argument, and optionally the staged Mod DLL as the second argument for the combat log, expanded lobby, and Quick SL tests. The lifecycle tests use in-memory storage and a silent TCP listener on loopback. Allow about 12 seconds for the host timeout check. Live Steam, gameplay and overlay checks require separate game sessions.

## 0.2.26 自动检查与打包

GitHub Actions 的 portable 作业使用只读仓库权限，在推送、拉取请求和手动触发时运行 `bash scripts/test.sh`。覆盖清单版本、许可证文件、HUD、传输和会话状态、邀请、节点设置、玩家资料、心跳恢复。公共运行器无需游戏文件。完整构建、游戏集成测试和安装包检查在装有游戏的本机执行。

Linux 下先按上文构建，设置 GAME 为游戏根目录、GODOT 为 Godot .NET 可执行文件绝对路径、CORE 为本地 EasyTier Core 可执行文件路径。需要 Python 3、libgcc 和空闲的 UDP 33771 端口。不要并行运行多个回环测试。

```sh
export GODOT
data="$GAME/data_sts2_linuxbsd_x86_64"
mod=dist/sts2_lan_connect
bash scripts/test.sh "$data" "$mod/sts2_lan_connect.dll"
bash scripts/test-loopback.sh "$data" "$CORE" "$mod"
dotnet run --project tests/PackageChecks -c Release -- "$mod"
```

回环脚本使用临时项目，分别验证发布版的角色分配、头像、双发、体检、地址变化、六人大厅、重拨、断流和快速 SL，以及测试版的直连恢复、仅一个共同节点和 12 条线路故障切换。测试目录位于忽略的 dist/.qa，含本地程序集及临时房间信息，请勿上传。最后一条命令检查清单和程序集版本、测试专用类型、PCK 文件头、目录白名单，并校验压缩内容，生成 ZIP 和 SHA256 文件。脚本不会发布版本。

## 统一构建

日常开发提交至 dev，通过验证后合入 main。两种安装方式共用游戏的 ModStorage。无需渠道分支或补丁。

- `bash scripts/build-pair.sh --portable` 在当前目录运行无需游戏的检查。
- `GODOT=/path/to/godot bash scripts/build-pair.sh /path/to/game` 从 HEAD 导出临时目录，编译一次，校验后运行完整回归。输出目录 packages 中有 GitHub 手动安装包和 Steam 上传包。两者的 DLL、PCK 和清单逐字节相同，只安装一份。静态检查不代表工坊批准。

大房间探针在隔离的测试网络运行，设置 FIX_MANY=1 和 FIX_PLAYERS=8、12 或 16，FIX_REJOIN=1 追加两名玩家同时重进。记录房主中继累计流量及开房后经过的时间，不能直接当作公网带宽。

### 0.2.22 ENet 离场回归


在隔离网络运行 ManagedNatFixture 时设置 `FIX_MANY=1 FIX_PLAYERS=12 FIX_REJOIN=1 FIX_BURST=1`。两名玩家重进后，房主逐人核对回复，再让除一名队友外的所有客人同时退出。检查房主和留下的队友仍能双向聊天、原生名单和连接数一致、发送保护已加载。跳过次数受事件调度影响，可能为零。脚本会检查所有进程日志，出现 ENet 通道发送错误即失败。

### 0.2.22 角色分配与诊断回归


在已有隔离环境中运行 ManagedNatFixture 时加上 `FIX_MANY=1 FIX_PLAYERS=8 FIX_REJOIN=1 FIX_BURST=1 FIX_TARGET=1`。该场景通过原生大厅收取选角消息，使用实际 Godot 控件。探针没有主菜单，选角期间由探针手动驱动面板刷新，原生 ENet 大厅持续运行。断开目标和另一人后试发过时点击，再明确重选。双路径回归参数为 `FIX_DUP=1 FIX_BOND=both`，单路径对照为 `FIX_DUP=1 FIX_BOND=primary-only`。

普通诊断入队不等待。队列满时统计未入队的条目，消费端汇总为 `diagnostic.queue_overflow dropped=N`。这是整个进程自上次汇报后的诊断记录数，与网络丢包无关。计数不包含存储介质写入失败的普通日志。退出前来不及写出时不会跨进程保留。

## 0.2.26 弱网回归

使用 bash scripts/test.sh 运行 WeakLinkChecks。每种场景 2000 个确定性帧，间隔 60 毫秒，时延 30 至 150 毫秒。比较干净链路、10% 和 25% 独立丢失、每秒中断 100 毫秒。各组原始帧、丢失和抖动序列一致。智能模式输入为给定的探测丢失率。仅测覆盖层交付，不模拟 ENet 重传或 TCP 拥塞。

本地 ManagedNatFixture 在独立回环网络和临时目录内运行，FIX_PACKETS 支持 Single、Smart、Stable、DualPath 和 Extreme。单路径对照用 FIX_BOND=primary-only，双路径验证用 FIX_BOND=both。额外流量为送入覆盖层队列的副本和校验字节，未计入网络封装。完整构建使用 bash scripts/build-pair.sh /path/to/game。

## 0.2.53 本机会话回归

在 Linux 上设置 `GODOT` 为 Godot 4.5.1 Mono 的绝对路径，`data` 为游戏程序集目录，`stage` 为同一次构建输出的 DLL、JSON 和 PCK 所在目录。完整测试需要本机游戏文件。

```bash
dotnet run --project tests/PackageChecks -c Release -- "$stage"
QUALITY_SYNC=1 bash scripts/test-all.sh full "$data" "$stage/sts2_lan_connect.dll"
```

- 安装包检查读取程序集元数据。即使没有调用任何方法，引用 `System.Diagnostics.Process` 或 `ProcessStartInfo` 也会导致检查失败。该检查只覆盖本地定义的规则，无法预测 Mega Crit 审核结果。
- `QUALITY_SYNC=1` 增加[原生网络质量测试](../tests/EasyTierQualitySyncTests/README.md)，需要 Linux 用户和网络命名空间、iproute2 和 timeout。测试在隔离的回环网络中运行。快速读档测试由脚本分两次启动，以验证重启后不会保留房间码。
- [多实例脚本](../scripts/test-loopback.sh)另需本机测试用中继程序。下面的命令只在隔离的 Linux 网络中运行，脚本会在 dist 下单独构建直连实验 DLL。实验 DLL 和中继程序都不应装入游戏。

```bash
unshare -Urn bash -ec 'ip link set lo up; exec bash scripts/test-loopback.sh "$@"' _ "$data" "$core" "$stage"
```
