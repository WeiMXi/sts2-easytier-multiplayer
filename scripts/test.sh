#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet run --project tests/PackageChecks -c Release
for project in EasyTierHudTests EasyTierLifecycleTests EasyTierInviteTests EasyTierPeerCatalogTests LanPlayerProfileTests EasyTierRunRecoveryTests; do
    dotnet run --project "tests/$project" -c Release
done
if [[ -n "${1:-}" ]]; then
    data="$(cd "$1" && pwd)"
    for project in EasyTierInviteGameWireTests LanPlayerProfileGameWireTests LanLargeRoomScalingTests; do
        dotnet build "tests/$project" -c Release "-p:Sts2DataDir=$data"
        dotnet "tests/$project/bin/Release/net9.0/$project.dll" "$data"
    done
    if [[ -n "${2:-}" ]]; then
        mod="$(realpath "$2")"
        dotnet run --project tests/EasyTierRecoveryNativeTests -c Release -- "$data" "$mod"
        for project in LanExpandedLobbyTests LanQuickReloadTests LanCombatLogTests EasyTierPlayerNameBridgeTests; do
            dotnet build "tests/$project" -c Release "-p:Sts2DataDir=$data"
            dotnet "tests/$project/bin/Release/net9.0/$project.dll" "$data" "$mod"
        done
    fi
fi
