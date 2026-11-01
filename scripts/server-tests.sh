#!/usr/bin/env bash
# Manual-build (server) verification for NextTask.
#
#   ./scripts/server-tests.sh          behavior suite + benchmark self-check
#   ./scripts/server-tests.sh full     also the NEXTTASK_TASK_TRACKING pass
#
# What this proves and what it does not: the same Runtime sources compile with NEXTTASK_NETCORE and
# behave under PlayerLoopHelper.InitializeManual()/Pump() with no UnityEngine at all. It is a host
# (.NET) verdict, not a verdict about any particular server framework or deployment.
set -euo pipefail

cd "$(dirname "$0")/.."

PROJECT=src/NextTask.ServerTests

echo "==> manual build: library compiles for net8.0 + netstandard2.1 with no UnityEngine"
dotnet build -c Release src/NextTask.NetCore

echo
echo "==> manual build: behavior suite (deterministic clock, no wall-clock sleeps)"
dotnet run -c Release --project "$PROJECT"

echo
echo "==> manual build: benchmark self-check (zero-allocation budget, exit code only)"
dotnet run -c Release --project "$PROJECT" -- bench > /dev/null
echo "bench self-check passed"

if [[ "${1:-}" == "sample" || "${1:-}" == "full" ]]; then
  echo
  echo "==> manual build: trial server (200 sessions, 3 s) - world-thread, hop, ticker, allocation checks"
  dotnet run -c Release --project src/NextTask.ServerSample -- 3 200
fi

if [[ "${1:-}" == "full" ]]; then
  echo
  echo "==> manual build: behavior suite with NEXTTASK_TASK_TRACKING (tracker assertions are real here)"
  dotnet run -c Release --project "$PROJECT" -p:ServerTracking=true
fi
