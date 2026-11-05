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
#   5. CHANGELOG and package.json agree about which version this tree is: tagged trees must
#      name the version; untagged trees must either name it (release prepared) or still be
#      accumulating under "## Unreleased" at the last released version.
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
import json
name = json.load(open(pkg, encoding='utf-8'))['name']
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

# The dependency KEY is what UPM matches against package.json `name`. A snippet that only gets the
# path right still fails to resolve, and `name` was renamed once already (com.andy -> com.andycai),
# which left four snippets across README/USAGE/RELEASING pointing at a package that does not exist.
keys = re.findall(r'"([^"]+)"\s*:\s*"[^"]*(?:\?path=|\bfile:)', readme)
snippet_docs = ['README.md', 'USAGE.md', 'docs/RELEASING.md']
for doc in snippet_docs:
    try:
        text = open(doc, encoding='utf-8').read()
    except FileNotFoundError:
        problems.append(f'{doc} is missing')
        continue
    for key in re.findall(r'"([^"]+)"\s*:\s*"[^"]*(?:\?path=|\bfile:)', text):
        if key != name:
            problems.append(f'{doc} install key "{key}" != package.json name "{name}"')
for key in keys:
    if key != name:
        problems.append(f'README install key "{key}" != package.json name "{name}"')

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

# 4b. the Unity test suite still exists
# CI cannot run these 38 cases (batchmode needs a licensed editor), and the host project does not
# compile them either, so nothing in the pipeline would notice them being deleted or silently
# dropping out of an asmdef. A floor per attribute catches that: adding cases never trips it.
unity_test_count=$(git grep -h -c -E '[[:space:]]*\[(Test|UnityTest)\]' -- src/NextTask/Assets/Plugins/NextTask/Tests | awk '{sum += $1} END {print sum + 0}')
if [ "$unity_test_count" -lt 38 ]; then
  err "only $unity_test_count [Test]/[UnityTest] cases found (expected >= 38: 13 EditMode + 25 PlayMode)"
else
  ok "$unity_test_count [Test]/[UnityTest] cases present (13 EditMode + 25 PlayMode)"
fi

# 5. CHANGELOG agrees with package.json about "which version is this tree"
#
# Legitimate states:
#   a) never released    -> any version; notes under "## Unreleased" or already renamed
#   b) accumulating      -> version == newest tag; notes under "## Unreleased"
#   c) release prepared  -> version > newest tag AND "## <version>" exists (RELEASING.md step 1)
#   d) tagged            -> "## <version>" is mandatory
#
# Two failures are easy to ship by accident, so both are checked:
#   - bumped without notes: package.json moved to 0.2.0 while the notes still sit under
#     "## Unreleased". The result is a version with no notes at all.
#   - version downgrade: package.json went below the newest tag to a version that was never
#     released (0.1.5 when tags are v0.2.0) — that version has no notes and never can.
#     Downgrading to a version that HAS a tag is allowed on purpose: patching an older release
#     line (0.1.x after 0.2.0 shipped) is a real workflow, and the tag-vs-section check covers it.
#
# Done in Python: the version must be escaped before it becomes a regex (`.` and `+` are both
# legal in a semver string), and it must be compared numerically against the tag — shell string
# comparison orders v0.9.0 above v0.10.0.
version=$(python3 -c "import json;print(json.load(open('$PKG'))['version'])")
python3 - "$version" <<'PY' || fail=1
import re, subprocess, sys

version = sys.argv[1]

def out(kind, msg):
    print(f"{kind}  {msg}")

def tags():
    r = subprocess.run(["git", "for-each-ref", "--sort=-v:refname",
                        "--format=%(refname:short)", "refs/tags/v*"],
                       capture_output=True, text=True, check=True)
    return [t for t in r.stdout.split() if t]

def key(v):
    # 0.10.0 must sort above 0.9.0; ignore any pre-release/build suffix.
    core = re.split(r"[-+]", v.lstrip("v"), maxsplit=1)[0]
    parts = [int(p) if p.isdigit() else 0 for p in core.split(".")]
    while len(parts) < 3:
        parts.append(0)
    return tuple(parts[:3])

changelog = open("CHANGELOG.md", encoding="utf-8").read()

def names(v):
    # Literal, not a pattern: a version string is not a regex.
    return bool(re.search(r"^## (\[)?" + re.escape(v) + r"(\]| |$)", changelog, re.M))

has_unreleased = bool(re.search(r"^## Unreleased", changelog, re.M))
known = tags()
newest = known[0] if known else None
tagged_now = f"v{version}" in known
prepared = names(version)

if tagged_now:
    if prepared:
        out("PASS", f"tag v{version} exists and CHANGELOG names {version}")
    else:
        out("FAIL", f"tag v{version} exists but CHANGELOG has no '## {version}' section")
        sys.exit(1)
elif newest and key(version) < key(newest):
    out("FAIL", f"package.json is at {version} but the newest tag is {newest} — version went backwards")
    sys.exit(1)
elif newest and key(version) > key(newest):
    if prepared:
        out("PASS", f"release prepared: {version} > {newest}, CHANGELOG names {version}")
    else:
        out("FAIL", f"package.json is at {version} but CHANGELOG has no '## {version}' section "
                    f"(newest release: {newest}); run RELEASING.md step 1 before bumping")
        sys.exit(1)
else:
    # Reached when there are no tags at all, or when the version matches the newest tag only
    # under numeric comparison (e.g. "0.1" vs "v0.1.0"). Either way the notes must exist:
    # "## <version>" if the release was prepared, "## Unreleased" if this tree is accumulating.
    if prepared:
        out("PASS", f"untagged tree: CHANGELOG names {version}")
    elif has_unreleased:
        out("PASS", f"untagged tree accumulates {version} under '## Unreleased'")
    else:
        out("FAIL", f"CHANGELOG has neither '## Unreleased' nor '## {version}'")
        sys.exit(1)
PY

echo
if [ "$fail" -ne 0 ]; then
  echo "release-check FAILED"
  exit 1
fi
echo "release-check PASSED"
