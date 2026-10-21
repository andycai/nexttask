#!/usr/bin/env bash
# Package and release invariants. Fails loudly instead of shipping a broken UPM package.
#
#   ./scripts/release-check.sh
#
# What it enforces, and why each one has bitten a Unity package at least once:
#   1. package.json is valid JSON and carries the fields UPM/Unity need.
#   2. The documented package root in README.md is where package.json actually is.
#   3. package.json "unity" agrees with the editor the project is actually opened in
#      (ProjectSettings/ProjectVersion.txt). A package claiming a lower minimum than it
#      compiles under installs happily and then fails to compile in the user's project.
#   4. Every tracked .cs/.asmdef under Assets/ has a sibling .meta, also tracked. Unity
#      regenerates missing ones with fresh GUIDs, which breaks references in other packages.
#   5. CHANGELOG and package.json agree about which version this tree is: an untagged tree
#      must carry an "Unreleased" section, a tagged one must name the version.
set -euo pipefail

cd "$(dirname "$0")/.."

PKG=src/NextTask/Assets/Plugins/NextTask/package.json
PROJECT=src/NextTask
fail=0
err() { echo "FAIL  $*"; fail=1; }
ok() { echo "PASS  $*"; }

# 1. valid JSON + required fields
python3 - "$PKG" <<'PY' || fail=1
import json, sys
path = sys.argv[1]
try:
    d = json.load(open(path))
except Exception as e:
    print(f"FAIL  {path} is not valid JSON: {e}")
    raise SystemExit(1)
required = ["name", "version", "unity", "displayName", "description", "license"]
missing = [k for k in required if not d.get(k)]
if missing:
    print(f"FAIL  {path} missing required fields: {', '.join(missing)}")
    raise SystemExit(1)
print(f"PASS  package.json valid: {d['name']} {d['version']} (unity {d['unity']})")
PY

# 2. documented package root matches reality
if grep -q 'src/NextTask/Assets/Plugins/NextTask/' README.md && [ -f "$PKG" ]; then
  ok "documented package root exists ($PKG)"
else
  err "README's package root does not contain package.json ($PKG)"
fi

# 3. package "unity" vs the project's actual editor version
pkg_unity=$(python3 -c "import json;print(json.load(open('$PKG'))['unity'])")
proj_unity=$(sed -n 's/^m_EditorVersion: \([0-9]*\.[0-9]*\).*/\1/p' "$PROJECT/ProjectSettings/ProjectVersion.txt")
if [ "$pkg_unity" = "$proj_unity" ]; then
  ok "minimum Unity ($pkg_unity) matches ProjectVersion.txt"
else
  err "package.json unity=$pkg_unity but ProjectVersion.txt=$proj_unity"
fi

# 4. meta completeness for tracked Unity assets
missing_meta=0
while IFS= read -r f; do
  if [ ! -e "$f.meta" ]; then
    err "missing meta: $f"
    missing_meta=1
  elif ! git ls-files --error-unmatch "$f.meta" >/dev/null 2>&1; then
    err "meta not tracked by git: $f.meta"
    missing_meta=1
  fi
done < <(git ls-files 'src/NextTask/Assets/**/*.cs' 'src/NextTask/Assets/**/*.asmdef')
[ "$missing_meta" -eq 0 ] && ok "every tracked .cs/.asmdef has a tracked .meta"

# 5. CHANGELOG agrees with package.json about "which version is this tree"
version=$(python3 -c "import json;print(json.load(open('$PKG'))['version'])")
if git tag --list "v$version" | grep -q .; then
  if grep -qE "^## (\[)?$version" CHANGELOG.md; then
    ok "tag v$version exists and CHANGELOG names $version"
  else
    err "tag v$version exists but CHANGELOG has no '## $version' section"
  fi
else
  if grep -q '^## Unreleased' CHANGELOG.md; then
    ok "untagged tree ($version) documents work under '## Unreleased'"
  else
    err "untagged tree ($version) has no '## Unreleased' section in CHANGELOG"
  fi
fi

echo
if [ "$fail" -ne 0 ]; then
  echo "release-check FAILED"
  exit 1
fi
echo "release-check PASSED"
