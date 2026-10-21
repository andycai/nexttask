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

# 2. documented package root matches reality, and the install snippets point at it
# The README's install snippets are the only thing a new user copies, so a stale path there is a
# silent onboarding failure. Check the actual strings, not just that the path appears somewhere.
python3 - "$PKG" <<'PY' || fail=1
import re, sys, os
pkg = sys.argv[1]
pkg_rel = os.path.dirname(pkg)                      # src/.../Plugins/NextTask
readme = open('README.md', encoding='utf-8').read()
problems = []

# git url: ...git?path=<pkg_rel>
urls = re.findall(r'"[^"]*git\?path=([^"#]+)', readme)
if not urls:
    problems.append('README has no `?path=` git-url install snippet')
for u in urls:
    if u.strip('/') != pkg_rel:
        problems.append(f'README git-url ?path={u} != package root {pkg_rel}')

# local file path: file:<...> must end with the package root
files = re.findall(r'"[^"]*\bfile:([^"#]+)', readme)
if not files:
    problems.append('README has no `file:` local install snippet')
for f in files:
    if not f.strip('/').endswith(pkg_rel):
        problems.append(f'README file: install path {f} does not point at {pkg_rel}')

if problems:
    for p in problems:
        print(f'FAIL  {p}')
    raise SystemExit(1)
print(f'PASS  README install snippets point at {pkg_rel} ({len(urls)} git-url, {len(files)} file:)')
PY

# 3. package "unity" vs the project's actual editor version
pkg_unity=$(python3 -c "import json;print(json.load(open('$PKG'))['unity'])")
proj_unity=$(sed -n 's/^m_EditorVersion: \([0-9]*\.[0-9]*\).*/\1/p' "$PROJECT/ProjectSettings/ProjectVersion.txt")
if [ "$pkg_unity" = "$proj_unity" ]; then
  ok "minimum Unity ($pkg_unity) matches ProjectVersion.txt"
else
  err "package.json unity=$pkg_unity but ProjectVersion.txt=$proj_unity"
fi

# 4. meta completeness for tracked Unity assets
# The guard is deliberately a floor, not an exact count: an exact number would break every time a
# file is added, which trains people to bump the number instead of reading the failure. A floor
# still catches the case that matters — the glob silently matching nothing.
asset_count=$(git ls-files 'src/NextTask/Assets/**/*.cs' 'src/NextTask/Assets/**/*.asmdef' | wc -l | tr -d ' ')
if [ "$asset_count" -lt 10 ]; then
  err "only $asset_count Unity assets found by the meta glob; that is too few to be real"
fi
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
[ "$missing_meta" -eq 0 ] && ok "all $asset_count tracked .cs/.asmdef have a tracked .meta"

# 5. CHANGELOG agrees with package.json about "which version is this tree"
#
# Three states are legitimate, and conflating them is how a release ships with no notes:
#   a) untagged, still accumulating  -> "## Unreleased"
#   b) untagged, notes prepared      -> "## <version>" (RELEASING.md's step 1, before step 6's tag)
#   c) tagged                        -> "## <version>" is mandatory
# An earlier version of this check demanded "Unreleased" whenever no tag existed, which made the
# documented release order fail at its own step 3.
version=$(python3 -c "import json;print(json.load(open('$PKG'))['version'])")
has_version_section=$(grep -qE "^## (\[)?$version([] ]|$)" CHANGELOG.md && echo yes || echo no)
has_unreleased=$(grep -q '^## Unreleased' CHANGELOG.md && echo yes || echo no)

if git tag --list "v$version" | grep -q .; then
  if [ "$has_version_section" = yes ]; then
    ok "tag v$version exists and CHANGELOG names $version"
  else
    err "tag v$version exists but CHANGELOG has no '## $version' section"
  fi
elif [ "$has_version_section" = yes ]; then
  ok "untagged tree: CHANGELOG already has '## $version' (release prepared, not yet tagged)"
elif [ "$has_unreleased" = yes ]; then
  ok "untagged tree ($version) documents work under '## Unreleased'"
else
  err "CHANGELOG has neither '## Unreleased' nor '## $version'"
fi

echo
if [ "$fail" -ne 0 ]; then
  echo "release-check FAILED"
  exit 1
fi
echo "release-check PASSED"
