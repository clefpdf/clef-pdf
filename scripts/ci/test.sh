#!/usr/bin/env bash
# Runs the .NET test suites on this computer. Needs native/bin for it: scripts/ci/native.sh.
# One suite that fails does not stop the others. usage: test.sh [test project directory ...]
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
cd "$ROOT"
[[ $# -gt 0 ]] || set -- tests/Clef.Pdf.Tests
summary=""
failed=0
run_suite() {
  local label="$1"; shift
  echo "== $label"
  local log
  log="$(mktemp)"
  if { dotnet build "$@" -c Release -v q -nologo -clp:ErrorsOnly && dotnet test "$@" -c Release --no-build -nologo; } 2>&1 | tee "$log"; then state=passed
  else state=FAILED; failed=1; fi
  # A run without tests is a failure too.
  local counts
  counts="$(grep -oE 'Failed: +[0-9]+, Passed: +[0-9]+, Skipped: +[0-9]+' "$log" | tail -1 || true)"
  [[ -n "$counts" ]] || { state=FAILED; failed=1; }
  rm -f "$log"
  summary+="$(printf '%-40s %-7s %s' "$label" "$state" "$counts")"$'\n'
}
has_core_tests=0
for suite in "$@"; do
  norm="${suite%/}"
  [[ "$norm" == "tests/Clef.Pdf.Tests" ]] && has_core_tests=1
  run_suite "$norm" "$norm"
done
if [[ "$has_core_tests" == 1 ]]; then
  run_suite "tests/Clef.Pdf.Tests (netstandard2.0)" tests/Clef.Pdf.Tests -p:ClefLibraryFramework=netstandard2.0
fi
echo
printf '%s' "$summary"
exit $failed
