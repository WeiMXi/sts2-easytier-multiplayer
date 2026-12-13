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

## 0.2.20 自动检查与打包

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
