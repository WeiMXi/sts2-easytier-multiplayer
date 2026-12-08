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

Both scripts stage only the Mod's DLL, manifest and generated PCK into `dist/sts2_lan_connect/` by default; they do not modify the game installation. The game’s assets and DLLs must not be redistributed. For a full EasyTier package, add the platform directory and peers file from the audited release (see the third-party notice at repository root).

Standalone source tests (no game process): `./scripts/test.sh`. To include supported game-assembly serialization tests, pass the installed `data_sts2_…` directory as the first argument, and optionally the staged Mod DLL as the second argument for the combat log, expanded lobby, and Quick SL tests. `EasyTierLifecycleTests` additionally needs local Linux x64 EasyTier core/CLI under its test output directory and a test-only `peers.txt` with exactly `tcp://127.0.0.1:2`. It must not contact public nodes. Use an isolated XDG data dir. Run the game separately with matching versions for live Steam, network and overlay checks.
