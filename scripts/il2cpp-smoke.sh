#!/usr/bin/env bash
# IL2CPP Player smoke gate: build a macOS IL2CPP Player and RUN it.
#
#   ./scripts/il2cpp-smoke.sh
#
# This is the only gate that exercises the plugin on the AOT backend: the host suite and the Unity
# EditMode/PlayMode tests all run on Mono. The Player starts PlayerSmoke (compiled in only through
# extraScriptingDefines = NEXTTASK_PLAYER_SMOKE), prints one `PLAYER SMOKE PASS <name>` line per
# check, then `PLAYER SMOKE OK` and exits 0 — or prints `PLAYER SMOKE FAIL` and exits 1.
#
# What this does NOT prove: iOS/Android/WebGL, Mono Player, or that stripping keeps the plugin alive
# (the smoke build uses Managed Stripping Level Low on purpose; WebGL's High is a separate gate).
set -euo pipefail

cd "$(dirname "$0")/.."

UNITY="${UNITY:-/Applications/Unity/Unity.app/Contents/MacOS/Unity}"
PROJECT="$PWD/src/NextTask"
APP="$PROJECT/Builds/macOS/NextTask.app"
EXPECTED_CHECKS=12
PLAYER_TIMEOUT="${PLAYER_TIMEOUT:-180}"

if [[ ! -x "$UNITY" ]]; then
  echo "Unity editor not found at: $UNITY" >&2
  echo "Set UNITY=/path/to/Unity.app/Contents/MacOS/Unity" >&2
  exit 1
fi

# Switching the active build target and the scripting backend rewrites ProjectSettings. Snapshot the
# tracked settings first and put them back afterwards, so running the gate never dirties the tree.
SETTINGS_BACKUP="$(mktemp -d "${TMPDIR:-/tmp}/nexttask-settings.XXXXXX")"
WORK="$(mktemp -d "${TMPDIR:-/tmp}/nexttask-il2cpp.XXXXXX")"
restore_settings() {
  if [[ -d "$SETTINGS_BACKUP/ProjectSettings" ]]; then
    rm -rf "$PROJECT/ProjectSettings"
    cp -R "$SETTINGS_BACKUP/ProjectSettings" "$PROJECT/ProjectSettings"
  fi
  rm -rf "$SETTINGS_BACKUP" "$WORK"
}
trap restore_settings EXIT
cp -R "$PROJECT/ProjectSettings" "$SETTINGS_BACKUP/ProjectSettings"

echo "==> macOS IL2CPP Player build (PlayerBuildGate.BuildMacOSIL2CPP)"
build_log="$WORK/build.log"
if ! "$UNITY" -batchmode -nographics -quit \
  -projectPath "$PROJECT" \
  -executeMethod Next.Tasks.Editor.PlayerBuildGate.BuildMacOSIL2CPP \
  -logFile "$build_log"; then
  echo "macOS IL2CPP Player build failed. Recent diagnostics:" >&2
  grep -E 'error CS|error IL2CPP|Exception:|Build failed' "$build_log" | tail -20 >&2 || true
  echo "full log: $build_log" >&2
  cp "$build_log" "${TMPDIR:-/tmp}/nexttask-il2cpp-build.log" || true
  exit 1
fi
grep -F "Player gate built" "$build_log" | tail -1

binary="$(find "$APP/Contents/MacOS" -maxdepth 1 -type f -perm +111 | head -1)"
if [[ -z "$binary" ]]; then
  echo "no Player binary found under $APP/Contents/MacOS" >&2
  exit 1
fi

echo "==> launch $binary (batchmode, no graphics)"
player_log="$WORK/player.log"
"$binary" -batchmode -nographics -logFile "$player_log" &
player_pid=$!

# macOS has no coreutils `timeout` by default: poll the process and kill it on a hang, which is itself
# a failure (a smoke gate that never reaches Quit proves nothing).
elapsed=0
while kill -0 "$player_pid" 2>/dev/null; do
  if (( elapsed >= PLAYER_TIMEOUT )); then
    echo "Player did not exit within ${PLAYER_TIMEOUT}s; killing it. Log tail:" >&2
    kill -9 "$player_pid" 2>/dev/null || true
    tail -20 "$player_log" >&2 || true
    exit 1
  fi
  sleep 1
  elapsed=$((elapsed + 1))
done
if ! wait "$player_pid"; then
  echo "Player exited non-zero. Log tail:" >&2
  tail -40 "$player_log" >&2 || true
  exit 1
fi

pass_count=$(grep -c "PLAYER SMOKE PASS" "$player_log" || true)
fail_count=$(grep -c "PLAYER SMOKE FAIL" "$player_log" || true)
echo "player checks: pass=$pass_count fail=$fail_count expected=$EXPECTED_CHECKS"
grep "PLAYER SMOKE \(PASS\|FAIL\|INFO\|OK\)" "$player_log" || true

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
