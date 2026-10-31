#!/usr/bin/env bash
# Unity Player build gate. A successful build proves compilation/linking for the target; it does
# not launch the Player or claim runtime/device verification.
#
#   UNITY=/path/to/Unity ./scripts/unity-build.sh WebGL
set -euo pipefail

cd "$(dirname "$0")/.."

target="${1:-WebGL}"
if [[ "$target" != "WebGL" ]]; then
  echo "Unsupported build-gate target: $target (currently WebGL only)" >&2
  exit 2
fi

UNITY="${UNITY:-/Applications/Unity/Unity.app/Contents/MacOS/Unity}"
if [[ ! -x "$UNITY" ]]; then
  echo "Unity editor not found at: $UNITY" >&2
  echo "Set UNITY=/path/to/Unity.app/Contents/MacOS/Unity" >&2
  exit 1
fi

log="${UNITY_BUILD_LOG:-$(mktemp "${TMPDIR:-/tmp}/nexttask-unity-webgl.XXXXXX")}"
echo "build log: $log"
if ! "$UNITY" -batchmode -nographics -quit \
  -projectPath "$PWD/src/NextTask" \
  -executeMethod Next.Tasks.Editor.PlayerBuildGate.BuildWebGL \
  -logFile "$log"; then
  echo "Unity WebGL build gate failed. Recent diagnostics:" >&2
  grep -E 'error CS|Exception:|Build failed' "$log" | tail -20 >&2 || true
  echo "full log: $log" >&2
  exit 1
fi
