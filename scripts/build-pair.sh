#!/usr/bin/env bash
# Build only committed snapshots. No installation, network tests or publication.
set -euo pipefail
cd "$(dirname "$0")/.."
mode=${1:?Usage: bash scripts/build-pair.sh --portable OR /absolute/game/path [data-dir]}
version=$(python3 -c 'import json; print(json.load(open("sts2-lan-connect/sts2_lan_connect.json"))["version"])')
a=$(git rev-parse --verify "${MANAGED_REF:-managed/$version}^{commit}")
b=$(git rev-parse --verify "${WORKSHOP_REF:-workshop/$version}^{commit}")
git diff --name-only "$a" "$b" -- sts2-lan-connect tests/PackageChecks scripts/build.sh scripts/build-pair.sh |
while read -r file; do
    case "$file" in
        sts2-lan-connect/sts2_lan_connect.json|sts2-lan-connect/tools/build_pck.gd) ;;
        sts2-lan-connect/Scripts/*.cs)
            case "${file#sts2-lan-connect/Scripts/}" in
                EasyTierDiagnostics.cs|EasyTierFriendRoomBrowser.cs|EasyTierHealth.cs|EasyTierNativeDiagnostics.cs|EasyTierNodeSettings.cs|EasyTierPeerCatalog.cs|EasyTierResumeSeats.cs|EasyTierRoomStore.cs|EasyTierSession.cs|Entry.cs|LanConnectConfig.cs|LanConnectRuntimeMonitor.cs|Patches.MultiplayerSubmenu.cs|RoomCodeEnvelope.cs|WorkshopStorage.cs) ;;
                *) echo "Unexpected channel drift: $file" >&2; exit 1 ;;
            esac ;;
        *) echo "Unexpected channel drift: $file" >&2; exit 1 ;;
    esac
done
if [[ $mode != --portable ]]; then
    game=$(realpath "$mode")
    data=$(realpath "${2:-$game/data_sts2_linuxbsd_x86_64}")
    test -f "$data/sts2.dll"
fi
mkdir -p dist
out=$(mktemp -d "$PWD/dist/pair-$version-XXXXXXXX")
echo "$out"
for channel in managed workshop; do
    sha=$a
    if [[ $channel == workshop ]]; then sha=$b; fi
    echo "$channel $version $sha" | tee -a "$out/commits.txt"
    src=$out/$channel/source
    mkdir -p "$src"
    git archive "$sha" | tar -x -C "$src"
    (
        cd "$src"
        python3 - "$version" "$channel" <<'VERIFY'
import json, sys, pathlib
root = pathlib.Path('sts2-lan-connect')
manifest = json.loads((root/'sts2_lan_connect.json').read_text())
if manifest['version'] != sys.argv[1] or (root/'Scripts/WorkshopStorage.cs').exists() != (sys.argv[2]=='workshop'):
    sys.exit("Wrong channel or version")
VERIFY
        if [[ $mode == --portable ]]; then
            bash scripts/test.sh
        else
            stage=$out/$channel/content
            bash scripts/build.sh "$game" "$stage" "$sha"
            LC_ALL=C grep -aFq "$version+$sha" "$stage/sts2_lan_connect.dll" || {
                echo "Unexpected DLL revision for $channel" >&2
                exit 1
            }
            dotnet run --project tests/PackageChecks -c Release -- "$stage"
            bash scripts/test.sh "$data" "$stage/sts2_lan_connect.dll"
            (cd "$out/$channel"; sha256sum -c *.zip.sha256)
        fi
    )
done
if [[ $mode != --portable ]]; then
    mkdir "$out/packages"
    cp "$out"/{managed,workshop}/*.zip "$out/packages/"
    (cd "$out/packages"; sha256sum *.zip >SHA256SUMS)
fi
echo "PASS pair $out"
