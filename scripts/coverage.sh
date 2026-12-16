#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p dist/coverage
if [[ ${1:-} == --run ]]; then
    bash scripts/test.sh
    dotnet run --project tests/EasyTierLifecycleTests -c Release --no-build -- --stress 251 0
    touch dist/coverage/completed
    exit
fi
rm -f dist/coverage/completed
dotnet-coverage collect -f cobertura -o dist/coverage/results.xml bash scripts/coverage.sh --run
test -f dist/coverage/completed
python3 scripts/coverage-report.py dist/coverage/results.xml
