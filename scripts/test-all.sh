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
            if [[ ${QUALITY_SYNC:-0} == 1 ]]; then
                bash tests/EasyTierQualitySyncTests/run.sh "$data" "$dll"
            fi
            stress 0
            if [[ -n ${GODOT:-} ]]; then
                scratch=$(mktemp -d "$PWD/dist/choice-XXXXXXXX")
                bash tests/CombatJoinPendingChoiceTests/run.sh "$data" "$GODOT" "$scratch"
            else
                echo 'SKIP Godot choice fixture (GODOT unset)'
            fi ;;
        *) echo 'Usage: test-all.sh quick|stress|overnight|full [data dll]' >&2; exit 2 ;;
    esac
}
run "$@" | tee "$log"
