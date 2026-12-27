#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
mode=${1:-quick}
out=${REPORT_DIR:-dist/reports}
mkdir -p dist
mkdir -p "$out"
log=$(mktemp "$out/$mode-XXXXXXXX.log")
echo "Report $log"
stress() {
    dotnet run --project tests/EasyTierLifecycleTests -c Release -- --stress "${SEED:-251}" "$1"
}
run() {
    case "$mode" in
        quick)
            dotnet run --project tests/LiveRejoinAdmissionTests -c Release
            stress 0 ;;
        stress|overnight)
            duration=0
            if [[ $mode == overnight ]]; then duration=28800; fi
            seconds=${SECONDS_TO_RUN:-$duration}
            [[ $seconds =~ ^[0-9]+$ ]] || exit 2
            stress "$seconds" ;;
        full)
            data=$(realpath "${2:?provide game data directory}")
            dll=$(realpath "${3:?provide matching release DLL}")
            bash scripts/test.sh "$data" "$dll"
            stress 0
            if [[ -n ${GODOT:-} ]]; then
                scratch=$(mktemp -d "$PWD/dist/choice-XXXXXXXX")
                bash tests/CombatJoinPendingChoiceTests/run.sh "$data" "$GODOT" "$scratch"
                dotnet build tests/RuntimeUiFixture/Probe.csproj -c Debug
                XDG_DATA_HOME="$scratch/data" XDG_CONFIG_HOME="$scratch/config" \
                    "$GODOT" --headless --path tests/RuntimeUiFixture --max-fps 120
            else
                echo 'SKIP Godot choice and UI fixtures (GODOT unset)'
            fi ;;
        *) echo 'Usage: test-all.sh quick|stress|overnight|full [data dll]' >&2; exit 2 ;;
    esac
}
run "$@" | tee "$log"
