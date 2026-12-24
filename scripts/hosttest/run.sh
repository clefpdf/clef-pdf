#!/bin/sh
# Runs the tests in this folder and prints a summary; the full output is in results/. Exit code 1 when anything failed.
# usage: run.sh [name ...]   env: JOBS=how many at the same time (default 3)
cd "$(dirname "$0")" || exit 2
here=$PWD

finish() { # name, passed or FAILED, details
    printf '%-24s %-7s %5s s  %s\n' "$1" "$2" "$(($(date +%s) - start))" "$3" >"$here/results/$1.summary"
    cat "$here/results/$1.summary"
}

if [ "${1:-}" = --one ]; then
    name=$2 start=$(date +%s) log=$here/results/$2.log
    if [ -d "suites/$name" ]; then
        # .NET stops without ICU, which small systems do not have.
        ls /usr/lib*/libicuuc* /usr/lib/*/libicuuc* 2>/dev/null | grep -q . || [ "$(uname -s)" = Darwin ] || export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
        (cd "suites/$name" && "./$name" --noheader --nocolor "--result=$here/results/$name.xml") >"$log" 2>&1
        code=$?
        counts=$(sed -n 's/^ *Test Count: \(.*\)$/\1/p' "$log" | head -1)
        case "$counts" in
            '' | 0,*) finish "$name" FAILED "exit code $code, no test ran" ;;
            *) if [ $code = 0 ]; then finish "$name" passed "$counts"; else finish "$name" FAILED "exit code $code, $counts"; fi ;;
        esac
    elif line=$(grep "^$name|" tests.txt); then
        rest=${line#*|}
        lines=$(printf %s "${rest%%|*}" | tr , '|') command=${rest#*|}
        (cd native && ./$command) >"$log" 2>&1
        code=$?
        grep -E "$lines" "$log" >"results/$name.txt"
        if [ $code != 0 ]; then finish "$name" FAILED "exit code $code: $(tail -1 "$log")"
        elif ! cmp -s "results/$name.txt" "expected/$name.txt"; then finish "$name" FAILED "not the results of the computer that made this bundle: compare results/$name.txt with expected/$name.txt"
        else finish "$name" passed "exit code 0, $(wc -l <"expected/$name.txt" | tr -d ' ') lines are the same"; fi
    else
        finish "$name" FAILED "there is no such test"
    fi
    exit 0
fi

rm -rf results
mkdir results
[ $# -gt 0 ] || set -- $(cut -d'|' -f1 tests.txt) $(ls suites)
printf '%s\n' "$@" | xargs -P "${JOBS:-3}" -n 1 sh "$here/run.sh" --one
echo
echo "== $(uname -sm)"
cat results/*.summary
passed=$(cat results/*.summary | grep -c '^[^ ]* *passed ')
echo "$passed of $# passed"
[ "$passed" = $# ]
