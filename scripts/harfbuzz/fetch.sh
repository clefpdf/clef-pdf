#!/usr/bin/env bash
# Downloads the HarfBuzz 7.3.0 release source into .tools/harfbuzz-7.3.0 (gitignored).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
TOOLS="$ROOT/.tools"
VERSION=7.3.0
SHA=20770789749ac9ba846df33983dbda22db836c70d9f5d050cb9aa5347094a8fb
URL="https://github.com/harfbuzz/harfbuzz/releases/download/$VERSION/harfbuzz-$VERSION.tar.xz"
DEST="$TOOLS/harfbuzz-$VERSION"

if [[ -f "$DEST/.sha256" && "$(cat "$DEST/.sha256")" == "$SHA" ]]; then echo "ready: ${DEST#"$ROOT/"}"; exit 0; fi
mkdir -p "$TOOLS"
stage="$(mktemp -d "$TOOLS/stage.XXXXXX")"
trap 'rm -rf "$stage"' EXIT
curl -fsSL --retry 3 -o "$stage/archive" "$URL"
got="$( (command -v sha256sum >/dev/null && sha256sum "$stage/archive" || shasum -a 256 "$stage/archive") | cut -d' ' -f1)"
if [[ "$got" != "$SHA" ]]; then echo "error: sha256 mismatch: expected $SHA, got $got" >&2; exit 1; fi
mkdir "$stage/out"
tar -xf "$stage/archive" -C "$stage/out" --strip-components=1
echo "$SHA" > "$stage/out/.sha256"
rm -rf "$DEST"; mv "$stage/out" "$DEST"
echo "ready: ${DEST#"$ROOT/"}"
