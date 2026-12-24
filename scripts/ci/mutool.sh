#!/bin/sh
# mutool for the tests in GitHub Actions, where the workflow gives its path as MUTOOL. Debian and Ubuntu build MuPDF without ICC, and it says so
# for every file; the tests take each warning as a fault of the file.
errors=$(mktemp)
"${MUTOOL_PROGRAM:-/usr/bin/mutool}" "$@" 2>"$errors"
code=$?
grep -v 'ICC support is not available' "$errors" >&2
rm -f "$errors"
exit $code
