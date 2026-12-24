#!/usr/bin/env bash
# Runs native/harfbuzz/test/font_test.c against built clef_writer libraries that contain the font calls: on this Mac, and for the
# Linux rids in the Lima VM "default" (arm64 Debian; x64 goes through Rosetta). Each Linux rid gets a minimal root file system in
# the VM's /tmp, as in scripts/native/test-linux.sh; it is removed at the end. All output must be the same as on the Mac.
# usage: test.sh [rid ...]   (default: osx-arm64 and the four linux rids)
# env: BIN=directory with <rid>/libclef_writer.*   ITERATIONS=damaged files per font   SEED
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
BIN="$(cd "${BIN:-$ROOT/native/bin}" && pwd)"
ZIG="$ROOT/.tools/zig-0.17.1/zig"
CACHE="$ROOT/.tools/rootfs"
WORK="$ROOT/.tmp/harfbuzz/test"
ITERATIONS="${ITERATIONS:-500}"
SEED="${SEED:-1}"
rm -rf "$WORK"; mkdir -p "$WORK/fonts" "$CACHE"

get() { # <file> <sha256> <url>
  if [[ ! -f "$CACHE/$1" ]]; then curl -fsSL --retry 3 -o "$CACHE/$1.part" "$3"; mv "$CACHE/$1.part" "$CACHE/$1"; fi
  [[ "$(shasum -a 256 "$CACHE/$1" | cut -d' ' -f1)" == "$2" ]] || { echo "error: sha256 mismatch: $1" >&2; exit 1; }
}
ALPINE=https://dl-cdn.alpinelinux.org/alpine/v3.22/releases

