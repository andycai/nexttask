#!/usr/bin/env bash
# Re-runnable host benchmarks for NextTask.
#
#   ./scripts/bench.sh            run the benchmark set
#   ./scripts/bench.sh > a.txt    capture a baseline, then re-run after the change and diff
#
# Numbers are only comparable within the same machine and the same run conditions
# (Release, TieredCompilation disabled, workstation GC).
set -euo pipefail

cd "$(dirname "$0")/.."

dotnet run -c Release --project src/NextTask.NetCoreTests -- bench
