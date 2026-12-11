#!/usr/bin/env bash
# Whole-chain parity run against real UniTask, inside the real player loop.
#
#   UNITASK_PACKAGE=/path/to/UniTask ./scripts/parity-bench.sh
#
# 200k tasks per library per round, 7 rounds plus a warmup round: 1.4M tasks each, all alive at the
# same time and each awaiting one frame. Both libraries run in the same editor session and the order
# alternates per round, so frame rate or GC state that only helps the second batch lands on both.
#
# Why this is a script and not a committed test: it needs UniTask installed, and NextTask does not
# ship a dependency on it. The package and the bench assembly are copied in, run, and removed again;
# the tree is restored via a trap even when the editor fails.
#
# The output is the PARITY lines:
#   PARITY <round> NextTask <wall ms> <cpu ms> <live-heap B/task> <frames>
#                 UniTask   <wall ms> <cpu ms> <live-heap B/task> <frames>
# Wall clock on a loaded machine is noise (this repo's bench.sh gates on load for that reason);
# compare the CPU column, which is why it is printed. The live-heap delta is allocation the batch
# produced and had not collected yet (a GC inside a batch would lower it).
set -euo pipefail

cd "$(dirname "$0")/.."
ROOT="$PWD"
PROJECT="$ROOT/src/NextTask"
UNITY="${UNITY:-/Applications/Unity/Unity.app/Contents/MacOS/Unity}"
UNITASK_PACKAGE="${UNITASK_PACKAGE:-$HOME/Workspace/github/unity/UniTask/src/UniTask/Assets/Plugins/UniTask}"
PACKAGE_COPY="$PROJECT/Packages/com.cysharp.unitask"
BENCH_DIR="$PROJECT/Assets/ParityBench"
RESULTS_DIR="${RESULTS_DIR:-$(mktemp -d "${TMPDIR:-/tmp}/nexttask-parity.XXXXXX")}"
LOCKFILE="$PROJECT/Packages/packages-lock.json"

if [[ ! -d "$UNITASK_PACKAGE" ]]; then
  echo "UniTask package not found at: $UNITASK_PACKAGE" >&2
  echo "Set UNITASK_PACKAGE=/path/to/UniTask (the folder that contains Runtime/UniTask.asmdef)" >&2
  exit 2
fi
if [[ ! -x "$UNITY" ]]; then
  echo "Unity editor not found at: $UNITY" >&2
  exit 2
fi
if [[ -e "$PACKAGE_COPY" || -e "$BENCH_DIR" ]]; then
  echo "Refusing to run: $PACKAGE_COPY or $BENCH_DIR already exists (left over from a failed run?)" >&2
  exit 2
fi
if [[ -n "$(git status --porcelain)" ]]; then
  echo "WARN parity-bench: working tree differs from HEAD — the baseline is not a commit" >&2
fi

cleanup() {
  rm -rf "$PACKAGE_COPY" "$BENCH_DIR" "$BENCH_DIR.meta"
  # Resolving the embedded package makes Unity rewrite the lock file. Put the committed one back so
  # a run does not leave a dirty tree behind; an editor failure must not skip this either.
  if [[ -n "${LOCK_BACKUP:-}" && -f "$LOCK_BACKUP" ]]; then
    cp "$LOCK_BACKUP" "$LOCKFILE"
  fi
}
trap cleanup EXIT

if [[ -f "$LOCKFILE" ]]; then
  LOCK_BACKUP="$RESULTS_DIR/packages-lock.json.orig"
  cp "$LOCKFILE" "$LOCK_BACKUP"
fi