# The library's fonts and the test fonts; .tools/*-fonts are there if the other test scripts have fetched them.
for f in "$ROOT"/tests/Clef.Pdf.Tests/Fonts/*.ttf "$ROOT"/.tools/{compat,bench}-fonts/*.[ot]tf; do
  [[ -f "$f" ]] && cp "$f" "$WORK/fonts/"
done
# With colors, and one as WOFF.
"$ROOT/scripts/harfbuzz/fetch.sh" >/dev/null
HB="$ROOT/.tools/harfbuzz-7.3.0/test"
cp "$HB"/api/fonts/{test_glyphs-glyf_colr_1_variable,bad_colrv1,chromacheck-cbdt,sbix}.ttf "$HB"/subset/data/fonts/{colr-table,Roboto-Variable.ABC}.ttf "$WORK/fonts/"
node "$ROOT/scripts/harfbuzz/woff.mjs" "$WORK/fonts/Lato-Regular.ttf" "$WORK/fonts/Lato-Regular.woff"
cp "$ROOT/native/harfbuzz/test/corpus.txt" "$WORK/"
echo "$(ls "$WORK/fonts" | wc -l | tr -d ' ') fonts"

cat > "$WORK/run.sh" <<'SH'
# usage: run.sh <iterations> <seed>; in the directory with the test, the fonts and the corpus
set -e
export LC_ALL=C  # the order of the files
cd "$(dirname "$0")"
./font_test api fonts/Lato-Regular.ttf - corpus.txt
./font_test dump corpus.txt fonts/* > dump.txt
./font_test threads corpus.txt 16 10 fonts/*
./font_test close corpus.txt 16 5000 fonts/Lato-Regular.ttf fonts/colr-table.ttf fonts/Lato-Regular.woff
./font_test fuzz corpus.txt "$2" "$1" fonts/*
./font_test embed corpus.txt "$2" 20 fonts/*
./font_test colors colors.pdf 0 fonts/test_glyphs-glyf_colr_1_variable.ttf fonts/colr-table.ttf fonts/sbix.ttf
SH

osx() {
  local dir="$WORK/osx-arm64"; mkdir -p "$dir"
  cp "$BIN/osx-arm64/libclef_writer.dylib" "$WORK/run.sh" "$WORK/corpus.txt" "$dir/"; cp -R "$WORK/fonts" "$dir/"
  xcrun clang -O2 -I"$ROOT/native/include" "$ROOT/native/harfbuzz/test/font_test.c" \
    "$dir/libclef_writer.dylib" -Wl,-rpath,@executable_path -o "$dir/font_test"
  bash "$dir/run.sh" "$ITERATIONS" "$SEED" | tee "$WORK/osx-arm64.log"
}

linux() { # <rid>
  local rid="$1" dir="$WORK/$1" target
  mkdir -p "$dir/test"
  case "$rid" in
    linux-arm64) target=aarch64-linux-gnu.2.17 ;;
    linux-x64) target=x86_64-linux-gnu.2.17
      get libc6.deb ba4f88f73dbc3ae9055f3c20f4523bfdbaf1ad13ff95e258924f77d20b4fbedf https://deb.debian.org/debian/pool/main/g/glibc/libc6_2.36-9+deb12u14_amd64.deb
      get alpine-x86_64.tar.gz 2d7f46af9b7e86ad64ebeba3fe9b75b62dd5b259e708afb2ab21268f627696e5 $ALPINE/x86_64/alpine-minirootfs-3.22.8-x86_64.tar.gz
      tar -xf "$CACHE/alpine-x86_64.tar.gz" -C "$dir"  # only for its shell
      tar -xOf "$CACHE/libc6.deb" 'data.tar.*' | tar -xf - -C "$dir" --exclude ./usr/share ;;
    linux-musl-arm64) target=aarch64-linux-musl
      get alpine-aarch64.tar.gz 36091efacd083c1cf5a8c837272530bff4fc72db1fbfdef559f52de0d890bca4 $ALPINE/aarch64/alpine-minirootfs-3.22.8-aarch64.tar.gz
      tar -xf "$CACHE/alpine-aarch64.tar.gz" -C "$dir" ;;
    linux-musl-x64) target=x86_64-linux-musl
      get alpine-x86_64.tar.gz 2d7f46af9b7e86ad64ebeba3fe9b75b62dd5b259e708afb2ab21268f627696e5 $ALPINE/x86_64/alpine-minirootfs-3.22.8-x86_64.tar.gz
      tar -xf "$CACHE/alpine-x86_64.tar.gz" -C "$dir" ;;
    *) echo "error: cannot run $rid here" >&2; exit 1 ;;
  esac
  cp "$BIN/$rid/libclef_writer.so" "$WORK/run.sh" "$WORK/corpus.txt" "$dir/test/"; cp -R "$WORK/fonts" "$dir/test/"
  # norelro: see scripts/native/test-linux.sh.
  "$ZIG" cc -target "$target" -dynamic -O2 -I"$ROOT/native/include" \
    "$ROOT/native/harfbuzz/test/font_test.c" "$dir/test/libclef_writer.so" -Wl,-rpath,'$ORIGIN' -Wl,-z,norelro -lpthread -lm \
    -o "$dir/test/font_test"
  COPYFILE_DISABLE=1 tar --no-xattrs --no-mac-metadata -C "$dir" -czf "$WORK/$rid.tgz" .
  limactl shell --workdir /tmp default -- bash -s "$WORK/$rid.tgz" "$rid" "$ITERATIONS" "$SEED" "$WORK" > "$WORK/$rid.log" <<'VM'
set -euo pipefail
dir="$(mktemp -d /tmp/clef-hb.XXXXXX)"
trap 'chmod -R u+w "$dir"; rm -rf --one-file-system "$dir"' EXIT
tar -xzf "$1" -C "$dir"
if [[ "$2" == linux-arm64 ]]; then bash "$dir/test/run.sh" "$3" "$4"
else  # Rosetta needs /proc
  mkdir -p "$dir/proc" "$dir/dev"
  unshare -rmpf bash -c 'mount --rbind /proc "$1/proc" && mount --rbind /dev "$1/dev" && exec chroot "$1" /bin/sh /test/run.sh "$2" "$3"' \
    _ "$dir" "$3" "$4"
fi
echo "dump $(sha256sum < "$dir/test/dump.txt" | cut -d' ' -f1)"
VM
  cat "$WORK/$rid.log"
}

digest() { shasum -a 256 "$WORK/osx-arm64/dump.txt" | cut -d' ' -f1; }

failed=0
echo "== osx-arm64"; osx
echo "dump $(digest), $(wc -l < "$WORK/osx-arm64/dump.txt" | tr -d ' ') lines" | tee -a "$WORK/osx-arm64.log"
for rid in ${@:-linux-arm64 linux-x64 linux-musl-arm64 linux-musl-x64}; do
  [[ "$rid" == osx-arm64 ]] && continue
  echo "== $rid"; linux "$rid"
  if ! grep -q "^dump $(digest)" "$WORK/$rid.log"; then echo "DIFFERENT shaping, lookup, metrics or subset bytes on $rid"; failed=1; fi
  if [[ "$(grep -E '^(fuzz|embed|colors)' "$WORK/$rid.log")" != "$(grep -E '^(fuzz|embed|colors)' "$WORK/osx-arm64.log")" ]]; then echo "DIFFERENT results for damaged files, documents or colors on $rid"; failed=1; fi
done
exit $failed
