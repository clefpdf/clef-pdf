#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
. "$ROOT/scripts/engine/stave.sh"

if [[ "$STAVE_HOST" != "Linux-x86_64" ]] && ! command -v limactl >/dev/null 2>&1; then
    echo "error: limactl is required to run Linux stave compiler binary" >&2
    exit 1
fi

run_stave() {
    if [[ "$STAVE_HOST" == "Linux-x86_64" ]]; then
        (cd /tmp && STAVE_STD_DIR="$STAVE_STD_DIR" "$STAVE" "$@")
    else
        local args=""
        local a
        for a in "$@"; do
            args+=" $(printf '%q' "$a")"
        done
        limactl shell --workdir /tmp "$VM" -- bash -c "STAVE_STD_DIR=$(printf '%q' "$STAVE_STD_DIR") $STAVE$args"
    fi
}

mkdir -p "$ROOT/.tmp"
export TMPDIR="$ROOT/.tmp"

PKGS=(
    "$ROOT/packages/flate"
    "$ROOT/packages/fax"
    "$ROOT/packages/mq"
    "$ROOT/packages/jbig2"
    "$ROOT/packages/jpx"
    "$ROOT/packages/jpeg"
    "$ROOT/packages/png"
    "$ROOT/packages/font"
    "$ROOT/packages/crypto"
    "$ROOT/packages/pdf"
    "$ROOT/cli"
    "$ROOT/imaging"
    "$ROOT/engine"
)

echo "==> stave fmt --check"
for pkg in "${PKGS[@]}"; do
    run_stave fmt --check "$pkg"
done

echo "==> stave check"
for pkg in "${PKGS[@]}"; do
    run_stave check "$pkg"
done

echo "==> stave dup (baseline check)"
if [[ "${STAVE_BLESS:-0}" == "1" ]]; then
    if [[ "$STAVE_HOST" == "Linux-x86_64" ]]; then
        DUP_TMP="$(mktemp "$ROOT/.tmp/clef_dup.XXXXXX")"
        trap 'rm -f "$DUP_TMP"' EXIT
        run_stave dup "$ROOT/cli" --target x86_64-linux --write-baseline "$DUP_TMP"
        mv "$DUP_TMP" "$ROOT/scripts/dup-baseline.txt"
        trap - EXIT
    else
        LIMA_DUP_TMP="/tmp/clef_dup_$$.txt"
        trap 'limactl shell --workdir /tmp "$VM" -- rm -f "$LIMA_DUP_TMP" >/dev/null 2>&1 || true' EXIT
        run_stave dup "$ROOT/cli" --target x86_64-linux --write-baseline "$LIMA_DUP_TMP"
        limactl shell --workdir /tmp "$VM" -- cat "$LIMA_DUP_TMP" > "$ROOT/scripts/dup-baseline.txt"
        limactl shell --workdir /tmp "$VM" -- rm -f "$LIMA_DUP_TMP"
        trap - EXIT
    fi
else
    run_stave dup "$ROOT/cli" --target x86_64-linux --baseline "$ROOT/scripts/dup-baseline.txt"
fi

echo "==> stave run (cli)"
run_stave run "$ROOT/cli"

echo "==> stave test (x86_64-linux)"
for pkg in "${PKGS[@]}"; do
    echo "--- testing $pkg ---"
    run_stave test "$pkg"
done

echo "All checks and tests passed!"
