#!/usr/bin/env bash
# Re-runnable Unity verification for NextTask. Requires a Unity editor with a license.
#
#   UNITY=/path/to/Unity ./scripts/unity-tests.sh          EditMode + PlayMode
#   UNITY=/path/to/Unity ./scripts/unity-tests.sh PlayMode only one platform
#
# A non-zero exit means the editor failed to compile, or a test failed.
set -euo pipefail

cd "$(dirname "$0")/.."

UNITY="${UNITY:-/Applications/Unity/Unity.app/Contents/MacOS/Unity}"
PROJECT="$PWD/src/NextTask"
# A shared results directory lets concurrent runs (or agents) read each other's XML. Default to a
# unique directory per run; set RESULTS_DIR only when a caller deliberately wants a fixed location.
RESULTS_DIR="${RESULTS_DIR:-$(mktemp -d "${TMPDIR:-/tmp}/nexttask-unity-results.XXXXXX")}"
echo "results: $RESULTS_DIR"
PLATFORMS="${*:-EditMode PlayMode}"

if [[ ! -x "$UNITY" ]]; then
  echo "Unity editor not found at: $UNITY" >&2
  echo "Set UNITY=/path/to/Unity.app/Contents/MacOS/Unity" >&2
  exit 1
fi

mkdir -p "$RESULTS_DIR"
status=0

for platform in $PLATFORMS; do
  echo "==> Unity $platform"
  xml="$RESULTS_DIR/$platform.xml"
  rm -f "$xml"

  # -quit is intentionally omitted: the test runner exits the editor itself and reports
  # failures through the process exit code.
  if ! "$UNITY" -batchmode -nographics -projectPath "$PROJECT" \
    -runTests -testPlatform "$platform" -testResults "$xml" \
    -logFile "$RESULTS_DIR/$platform.log"; then
    status=1
  fi

  python3 - "$xml" "$platform" <<'PY' || status=1
import sys, xml.etree.ElementTree as ET
xml, platform = sys.argv[1], sys.argv[2]
try:
    root = ET.parse(xml).getroot()
except Exception as exc:
    print(f"{platform}: could not read results ({exc})"); sys.exit(1)
total, passed, failed = root.get('total'), root.get('passed'), root.get('failed')
print(f"{platform}: total={total} passed={passed} failed={failed}")
bad = False
for tc in root.iter('test-case'):
    if tc.get('result') != 'Passed':
        bad = True
        print(f"  {tc.get('result')}  {tc.get('name')}")
        m = tc.find('.//message')
        if m is not None and m.text:
            print("     " + m.text.strip().splitlines()[0][:300])
sys.exit(1 if bad or failed != '0' else 0)
PY
done

exit "$status"
