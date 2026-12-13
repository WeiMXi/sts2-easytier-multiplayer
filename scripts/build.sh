#!/usr/bin/env bash
set -euo pipefail
game=${1:?Usage: GODOT=godot ./scripts/build.sh /absolute/game/directory [output]}
root="$(cd "$(dirname "$0")/.." && pwd)"
stage="${2:-$root/dist/sts2_lan_connect}"
mkdir -p "$stage"
stage="$(cd "$stage" && pwd)"
cd "$root"
revision=()
if [[ -n ${3:-} ]]; then
    revision=("-p:SourceRevisionId=$3" "-p:EnableSourceControlManagerQueries=false")
fi
dotnet build sts2-lan-connect/sts2_lan_connect.csproj -c Release "-p:Sts2Root=$game" "-p:Sts2ModsDir=$stage" "-p:PathMap=$root=/_/src" "${revision[@]}"
"${GODOT:-godot}" --headless --path "$root/sts2-lan-connect" --script res://tools/build_pck.gd
cp sts2-lan-connect/sts2_lan_connect.json sts2-lan-connect/build/sts2_lan_connect.pck "$stage/"
printf 'Built %s\n' "$stage"
