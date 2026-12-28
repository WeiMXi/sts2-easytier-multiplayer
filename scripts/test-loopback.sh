#!/usr/bin/env bash
# Run in an isolated project copy. Never install a lab DLL into the game.
set -euo pipefail
cd "$(dirname "$0")/.."
data=$(realpath "${1:?pass game data directory}")
core=$(realpath "${2:?pass local EasyTier core executable}")
release=$(realpath "${3:?pass built mod directory}")
godot=$(realpath "${GODOT:?set GODOT to Godot .NET executable}")
mkdir -p dist/.qa
lab=$(mktemp -d "$PWD/dist/.qa/test-XXXXXX")
mkdir -p "$lab/probe" "$lab/dll"
cp tests/ManagedNatFixture/run_fixture.py "$lab"
cp tests/ManagedNatFixture/probe/*.* "$lab/probe"
dotnet build "$lab/probe/Probe.csproj" -p:Sts2DataDir="$data"
dotnet build sts2-lan-connect/sts2_lan_connect.csproj -c Debug -p:Sts2Root="$data/.." -p:Sts2ModsDir="$lab/dll" -p:EnableDirectLab=true
cd "$lab"
ulimit -c 0
export TOKIO_WORKER_THREADS=2
unset FIX_EXTERNAL FIX_DLL_PATH
run_fixture() {
    echo "=== $1 ==="
    LD_PRELOAD=libgcc_s.so.1 python3 run_fixture.py "$godot" "$core" "$data" "$data/../SlayTheSpire2.pck" "$release/sts2_lan_connect.pck" >"$1.log" 2>&1 ||
        { echo "Fixture failed, see $lab/$1.log"; return 1; }
    grep -E '^(EXIT|host PASS |guest PASS |STUN_ROLE_COUNT|FAULT|host ERROR|guest ERROR)' "$1.log"
    grep -Exq 'EXIT( 0){2,}' "$1.log"
}
FIX_DLL_PATH="$release/sts2_lan_connect.dll" FIX_INPLACE=1 FIX_BOND=steam-backup run_fixture quick-sl
FIX_DLL_PATH="$release/sts2_lan_connect.dll" FIX_HEALTH=1 FIX_DUP=1 FIX_BOND=both run_fixture ui
FIX_DLL_PATH="$release/sts2_lan_connect.dll" FIX_BOND=auto run_fixture auto
FIX_DLL_PATH="$release/sts2_lan_connect.dll" FIX_MONITOR_EXIT=1 run_fixture monitor-exit
FIX_DLL_PATH="$release/sts2_lan_connect.dll" FIX_CHARACTER_ASSIGNMENT=1 run_fixture assignment
FIX_DLL_PATH="$release/sts2_lan_connect.dll" FIX_ADDRESS=1 run_fixture address
FIX_DLL_PATH="$release/sts2_lan_connect.dll" FIX_MANY=1 run_fixture six
FIX_DLL_PATH="$release/sts2_lan_connect.dll" FIX_FAULT=restart run_fixture restart
FIX_DLL_PATH="$release/sts2_lan_connect.dll" FIX_FAULT=silent run_fixture silent
FIX_RETRY=1 FIX_DUP=1 FIX_ONE_NODE=1 FIX_BOND=managed-direct run_fixture direct
FIX_BOND=last-only run_fixture last
FIX_BOND=all FIX_DUP=1 run_fixture all
