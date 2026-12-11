#!/usr/bin/env bash
# Attribution probe for the whole-chain gap against UniTask (see
# .mozi/reports/2026-12-12-attribution-profile.md): per-phase CPU and allocation for spawn and resume,
# split into the runner path (Yield) and the delay path (DelayFrame/NextFrame).
#
#   PROF_N=200000 UNITASK_PACKAGE=/path/to/UniTask ./scripts/prof-bench.sh
#
# Like parity-bench.sh it copies UniTask in, runs a PlayMode batch, and restores the tree via a trap.
# Compare within a pass only: pass 0 is JIT/GC warm-up, and per-variant CPU varies ~25% between passes.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PROJECT="$ROOT/src/NextTask"
UNITY="${UNITY:-/Applications/Unity/Unity.app/Contents/MacOS/Unity}"
UNITASK_PACKAGE="${UNITASK_PACKAGE:-$HOME/Workspace/github/unity/UniTask/src/UniTask/Assets/Plugins/UniTask}"
PACKAGE_COPY="$PROJECT/Packages/com.cysharp.unitask"
BENCH_DIR="$PROJECT/Assets/ProfBench"
RESULTS_DIR="${RESULTS_DIR:-$(mktemp -d "${TMPDIR:-/tmp}/nexttask-prof.XXXXXX")}"
LOCKFILE="$PROJECT/Packages/packages-lock.json"

[[ -d "$UNITASK_PACKAGE" ]] || { echo "no UniTask at $UNITASK_PACKAGE" >&2; exit 2; }
[[ ! -e "$PACKAGE_COPY" && ! -e "$BENCH_DIR" ]] || { echo "leftover from a failed run" >&2; exit 2; }

cleanup() {
  rm -rf "$PACKAGE_COPY" "$BENCH_DIR" "$BENCH_DIR.meta"
  [[ -n "${LOCK_BACKUP:-}" && -f "$LOCK_BACKUP" ]] && cp "$LOCK_BACKUP" "$LOCKFILE"
}
trap cleanup EXIT
[[ -f "$LOCKFILE" ]] && { LOCK_BACKUP="$RESULTS_DIR/packages-lock.json.orig"; cp "$LOCKFILE" "$LOCK_BACKUP"; }

cp -R "$UNITASK_PACKAGE" "$PACKAGE_COPY"
mkdir -p "$BENCH_DIR"
cat > "$BENCH_DIR/ProfBench.asmdef" <<'ASMDEF'
{
    "name": "ProfBench",
    "rootNamespace": "",
    "references": ["NextTask.Runtime", "UniTask", "UnityEngine.TestRunner", "UnityEditor.TestRunner"],
    "includePlatforms": [], "excludePlatforms": [], "allowUnsafeCode": false,
    "overrideReferences": true, "precompiledReferences": ["nunit.framework.dll"],
    "autoReferenced": false, "defineConstraints": ["UNITY_INCLUDE_TESTS"],
    "versionDefines": [], "noEngineReferences": false
}
ASMDEF
cat > "$BENCH_DIR/ProfBenchTests.cs" <<'BENCH'
using System;
using System.Collections;
using System.Diagnostics;
using System.Threading;
using Cysharp.Threading.Tasks;
using Next.Tasks;
using NUnit.Framework;
using UnityEngine.TestTools;

public class ProfBenchTests
{
    static readonly int N = int.Parse(Environment.GetEnvironmentVariable("PROF_N") ?? "200000");
    const int IdleFrames = 30;
    const int Cap = 200;

    static int left;

    static double Cpu() => Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds;

    // Returns per-frame idle CPU, so each phase can subtract the editor's own frame cost.
    static IEnumerator MeasureIdle(Action<string> report)
    {
        GC.Collect();
        yield return null;
        double t0 = Cpu();
        for (int i = 0; i < IdleFrames; i++) yield return null;
        double ms = Cpu() - t0;
        report($"idle_frame_ms\t{ms / IdleFrames:F3}");
    }

