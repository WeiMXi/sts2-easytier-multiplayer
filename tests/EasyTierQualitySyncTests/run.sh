#!/usr/bin/env bash
set -euo pipefail
fixture=$(cd "$(dirname "$0")" && pwd)
export QUALITY_GAME QUALITY_MOD QUALITY_GAME_PCK
QUALITY_GAME=$(realpath "$1")
QUALITY_MOD=$(realpath "$2")
QUALITY_GAME_PCK=$(realpath "${3:-$QUALITY_GAME/../SlayTheSpire2.pck}")
export QUALITY_MOD_PCK="${QUALITY_MOD%.dll}.pck"
for file in "$QUALITY_GAME/sts2.dll" "$QUALITY_MOD" "$QUALITY_GAME_PCK" "$QUALITY_MOD_PCK"; do
    [[ -f $file ]] || { echo "Missing $file" >&2; exit 1; }
done
mkdir -p "$fixture/../../dist"
scratch=$(mktemp -d "$fixture/../../dist/quality-XXXXXXXX")
export XDG_DATA_HOME="$scratch/data" XDG_CONFIG_HOME="$scratch/config"
dotnet build "$fixture/Probe.csproj" -c Debug "-p:Sts2DataDir=$QUALITY_GAME"
ulimit -c 0
# Only the loopback device is available to the two native ENet hosts.
unshare -Urn bash -ec 'ip link set lo up; exec timeout 60 "$1" --headless --path "$2"' _ "${GODOT:?Set GODOT to Godot Mono}" "$fixture" 2>&1 | tee "$scratch/quality.log"
grep -q '^PASS stopped transport no longer exposes its HUD endpoint' "$scratch/quality.log"
