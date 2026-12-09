#!/usr/bin/env bash
# Re-runnable host benchmarks for NextTask.
#
#   ./scripts/bench.sh            run the benchmark set
#   ./scripts/bench.sh compare    run it twice and check the per-row minimum deviation
#   ./scripts/bench.sh vs <ref>   build <ref> in a temp worktree and compare it against this tree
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
# `vs <ref>` applies the same rule across two binaries: <ref> is checked out into a throwaway
# worktree, both trees run twice in alternation (A B A B), and each row compares min-of-two-runs to
# min-of-two-runs, counting a change only when it clears the same 10% floor. Allocations are held to
# a stricter rule than time: B/op may fall, never rise. That is how a slice is credited or reverted.
#
# Exit codes: 0 stable (or no regression), 1 unstable/regressed, 2 usage.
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
  vs)
    ref="${2:-}"
    if [ -z "$ref" ]; then echo "usage: $0 vs <git-ref>" >&2; exit 2; fi
    if ! git rev-parse --verify --quiet "$ref^{commit}" >/dev/null; then
      echo "bench: no such commit: $ref" >&2; exit 2
    fi

    base_dir="$(mktemp -d "${TMPDIR:-/tmp}/nexttask-bench-base.XXXXXX")"
    files="$(mktemp -d "${TMPDIR:-/tmp}/nexttask-bench-vs.XXXXXX")"
    cleanup() {
      git worktree remove --force "$base_dir" 2>/dev/null || rm -rf "$base_dir"
      git worktree prune 2>/dev/null || true
      rm -rf "$files"
    }
    trap cleanup EXIT

    base_sha="$(git rev-parse --short "$ref^{commit}")"
    git worktree add --detach --quiet "$base_dir" "$ref^{commit}"

    echo "==> base $base_sha vs working tree (both Release, alternated A B A B)"
    for round in 1 2; do
      ( cd "$base_dir" && run_bench ) > "$files/a$round"
      run_bench > "$files/b$round"
    done

    echo
    echo "==> base conditions"
    grep -E '^(machine|load):' "$files/a1" || true
    echo "==> working tree conditions"
    grep -E '^(machine|load):' "$files/b1" || true

    echo
    echo "==> base $base_sha vs working tree: min-of-2-runs, 10% floor, negative delta = faster"
    echo "    Allocations must not rise; a row that grows B/op fails the run even when it gets faster."
    awk -F'\t' '
      FNR == 1 { file++ }
      $1 == "BENCHROW" { rows[file]++; 
        n = $2
        if (!(n in minA) || $5 < minA[n]) { if (file <= 2) minA[n] = $5 }
        if (!(n in minB) || $5 < minB[n]) { if (file >= 3) minB[n] = $5 }
        if (file <= 2) { if (!(n in bA) || $7 > bA[n]) bA[n] = $7 }
        else { if (!(n in bB) || $7 > bB[n]) bB[n] = $7 }
        seen[n] = 1
        next
      }
      END {
        # A ref that predates the BENCHROW marker produces no rows at all: report that once,
        # instead of a wall of "row missing" that looks like twenty-five separate regressions.
        for (f = 1; f <= 4; f++) {
          if (!(f in rows)) {
            printf "FAIL  run %d produced no BENCHROW rows (does the ref predate the harness?)\n", f
            bad = 1
            exit 1
          }
        }
        count = 0
        for (n in seen) {
          if (!(n in minA) || !(n in minB)) {
            lines = lines sprintf("FAIL  %s: row missing from one of the four runs\n", n); bad = 1; continue
          }
          a = minA[n]; b = minB[n]
          d = (a > 0) ? (b - a) / a * 100 : 0
          verdict = "same    "
          if (d <= -10) verdict = "faster  "
          else if (d >= 10) { verdict = "SLOWER  "; bad = 1 }
          alloc = ""
          if (bB[n] + 0 > bA[n] + 0.01) { alloc = sprintf("  ALLOC UP %s -> %s B/op", bA[n], bB[n]); bad = 1 }
          else if (bB[n] + 0 < bA[n] - 0.01) alloc = sprintf("  alloc down %s -> %s B/op", bA[n], bB[n])
          lines = lines sprintf("%-8s%-46s %10.1f -> %10.1f ns  %+6.1f%%%s\n", verdict, n, a, b, d, alloc)
          count++
        }
        printf "%s", lines
        # sync (FromResult chains) never touches the player loop, so its delta is the temperature
        # of this run: a small non-zero value here means the whole table is tilted, and every
        # single-digit row in it should be read as drift rather than as a change.
        for (n in seen) {
          if (n ~ /^sync:/ && (n in minA) && (n in minB) && minA[n] > 0) {
            printf "temperature: %s %+.1f%% (this row cannot see the diff; treat |x| > 5%% as drift)\n",
              n, (minB[n] - minA[n]) / minA[n] * 100
          }
        }
        if (bad) { print "bench vs: REGRESSED or incomplete"; exit 1 }
        printf "bench vs: no regression across %d rows\n", count
        exit 0
      }
    ' "$files/a1" "$files/a2" "$files/b1" "$files/b2"
    ;;
  "")
    run_bench
    ;;
  *)
    echo "usage: $0 [compare | vs <git-ref>]" >&2
    exit 2
    ;;
esac
