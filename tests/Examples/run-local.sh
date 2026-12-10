#!/usr/bin/env bash
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
mode=${1:-examples}
if [[ $# -gt 1 || ( "$mode" != examples && "$mode" != --crm ) ]]; then
  printf '%s\n' 'EXAMPLE_ARGUMENT_INVALID' >&2
  exit 1
fi
python="$root/.venv/bin/python"
if [[ ! -x "$python" ]] || ! command -v openssl >/dev/null; then
  printf '%s\n' 'EXAMPLE_DEPENDENCY_MISSING' >&2
  exit 1
fi
if [[ "$mode" == --crm ]]; then
  dotnet=${CRM_DOTNET:-dotnet}
  integration_root=${CRM_INTEGRATION_ROOT:-$root}
  if ! command -v "$dotnet" >/dev/null || ! command -v docker >/dev/null || ! docker info >/dev/null 2>&1 || [[ ! -f "$integration_root/CrmPlatform.sln" ]]; then
    printf '%s\n' 'EXAMPLE_CRM_DEPENDENCY_MISSING' >&2
    exit 1
  fi
fi
original_tmpdir_set=${TMPDIR+x}
original_tmpdir=${TMPDIR-}
work=$(mktemp -d "${TMPDIR:-/tmp}/crm-examples.XXXXXXXX")
cleanup() {
  if ! rmdir "$work" 2>/dev/null; then
    printf 'EXAMPLE_TEMP_NOT_EMPTY %s\n' "$work" >&2
  fi
}
trap cleanup EXIT
export TMPDIR="$work"
cd "$root"
"$python" -m unittest discover -s tests/Examples -p 'test_*.py' -v
if [[ "$mode" == --crm ]]; then
  if [[ "$original_tmpdir_set" == x ]]; then
    export TMPDIR="$original_tmpdir"
  else
    unset TMPDIR
  fi
  "$dotnet" test "$integration_root/tests/Integration" -c Release --filter 'FullyQualifiedName~TradingIngressProcessTests|FullyQualifiedName~DirectSimulatedAppsTests'
fi
