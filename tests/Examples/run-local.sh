#!/usr/bin/env bash
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
python="$root/.venv/bin/python"
if [[ ! -x "$python" ]] || ! command -v openssl >/dev/null; then
  printf '%s\n' 'EXAMPLE_DEPENDENCY_MISSING' >&2
  exit 1
fi
work=$(mktemp -d "${TMPDIR:-/tmp}/crm-examples.XXXXXXXX")
cleanup() {
  if ! rmdir "$work" 2>/dev/null; then
    printf '%s\n' 'EXAMPLE_TEMP_NOT_EMPTY' >&2
  fi
}
trap cleanup EXIT
export TMPDIR="$work"
cd "$root"
"$python" -m unittest discover -s tests/Examples -p 'test_*.py' -v
