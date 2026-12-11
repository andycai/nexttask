#!/usr/bin/env bash
# IL2CPP Player smoke gate: build a macOS IL2CPP Player and RUN it.
#
#   ./scripts/il2cpp-smoke.sh
#
# This is the only gate that exercises the plugin on the AOT backend: the host suite and the Unity
# EditMode/PlayMode tests all run on Mono. The Player starts PlayerSmoke (compiled in only through
# extraScriptingDefines = NEXTTASK_PLAYER_SMOKE), prints one `PLAYER SMOKE PASS <name>` line per
# check plus a `PLAYER SMOKE INFO backend IL2CPP` marker, then `PLAYER SMOKE OK` and exits 0 — or
# prints `PLAYER SMOKE FAIL` and exits 1.
#
# What this does NOT prove: iOS/Android/WebGL, Mono Player, or that stripping keeps the plugin alive
# (the smoke build uses Managed Stripping Level Low on purpose; WebGL's High is a separate gate).
set -euo pipefail

cd "$(dirname "$0")/.."
REPO="$PWD"

UNITY="${UNITY:-/Applications/Unity/Unity.app/Contents/MacOS/Unity}"
PROJECT="$REPO/src/NextTask"
APP="$PROJECT/Builds/macOS/NextTask.app"
EXPECTED_CHECKS=12
PLAYER_TIMEOUT="${PLAYER_TIMEOUT:-180}"

if [[ ! -x "$UNITY" ]]; then
  echo "Unity editor not found at: $UNITY" >&2
  echo "Set UNITY=/path/to/Unity.app/Contents/MacOS/Unity" >&2
  exit 1
fi

# The 12/12 count is only meaningful for a commit; a dirty tree also means the restore step below would
# overwrite uncommitted ProjectSettings edits.
if [[ -n "$(git status --porcelain)" ]]; then
  echo "WARNING: working tree is dirty — 12/12 describes this tree, not a commit." >&2
fi

# Switching the active build target and the scripting backend rewrites ProjectSettings. Snapshot the
# tracked settings first and put them back afterwards, so running the gate never dirties the tree.
SETTINGS_BACKUP="$(mktemp -d "${TMPDIR:-/tmp}/nexttask-settings.XXXXXX")"
WORK="$(mktemp -d "${TMPDIR:-/tmp}/nexttask-il2cpp.XXXXXX")"
# Written only after the copy returns; the trap refuses to restore from a partial snapshot.
BACKUP_MARKER="$SETTINGS_BACKUP/.complete"
UNITY_PID=""
trap - EXIT

restore() {
  local status=$?
  trap - EXIT
  if [[ -n "$UNITY_PID" ]] && kill -0 "$UNITY_PID" 2>/dev/null; then
    kill "$UNITY_PID" 2>/dev/null || true
    wait "$UNITY_PID" 2>/dev/null || true
  fi
  if [[ -f "$BACKUP_MARKER" ]]; then
    rm -rf "$PROJECT/ProjectSettings"
    cp -R "$SETTINGS_BACKUP/ProjectSettings" "$PROJECT/ProjectSettings"
    rm -rf "$SETTINGS_BACKUP"
    [[ $status -eq 0 ]] || echo "ProjectSettings restored from the run-start snapshot." >&2
  else
    echo "restore SKIPPED: the ProjectSettings snapshot is incomplete; inspect $SETTINGS_BACKUP" >&2
  fi
  rm -rf "$WORK"
  exit "$status"
}

cp -R "$PROJECT/ProjectSettings" "$SETTINGS_BACKUP/ProjectSettings"
: > "$BACKUP_MARKER"
trap restore EXIT

echo "==> macOS IL2CPP Player build (PlayerBuildGate.BuildMacOSIL2CPP)"
build_log="$WORK/build.log"
set +e
"$UNITY" -batchmode -nographics -quit \
  -projectPath "$PROJECT" \
  -executeMethod Next.Tasks.Editor.PlayerBuildGate.BuildMacOSIL2CPP \
  -logFile "$build_log" &
UNITY_PID=$!
wait "$UNITY_PID"
build_status=$?
UNITY_PID=""
set -e
if [[ $build_status -ne 0 ]]; then
  echo "macOS IL2CPP Player build failed. Recent diagnostics:" >&2
  grep -E 'error CS|error IL2CPP|Exception:|Build failed' "$build_log" | tail -20 >&2 || true
  echo "full log: $build_log" >&2
  cp "$build_log" "${TMPDIR:-/tmp}/nexttask-il2cpp-build.log" 2>/dev/null || true
  echo "copy kept at: ${TMPDIR:-/tmp}/nexttask-il2cpp-build.log" >&2
  exit 1
fi
grep -F "Player gate built" "$build_log" | tail -1 || echo "WARNING: build marker 'Player gate built' missing from $build_log" >&2

# The executable is CFBundleExecutable from Info.plist (Product Name, not the bundle name — here the
# bundle is NextTask.app while the binary is UnityProject). Fall back to the one executable in MacOS/.
binary=""
if [[ -f "$APP/Contents/Info.plist" ]]; then
  exe_name="$(/usr/bin/plutil -extract CFBundleExecutable raw -o - "$APP/Contents/Info.plist" 2>/dev/null || true)"
  [[ -n "$exe_name" ]] && binary="$APP/Contents/MacOS/$exe_name"
