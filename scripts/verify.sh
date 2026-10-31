#!/usr/bin/env bash
# Re-runnable verification for NextTask. Every step must fail the script on error.
#
#   ./scripts/verify.sh            host tests: shipping flags + the NEXTTASK_TASK_TRACKING pass
#   ./scripts/verify.sh il2cpp     + the ENABLE_IL2CPP conditional-compilation path
#   ./scripts/verify.sh full       same as il2cpp (both optional passes)
#
# The IL2CPP step only proves the conditional-compilation branches compile and behave in the
# host runtime. It is NOT an IL2CPP/HybridCLR runtime verification; see docs/COMPATIBILITY.md.
#
# The tracking pass exists because TaskTracker.TrackActiveTask is [Conditional("UNITY_EDITOR")]:
# in the default host build every "the tracker is empty" assertion is compiled away and passes
# without measuring anything. Defining NEXTTASK_TASK_TRACKING puts the tracker back and makes those
# assertions falsifiable (proven by temporarily breaking RemoveTracking: 4 assertions go red).
# It runs as its own pass because the tracker allocates per task by design, which would invalidate
# the zero-allocation assertions the default pass owns.
set -euo pipefail

cd "$(dirname "$0")/.."

HOST_PROJECT=src/NextTask.NetCoreTests

echo "==> host tests (dotnet run -c Release --project $HOST_PROJECT)"
dotnet run -c Release --project "$HOST_PROJECT"

echo
echo "==> uninitialized player-loop probe (separate process)"
dotnet run -c Release --project "$HOST_PROJECT" -- uninit

echo
echo "==> loop-repair probe (separate process: no runner state may survive a rejected loop)"
dotnet run -c Release --project "$HOST_PROJECT" -- looprepair

echo
echo "==> race-uninitialized probe (separate process: failed Timeout returns its rented promise)"
dotnet run -c Release --project "$HOST_PROJECT" -p:DefineConstants=NEXTTASK_TASK_TRACKING -- raceuninit

echo
echo "==> host tests with NEXTTASK_TASK_TRACKING defined (tracker assertions are real here)"
dotnet run -c Release --project "$HOST_PROJECT" -p:DefineConstants=NEXTTASK_TASK_TRACKING

echo
echo "==> host tests with NEXTTASK_TESTING defined (deterministic publish-ordering seam)"
dotnet run -c Release --project "$HOST_PROJECT" -p:DefineConstants=NEXTTASK_TESTING

if [[ "${1:-}" == "il2cpp" || "${1:-}" == "full" ]]; then
  echo
  echo "==> host tests with ENABLE_IL2CPP defined"
  dotnet run -c Release --project "$HOST_PROJECT" -p:DefineConstants=ENABLE_IL2CPP
fi