cp -R "$UNITASK_PACKAGE" "$PACKAGE_COPY"
mkdir -p "$BENCH_DIR"
cat > "$BENCH_DIR/ParityBench.asmdef" <<'ASMDEF'
{
    "name": "ParityBench",
    "rootNamespace": "",
    "references": [
        "NextTask.Runtime",
        "UniTask",
        "UnityEngine.TestRunner",
        "UnityEditor.TestRunner"
    ],
    "includePlatforms": [],
    "excludePlatforms": [],
    "allowUnsafeCode": false,
    "overrideReferences": true,
    "precompiledReferences": [
        "nunit.framework.dll"
    ],
    "autoReferenced": false,
    "defineConstraints": [
        "UNITY_INCLUDE_TESTS"
    ],
    "versionDefines": [],
    "noEngineReferences": false
}
ASMDEF
cat > "$BENCH_DIR/ParityBenchTests.cs" <<'BENCH'
using System;
using System.Collections;
using System.Diagnostics;
using System.Threading;
using Cysharp.Threading.Tasks;
using Next.Tasks;
using NUnit.Framework;
using UnityEngine.TestTools;

public class ParityBenchTests
{
    const int Batch = 200_000;
    const int Rounds = 7;

    static int nextTaskLeft;
    static int uniTaskLeft;

    static async NextTaskVoid NextTaskOne()
    {
        await NextTask.DelayFrame(1);
        nextTaskLeft--;
    }

    static async UniTaskVoid UniTaskOne()
    {
        await UniTask.DelayFrame(1);
        uniTaskLeft--;
    }

    static IEnumerator RunBatch(bool nextTask, int count, Action<string> report)
    {
        GC.Collect();
        long before = GC.GetTotalMemory(false);
        var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
        var sw = Stopwatch.StartNew();
        if (nextTask)
        {
            nextTaskLeft = count;
            for (int i = 0; i < count; i++) NextTaskOne().Forget();
        }
        else
        {
            uniTaskLeft = count;
            for (int i = 0; i < count; i++) UniTaskOne().Forget();
        }

        yield return null;
        int frames = 0;
        while ((nextTask ? Volatile.Read(ref nextTaskLeft) : Volatile.Read(ref uniTaskLeft)) != 0)
        {
            if (++frames > 300) Assert.Fail($"{nextTask}: batch of {count} did not complete in 300 frames");
            yield return null;
        }

        sw.Stop();
        var cpu = Process.GetCurrentProcess().TotalProcessorTime - cpuBefore;
        long bytes = GC.GetTotalMemory(false) - before;
        report($"{sw.Elapsed.TotalMilliseconds:F1}\t{cpu.TotalMilliseconds:F1}\t{(double)bytes / count:F2}\t{frames}");
    }

    [UnityTest]
    public IEnumerator WholeChainParity()
    {
        yield return RunBatch(true, 10_000, _ => { });
        yield return RunBatch(false, 10_000, _ => { });

        for (int round = 0; round < Rounds; round++)
        {
            string next = null;
            string uni = null;
            if (round % 2 == 0)
            {
                yield return RunBatch(true, Batch, s => next = s);
                yield return RunBatch(false, Batch, s => uni = s);
            }
            else
            {
                yield return RunBatch(false, Batch, s => uni = s);
                yield return RunBatch(true, Batch, s => next = s);
            }

            UnityEngine.Debug.Log($"PARITY\t{round}\tNextTask\t{next}\tUniTask\t{uni}");
            GC.Collect();
            yield return null;
        }
    }
}
BENCH

"$UNITY" -batchmode -nographics -projectPath "$PROJECT" \
  -runTests -testPlatform PlayMode -assemblyNames ParityBench \
  -testResults "$RESULTS_DIR/parity.xml" -logFile "$RESULTS_DIR/parity.log" || true

echo "results: $RESULTS_DIR"
if ! grep -q '^PARITY' "$RESULTS_DIR/parity.log"; then
  echo "no PARITY rows: the batch did not complete (compile error or a failing assertion)" >&2
  grep -E "error CS|Assert.Fail|did not complete" "$RESULTS_DIR/parity.log" | head -20 >&2 || true
  exit 1
fi
grep '^PARITY' "$RESULTS_DIR/parity.log"
