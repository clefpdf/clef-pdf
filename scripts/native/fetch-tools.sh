#!/usr/bin/env bash
# Downloads the pinned native toolchain into .tools/ (gitignored). Nothing is installed system-wide.
#   zig - clang + lld + libc headers + compiler runtime code for cross compiling (MIT)
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
TOOLS="$ROOT/.tools"
ZIG_VERSION=0.17.1

case "$(uname -s)-$(uname -m)" in
  Darwin-arm64)
    ZIG_HOST=aarch64-macos; ZIG_SHA=75f1bc7a1e9852f17ec9a0c1895f767c4ec56d46bc8a834920eece1d0359dd8d ;;
  Linux-x86_64)
    ZIG_HOST=x86_64-linux; ZIG_SHA=3581863e3cbcfd0fce0efc682ce7e9e93da96668a977791d356a26d2a7e9b17a ;;
  Linux-aarch64)
    ZIG_HOST=aarch64-linux; ZIG_SHA=a1546d5646eb184437918d6635ca6b762a0e889eac09cef720ee7a1ed3fe7795 ;;
  *) echo "error: no pinned tools for $(uname -s)-$(uname -m)" >&2; exit 1 ;;
esac

sha256() { if command -v sha256sum >/dev/null; then sha256sum "$1"; else shasum -a 256 "$1"; fi | cut -d' ' -f1; }

# fetch <url> <sha256> <directory name>
fetch() {
  local url="$1" sha="$2" dest="$TOOLS/$3"
  if [[ -f "$dest/.sha256" && "$(cat "$dest/.sha256")" == "$sha" ]]; then return; fi
  echo "==> $url"
  local stage; stage="$(mktemp -d "$TOOLS/stage.XXXXXX")"
  curl -fsSL --retry 3 -o "$stage/archive" "$url"
  local got; got="$(sha256 "$stage/archive")"
  if [[ "$got" != "$sha" ]]; then
    echo "error: sha256 mismatch for $url: expected $sha, got $got" >&2
    rm -rf "$stage"; exit 1
  fi
  mkdir "$stage/out"
  tar -xf "$stage/archive" -C "$stage/out" --strip-components=1
  echo "$sha" > "$stage/out/.sha256"
  rm -rf "$dest"; mv "$stage/out" "$dest"; rm -rf "$stage"
}

mkdir -p "$TOOLS"
fetch "https://ziglang.org/download/$ZIG_VERSION/zig-$ZIG_HOST-$ZIG_VERSION.tar.xz" "$ZIG_SHA" "zig-$ZIG_VERSION"
echo "tools ready in $TOOLS"
