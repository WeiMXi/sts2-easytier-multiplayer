#!/usr/bin/env bash
# One committed snapshot, one build, two installation layouts.
set -euo pipefail
cd "$(dirname "$0")/.."
mode=${1:?Usage: bash scripts/build-pair.sh --portable OR /absolute/game/path [data-dir]}
if [[ $mode == --portable ]]; then
    exec bash scripts/test.sh
fi
game=$(realpath "$mode")
data=$(realpath "${2:-$game/data_sts2_linuxbsd_x86_64}")
test -f "$data/sts2.dll"
sha=$(git rev-parse --verify HEAD)
mkdir -p dist
out=$(mktemp -d "$PWD/dist/release-XXXXXXXX")
echo "$out"
mkdir "$out/source"
git archive "$sha" | tar -x -C "$out/source"
cd "$out/source"
stage="$out/content"
bash scripts/build.sh "$game" "$stage" "$sha"
dotnet run --project tests/PackageChecks -c Release -- "$stage"
bash scripts/test-all.sh full "$data" "$stage/sts2_lan_connect.dll"
cd "$out"
sha256sum -c *.zip.sha256
mkdir packages
cp *.zip packages/
(cd packages; sha256sum *.zip >SHA256SUMS)
echo "PASS unified release $out/packages"
