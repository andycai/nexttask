#!/usr/bin/env bash
# Everything CI runs, runnable locally. The workflow in .github/workflows/ci.yml calls the same
# commands, so "it passes here" and "it passes in CI" are the same claim, not two.
#
#   ./scripts/ci.sh
#
# Exits non-zero on the first failing step. Benchmarks are included as a correctness check only
# (Bench.Run returns non-zero if its self-check fails); no timing threshold is asserted, because
# timings are machine-specific and a shared CI runner cannot hold a stable number.
set -euo pipefail

cd "$(dirname "$0")/.."

echo "==> [1/3] host tests + NEXTTASK_TASK_TRACKING pass + ENABLE_IL2CPP conditional-compilation path"
./scripts/verify.sh il2cpp

echo
echo "==> [2/3] benchmark self-check (no timing thresholds, exit code only)"
./scripts/bench.sh > /dev/null
echo "bench self-check passed"

echo
echo "==> [3/3] package/release metadata consistency"
./scripts/release-check.sh

echo
echo "CI PASSED"
