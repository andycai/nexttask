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
# A test file that is not committed still imports into Unity and inflates the counts: the run then
# proves something about the working tree, not about any revision. Say so loudly before the numbers
# get quoted as evidence for a SHA.
if [[ -n "$(git status --porcelain --untracked-files=normal)" ]]; then
  echo "WARN unity-tests: working tree differs from HEAD — these counts do not describe a commit" >&2
fi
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

# A run that executes nothing is green: total=0 passed=0 failed=0 satisfies every other check here.
# That happens when the test asmdef is not compiled (UNITY_INCLUDE_TESTS undefined) or when a filter
# matches nothing, and it is how the suite can rot while the script keeps saying PASS. These are
# minimums, not exact counts: adding cases never trips them, deleting them does.
MINIMUM_CASES = {'EditMode': 13, 'PlayMode': 26}

try:
    root = ET.parse(xml).getroot()
except Exception as exc:
    print(f"{platform}: could not read results ({exc})"); sys.exit(1)
total, passed, failed = root.get('total'), root.get('passed'), root.get('failed')
inconclusive = root.get('inconclusive')
print(f"{platform}: total={total} passed={passed} failed={failed} inconclusive={inconclusive}")

bad = False
need = MINIMUM_CASES.get(platform)
if need is not None and int(total or 0) < need:
    print(f"  only {total} cases ran, expected at least {need}: the asmdef or the filter dropped them")
    bad = True
# Assert.Inconclusive is neither skipped nor failed in the XML, so it has to be read on its own.
if inconclusive not in (None, '0'):
    print(f"  {inconclusive} inconclusive case(s): an inconclusive test asserts nothing")
    bad = True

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
