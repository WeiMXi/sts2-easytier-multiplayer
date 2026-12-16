#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet run --project tests/PackageChecks -c Release
dotnet run --project tests/LiveRejoinAdmissionTests -c Release
dotnet run --project tests/ResumeOriginalSeatTests -c Release
for project in EasyTierHudTests EasyTierLifecycleTests EasyTierInviteTests EasyTierPeerCatalogTests LanPlayerProfileTests EasyTierRunRecoveryTests SteamBackupTests RunNetworkAwardsTests; do
    dotnet run --project "tests/$project" -c Release
done
if [[ -n "${1:-}" ]]; then
    data="$(cd "$1" && pwd)"
    for project in EasyTierInviteGameWireTests LanPlayerProfileGameWireTests LanLargeRoomScalingTests InPlaceReloadWireTests; do
        dotnet build "tests/$project" -c Release "-p:Sts2DataDir=$data"
        assembly="$project"; if [[ -f "tests/$project/Test.csproj" ]]; then assembly=Test; fi
        dotnet "tests/$project/bin/Release/net9.0/$assembly.dll" "$data"
    done
    if [[ -n "${2:-}" ]]; then
        mod="$(realpath "$2")"
        dotnet run --project tests/EasyTierRecoveryNativeTests -c Release -- "$data" "$mod"
        for project in LanExpandedLobbyTests LanQuickReloadTests LanCombatLogTests EasyTierPlayerNameBridgeTests CombatJoinReplayWireTests RunNetworkAwardsWireTests; do
            dotnet build "tests/$project" -c Release "-p:Sts2DataDir=$data"
            assembly="$project"; if [[ -f "tests/$project/Test.csproj" ]]; then assembly=Test; fi
            dotnet "tests/$project/bin/Release/net9.0/$assembly.dll" "$data" "$mod"
            if [[ $project == LanQuickReloadTests ]]; then
                # A second runtime independently checks that no room survived restart.
                timeout 15 dotnet "tests/$project/bin/Release/net9.0/$assembly.dll" "$data" "$mod" --read-rooms
            fi
        done
    fi
fi
