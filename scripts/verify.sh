#!/usr/bin/env bash
# Re-runnable verification for NextTask. Every step must fail the script on error.
#
#   ./scripts/verify.sh          host tests (default build flags)
#   ./scripts/verify.sh il2cpp   host tests + the ENABLE_IL2CPP conditional-compilation path
#
# The IL2CPP step only proves the conditional-compilation branches compile and behave in the
# host runtime. It is NOT an IL2CPP/HybridCLR runtime verification; see docs/COMPATIBILITY.md.
set -euo pipefail

cd "$(dirname "$0")/.."

HOST_PROJECT=src/NextTask.NetCoreTests

echo "==> host tests (dotnet run -c Release --project $HOST_PROJECT)"
dotnet run -c Release --project "$HOST_PROJECT"

if [[ "${1:-}" == "il2cpp" ]]; then
  echo "==> host tests with ENABLE_IL2CPP defined"
  dotnet run -c Release --project "$HOST_PROJECT" -p:DefineConstants=ENABLE_IL2CPP
fi
