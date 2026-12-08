#!/usr/bin/env bash
# Re-runnable host benchmarks for NextTask.
#
#   ./scripts/bench.sh            run the benchmark set
#   ./scripts/bench.sh compare    run it twice and check the per-row minimum deviation
#
# Numbers are only comparable within the same machine and the same run conditions (Release,
# TieredCompilation disabled, workstation GC). The header prints CPU, core count and load so a
# number is never read out of context; the per-row columns print median, min, max, spread, CPU-time
# median and bytes/op over 9 interleaved sampled rounds after 3 warmup rounds.
#
# `compare` is the mechanical form of the stability rule: same binary, same machine, two runs, each
# row's minimum within 10% of the other, and the non-timing columns (iterations, bytes/op) identical.
# The minimum is the criterion because interference only ever adds time: on a shared box the fastest
# sample is the one that ran uninterrupted, while the median mostly measures the neighbours.
#
# Exit codes: 0 stable, 1 unstable, 2 usage.
set -euo pipefail

cd "$(dirname "$0")/.."

HOST_PROJECT=src/NextTask.NetCoreTests

run_bench() {
  dotnet run -c Release --project "$HOST_PROJECT" -- bench
}

case "${1:-}" in
  compare)
    A="$(mktemp "${TMPDIR:-/tmp}/nexttask-bench-a.XXXXXX")"
    B="$(mktemp "${TMPDIR:-/tmp}/nexttask-bench-b.XXXXXX")"
    trap 'rm -f "$A" "$B"' EXIT

    run_bench > "$A"
    echo
    echo "==> second run"
    run_bench > "$B"

    echo
    echo "==> run A conditions"
    grep -E '^(machine|load):' "$A" || true
    echo "==> run B conditions"
    grep -E '^(machine|load):' "$B" || true

    echo
    echo "==> stability: |min A - min B| / mean(min A, min B), limit 10%"
    echo "    min is the estimate to compare: interference only ever adds wall time, so the fastest"
    echo "    sample is the one least disturbed by whatever else runs on this machine. The median"
    echo "    deviation is printed next to it as context, not as the criterion."
    awk -F'\t' '
      FNR == NR {
        if ($1 == "BENCHENV") { cpus = $2; loadA = $3 }
        if ($1 == "BENCHROW") { it[$2] = $3; med[$2] = $4; min[$2] = $5; bytes[$2] = $7; seen[$2] = 1 }
        next
      }
      $1 == "BENCHENV" { cpus = $2; loadB = $3 }
      $1 == "BENCHROW" {
        n = $2
        if (!(n in seen)) { lines = lines sprintf("FAIL  %s: row missing from run A\n", n); bad = 1; next }

        mean = (min[n] + $5) / 2
        dev = (mean > 0) ? ((min[n] - $5) / mean) * 100 : 0
        if (dev < 0) dev = -dev
        if (dev > 10) bad = 1

        meanMed = (med[n] + $4) / 2
        medDev = (meanMed > 0) ? ((med[n] - $4) / meanMed) * 100 : 0
        if (medDev < 0) medDev = -medDev

        lines = lines sprintf("%s  %-46s min %10.1f / %10.1f ns  dev %5.1f%%   (median dev %5.1f%%)\n",
                              (dev <= 10) ? "ok  " : "FAIL", n, min[n], $5, dev, medDev)

        if (it[n] != $3) { lines = lines sprintf("FAIL  %s: iterations differ (%s vs %s)\n", n, it[n], $3); bad = 1 }
        if (bytes[n] != $7) { lines = lines sprintf("FAIL  %s: bytes/op differ (%s vs %s)\n", n, bytes[n], $7); bad = 1 }
      }
      END {
        # Load does not have to block the comparison — min absorbs additive interference — but a box
        # with more runnable tasks than cores is worth naming next to the numbers.
        if (cpus > 0 && (loadA > cpus || loadB > cpus))
          printf "note  load1 %.2f / %.2f exceeds %d cpus; interference is in every sample, min absorbs it\n", loadA, loadB, cpus

        printf "%s", lines
        if (bad) { print "bench stability: FAILED"; exit 1 }
        print "bench stability: PASSED"
        exit 0
      }
    ' "$A" "$B"
    ;;
  "")
    run_bench
    ;;
  *)
    echo "usage: $0 [compare]" >&2
    exit 2
    ;;
esac
