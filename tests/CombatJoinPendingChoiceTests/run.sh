#!/usr/bin/env bash
set -euo pipefail
if [[ $# != 3 ]]; then
    echo "Usage: $0 <STS2 data dir> <Godot 4.5.1 mono executable> <disk-backed scratch dir>" >&2
    exit 2
fi
test_dir="$(cd "$(dirname "$0")" && pwd)"
game="$(cd "$1" && pwd)"
godot="$2"
scratch="$3"
mkdir -p "$scratch/data" "$scratch/config"
args=("-p:Sts2DataDir=$game")
if [[ -n "${NUGET_PACKAGES:-}" ]]; then args+=("-p:RestoreSources=$NUGET_PACKAGES"); fi
dotnet build "$test_dir/Probe.csproj" -c Debug "${args[@]}"
ulimit -c 0
if [[ $(uname -s) == Linux ]]; then
    # Needed by Harmony's standalone Godot fixture on Debian; this is not
    # an addition to the shipped mod or its runtime.
    unwind="$(gcc -print-file-name=libgcc_s.so.1)"
    export LD_PRELOAD="$unwind${LD_PRELOAD:+:$LD_PRELOAD}"
fi
FIX_GAME_DATA="$game" XDG_DATA_HOME="$scratch/data" XDG_CONFIG_HOME="$scratch/config" \
    "$godot" --headless --path "$test_dir"
