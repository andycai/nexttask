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

echo "==> [1/4] host tests + NEXTTASK_TASK_TRACKING pass + ENABLE_IL2CPP conditional-compilation path"
./scripts/verify.sh il2cpp

echo
echo "==> [2/4] benchmark self-check (no timing thresholds, exit code only)"
./scripts/bench.sh > /dev/null
echo "bench self-check passed"

echo
echo "==> [3/4] manual build (server): Unity-free compile + behavior suite + allocation budget"
./scripts/server-tests.sh full

echo
echo "==> [4/4] package/release metadata consistency"
./scripts/release-check.sh

echo
echo "CI PASSED"
