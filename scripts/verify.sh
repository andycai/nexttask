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
WORK="$(mktemp -d "${TMPDIR:-/tmp}/nexttask-verify.XXXXXX")"
trap 'rm -rf "$WORK"' EXIT

# The host tests compile with NEXTTASK_NETCORE, so they can never see a UnityEngine reference that
# leaked into a shared code path — server-tests.sh full can. Build that target here as well, or a
# Unity-only type planted in NextTask.Delay.cs passes this script and only fails in ci.sh step 3.
echo "==> Unity-free library target (NEXTTASK_NETCORE must compile without UnityEngine)"
dotnet build -c Release src/NextTask.NetCore

echo
echo "==> host tests (dotnet run -c Release --project $HOST_PROJECT)"
dotnet run -c Release --project "$HOST_PROJECT"

# The seam must not exist in a shipping build: this run built without NEXTTASK_TESTING, so a
# metadata hit in its assembly means the #if leaked. This must run before the define pass, which
# rebuilds the same assembly with the seam compiled in.
SEAM_ASSEMBLY="$HOST_PROJECT/bin/Release/net8.0/NextTask.NetCoreTests.dll"
if [[ -f "$SEAM_ASSEMBLY" ]] && command -v strings >/dev/null; then
  if strings "$SEAM_ASSEMBLY" | grep -q "NextTaskCoroutineSeam"; then
    echo "FAIL  the plain build contains the NEXTTASK_TESTING seam ($SEAM_ASSEMBLY)" >&2
    exit 1
  fi
fi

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
dotnet run -c Release --project "$HOST_PROJECT" -p:DefineConstants=NEXTTASK_TASK_TRACKING | tee "$WORK/tracking.log"

# The tracking pass is only worth running if the define actually took effect. If it silently did not
# (a csproj that appends its own DefineConstants, a flag typo, a build cache hit), every tracker
# assertion is compiled out again and this pass proves nothing while still printing ALL TESTS PASSED.
# These two lines are printed only in a build where the tracker is compiled in.
for marker in "PASS  positive control: creating a source registers a tracker entry" \
              "PASS  positive control: consuming drains its own entry"; do
  if ! grep -q "^$marker" "$WORK/tracking.log"; then
    echo "FAIL  the NEXTTASK_TASK_TRACKING pass did not compile the tracker in (missing: $marker)" >&2
    echo "      every tracker assertion in this pass is vacuous without it." >&2
    exit 1
  fi
done

echo
echo "==> host tests with NEXTTASK_TESTING defined (deterministic publish-ordering seam)"
SEAM_LOG="$WORK/nexttask-testing.log"
dotnet run -c Release --project "$HOST_PROJECT" -p:DefineConstants=NEXTTASK_TESTING | tee "$SEAM_LOG"

# Same trap as the tracking pass: if the define silently did not take effect, the seam tests are not
# compiled at all and this pass prints ALL TESTS PASSED while proving nothing about the race.
for marker in "PASS  ToCoroutine: a stalled stop lets the continuation take its fault back" \
              "PASS  ToCoroutine: a throwing hook is counted, not silently ignored"; do
  if ! grep -q "$marker" "$SEAM_LOG"; then
    echo "FAIL  the NEXTTASK_TESTING pass did not compile the race seam in (missing: $marker)" >&2
    exit 1
  fi
done

if [[ "${1:-}" == "il2cpp" || "${1:-}" == "full" ]]; then
  echo
  echo "==> host tests with ENABLE_IL2CPP defined"
  dotnet run -c Release --project "$HOST_PROJECT" -p:DefineConstants=ENABLE_IL2CPP

  # ENABLE_IL2CPP and NEXTTASK_TASK_TRACKING in one pass on purpose: DefineConstants replaces rather
  # than appends, so the plain ENABLE_IL2CPP pass above runs with the tracker compiled out and every
  # "the instance went back to its pool" assertion in it is vacuous. This is the pass that can see a
  # leaked runner in the IL2CPP branch.
  # The semicolon has to be escaped as %3B: MSBuild splits a -p: value on ';' and rejects the second
  # half as an unknown switch (MSB1006), so a plain quoted "A;B" does not work here.
  echo
  echo "==> host tests with ENABLE_IL2CPP + NEXTTASK_TASK_TRACKING (the IL2CPP branch with real assertions)"
  dotnet run -c Release --project "$HOST_PROJECT" -p:DefineConstants=ENABLE_IL2CPP%3BNEXTTASK_TASK_TRACKING

  # Separate process: the probe drops the timing the IL2CPP deferral targets, which no other test in
  # the same process may observe.
  echo
  echo "==> IL2CPP deferred-return probe (separate process)"
  dotnet run -c Release --project "$HOST_PROJECT" -p:DefineConstants=ENABLE_IL2CPP -- il2cppdefer
fi
