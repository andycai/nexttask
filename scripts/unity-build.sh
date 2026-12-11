#!/usr/bin/env bash
# Unity Player build gate. A successful build proves compilation/linking for the target; it does
# not launch the Player or claim runtime/device verification.
#
#   UNITY=/path/to/Unity ./scripts/unity-build.sh WebGL    # compile/strip gate, IL2CPP + High stripping
#   ./scripts/unity-build.sh macos                           # build only; scripts/il2cpp-smoke.sh also runs it
set -euo pipefail

cd "$(dirname "$0")/.."

target="${1:-WebGL}"
case "$target" in
  WebGL) method=Next.Tasks.Editor.PlayerBuildGate.BuildWebGL; logname=nexttask-unity-webgl; label=WebGL ;;
  macos) method=Next.Tasks.Editor.PlayerBuildGate.BuildMacOSIL2CPP; logname=nexttask-unity-macos; label="macOS IL2CPP" ;;
  *)
    echo "Unsupported build-gate target: $target (WebGL | macos)" >&2
    exit 2
    ;;
esac

UNITY="${UNITY:-/Applications/Unity/Unity.app/Contents/MacOS/Unity}"
if [[ ! -x "$UNITY" ]]; then
  echo "Unity editor not found at: $UNITY" >&2
  echo "Set UNITY=/path/to/Unity.app/Contents/MacOS/Unity" >&2
  exit 1
fi

log="${UNITY_BUILD_LOG:-$(mktemp "${TMPDIR:-/tmp}/${logname}.XXXXXX")}"
echo "build log: $log"
if ! "$UNITY" -batchmode -nographics -quit \
  -projectPath "$PWD/src/NextTask" \
  -executeMethod "$method" \
  -logFile "$log"; then
  echo "Unity $label build gate failed. Recent diagnostics:" >&2
  grep -E 'error CS|Exception:|Build failed' "$log" | tail -20 >&2 || true
  echo "full log: $log" >&2
  exit 1
fi
