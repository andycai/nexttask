#!/usr/bin/env bash
# The authoritative verdict for a conflict between pi-lens' auxiliary csharp scanner and this
# project's own toolchain.
#
# Why this exists: the auxiliary scanner analyzes each file in isolation, so a .cs file created
# during the current session reports every cross-file type as CS0246/CS0103 ("PlayerLoopTiming not
# found", "source does not exist"). That is reproducible: copying an existing, compiling file to a
# new name produces 113 such errors. Roslyn is not confused; the scanner is.
#
# Rule (docs/mozi/local/LESSONS.md): primary LSP + build + a real run win. When you see a blocker
# that this script contradicts, say so in the reply — never quietly ignore it.
#
#   ./scripts/authority.sh          build + host tests
#   ./scripts/authority.sh il2cpp   also the ENABLE_IL2CPP branch
set -euo pipefail
cd "$(dirname "$0")/.."

echo "==> dotnet build (Roslyn, whole project)"
dotnet build -c Release src/NextTask.NetCoreTests 2>&1 | grep -E "error CS|Build succeeded|Build FAILED" || true

echo
echo "==> host tests"
./scripts/verify.sh "${1:-}"