    static IEnumerator Phase(string name, Action spawn, Func<int> remaining, Action<string> report)
    {
        GC.Collect();
        yield return null;
        int gen0 = GC.CollectionCount(0);
        long mem0 = GC.GetTotalMemory(false);
        double c0 = Cpu();

        spawn();
        double c1 = Cpu();                 // synchronous spawn only
        long mem1 = GC.GetTotalMemory(false);

        int frames = 0;
        while (remaining() > 0 && frames < Cap) { frames++; yield return null; }
        if (remaining() > 0) Assert.Fail($"{name}: not drained in {Cap} frames (left={remaining()})");

        double c2 = Cpu();
        long mem2 = GC.GetTotalMemory(false);
        report($"phase\t{name}\tspawnCpuMs={c1 - c0:F1}\tpumpCpuMs={c2 - c1:F1}\tframes={frames}\t" +
               $"memSpawnBPerTask={(double)(mem1 - mem0) / N:F1}\tmemEndBPerTask={(double)(mem2 - mem0) / N:F1}\t" +
               $"gen0={GC.CollectionCount(0) - gen0}");
    }

    [UnityTest]
    public IEnumerator Attribution()
    {
        // Batch mode still ties frames to a target rate unless vsync is off and the rate is unlimited.
        UnityEngine.Application.targetFrameRate = -1;
        UnityEngine.QualitySettings.vSyncCount = 0;

        var report = (Action<string>)(s => UnityEngine.Debug.Log("PROF\t" + s));
        yield return MeasureIdle(report);

        var phases = new (string name, Action spawn, Func<int> remaining)[]
        {
            ("N-SpawnDelay", () => { for (int i = 0; i < N; i++) NextTask.DelayFrame(20).Forget(); }, () => 0),
            ("U-SpawnNextFrame", () => { for (int i = 0; i < N; i++) UniTask.NextFrame().Forget(); }, () => 0),
            ("N-Yield", () => { left = N; for (int i = 0; i < N; i++) { int n = 5; Loop(async () => { while (n-- > 0) await NextTask.Yield(); Interlocked.Decrement(ref left); }); } }, () => Volatile.Read(ref left)),
            ("U-Yield", () => { left = N; for (int i = 0; i < N; i++) { int n = 5; LoopU(async () => { while (n-- > 0) await UniTask.Yield(); Interlocked.Decrement(ref left); }); } }, () => Volatile.Read(ref left)),
            ("N-DelayFrame1", () => { left = N; for (int i = 0; i < N; i++) { int n = 5; Loop(async () => { while (n-- > 0) await NextTask.DelayFrame(1); Interlocked.Decrement(ref left); }); } }, () => Volatile.Read(ref left)),
            ("U-NextFrame", () => { left = N; for (int i = 0; i < N; i++) { int n = 5; LoopU(async () => { while (n-- > 0) await UniTask.NextFrame(); Interlocked.Decrement(ref left); }); } }, () => Volatile.Read(ref left)),
        };

        // Three passes, each phase once per pass, alternating library order so a warm-up advantage or a
        // GC that lands inside one batch does not systematically favour the same side.
        for (int pass = 0; pass < 3; pass++)
        {
            bool reverse = pass % 2 == 1;
            for (int k = 0; k < phases.Length; k++)
            {
                int idx = reverse ? phases.Length - 1 - k : k;
                var ph = phases[idx];
                yield return Phase($"p{pass}-{ph.name}", ph.spawn, ph.remaining, report);
            }
        }

        yield return null;
    }

    static void Loop(Func<NextTaskVoid> body) => body().Forget();
    static void LoopU(Func<UniTaskVoid> body) => body().Forget();
}
BENCH

"$UNITY" -batchmode -nographics -projectPath "$PROJECT" \
  -runTests -testPlatform PlayMode -assemblyNames ProfBench \
  -testResults "$RESULTS_DIR/prof.xml" -logFile "$RESULTS_DIR/prof.log" || true

echo "results: $RESULTS_DIR"
if ! grep -q '^PROF' "$RESULTS_DIR/prof.log"; then
  echo "no PROF rows" >&2
  grep -E "error CS|Assert.Fail" "$RESULTS_DIR/prof.log" | head -20 >&2 || true
  exit 1
fi
grep '^PROF' "$RESULTS_DIR/prof.log"