fi
if [[ ! -x "$binary" ]]; then
  binary="$(find "$APP/Contents/MacOS" -maxdepth 1 -type f -perm +111 -print -quit)"
fi
if [[ -z "$binary" || ! -x "$binary" ]]; then
  echo "no Player binary found under $APP/Contents/MacOS" >&2
  exit 1
fi

# The bundle is universal; assert the slice that will run exists, so "runs on arm64" (or x86_64) is
# checked, not assumed. PLAYER_ARCH=x86_64 or arm64 selects a slice; anything else runs the host one.
host_arch="$(uname -m)"
binary_arch="$(/usr/bin/file -b "$binary")"
PLAYER_ARCH="${PLAYER_ARCH:-}"
echo "player arch: host=$host_arch binary=$binary_arch requested=${PLAYER_ARCH:-native}"
if [[ -n "$PLAYER_ARCH" && "$PLAYER_ARCH" != "arm64" && "$PLAYER_ARCH" != "x86_64" ]]; then
  echo "IL2CPP smoke FAILED: PLAYER_ARCH must be arm64 or x86_64 (got $PLAYER_ARCH)" >&2
  exit 2
fi
run_arch="${PLAYER_ARCH:-$host_arch}"
if ! grep -q "$run_arch" <<< "$binary_arch"; then
  echo "IL2CPP smoke FAILED: $binary has no $run_arch slice" >&2
  exit 1
fi

# A cross-arch run goes through `arch`, which needs Rosetta for x86_64 on Apple silicon.
launch() {
  if [[ "$run_arch" != "$host_arch" ]]; then
    echo "==> launch ($run_arch via arch) $binary"
    /usr/bin/arch -"$run_arch" "$@"
  else
    echo "==> launch ($run_arch) $binary"
    "$@"
  fi
}

player_log="$WORK/player.log"
launch "$binary" -batchmode -nographics -logFile "$player_log" &
player_pid=$!

# macOS has no coreutils `timeout` by default: poll the process and kill it on a hang, which is itself
# a failure (a smoke gate that never reaches Quit proves nothing).
elapsed=0
while kill -0 "$player_pid" 2>/dev/null; do
  if (( elapsed >= PLAYER_TIMEOUT )); then
    echo "Player did not exit within ${PLAYER_TIMEOUT}s; killing it. Log tail:" >&2
    kill -9 "$player_pid" 2>/dev/null || true
    wait "$player_pid" 2>/dev/null || true
    tail -20 "$player_log" >&2 || true
    cp "$player_log" "${TMPDIR:-/tmp}/nexttask-il2cpp-player.log" 2>/dev/null || true
    exit 1
  fi
  sleep 1
  elapsed=$((elapsed + 1))
done
set +e
wait "$player_pid"
player_status=$?
set -e
if [[ $player_status -ne 0 ]]; then
  echo "Player exited non-zero. Log tail:" >&2
  tail -40 "$player_log" >&2 || true
  cp "$player_log" "${TMPDIR:-/tmp}/nexttask-il2cpp-player.log" 2>/dev/null || true
  echo "copy kept at: ${TMPDIR:-/tmp}/nexttask-il2cpp-player.log" >&2
  exit 1
fi

pass_count=$(grep -c "PLAYER SMOKE PASS" "$player_log" || true)
# Trailing space: only individual checks count; the summary line says "SUMMARY", not "FAIL".
fail_count=$(grep -c "PLAYER SMOKE FAIL " "$player_log" || true)
echo "player checks: pass=$pass_count fail=$fail_count expected=$EXPECTED_CHECKS"
grep "PLAYER SMOKE \(PASS\|FAIL\|INFO\|OK\|SUMMARY\)" "$player_log" || true

if ! grep -q "PLAYER SMOKE INFO backend IL2CPP" "$player_log"; then
  # A Mono Player would run every check and still prove nothing about the AOT backend.
  echo "IL2CPP smoke FAILED: the Player log does not report 'backend IL2CPP'" >&2
  exit 1
fi
# Running the x86_64 slice under Rosetta is only proven by the process itself: the INFO line reports
# RuntimeInformation.ProcessArchitecture, so a silent fallback to the host arch would fail here.
if [[ -n "$PLAYER_ARCH" ]]; then
  want_cpu="Arm64"
  [[ "$PLAYER_ARCH" == "x86_64" ]] && want_cpu="X64"
  if ! grep -q "PLAYER SMOKE INFO backend IL2CPP cpu $want_cpu" "$player_log"; then
    echo "IL2CPP smoke FAILED: requested $PLAYER_ARCH but the Player did not report cpu $want_cpu" >&2
    exit 1
  fi
fi
if (( fail_count != 0 )); then
  echo "IL2CPP smoke FAILED: $fail_count check(s) failed" >&2
  exit 1
fi
if ! grep -q "PLAYER SMOKE OK" "$player_log"; then
  echo "IL2CPP smoke FAILED: no 'PLAYER SMOKE OK' marker in the Player log" >&2
  exit 1
fi
if (( pass_count != EXPECTED_CHECKS )); then
  # A missing PASS line means the check never ran (an early quit or a stripped-away bootstrap), which
  # is exactly the failure this count exists to catch.
  echo "IL2CPP smoke FAILED: expected $EXPECTED_CHECKS passing checks, saw $pass_count" >&2
  exit 1
fi

echo "IL2CPP smoke PASSED: $pass_count checks on the AOT backend"
