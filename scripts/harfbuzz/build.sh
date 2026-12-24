#!/usr/bin/env bash
# Compiles HarfBuzz and the font calls (native/harfbuzz) for linking into clef_writer.
# usage: build.sh [rid ...]   (default: all 8)
# Output: .tmp/harfbuzz/obj/<rid>/clef_harfbuzz.o and one for each native/harfbuzz/*.c
# env: HB_OPT=-Os  X64_CPU=x86_64_v2  OBJ_ROOT=directory  EXTRA_CFLAGS  STANDALONE=1 to link without clef_writer (no clefw_init check)
# Targets, CPU levels and glibc version are those of scripts/native/build.sh: X64_CPU for HarfBuzz, plain x86_64 for the calls, which
# may run before the CPU check.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
ZIG="$ROOT/.tools/zig-0.17.1/zig"
HB_OPT="${HB_OPT:--Os}"  # a third smaller than -O2 and as fast in native/harfbuzz/test
X64_CPU="${X64_CPU:-x86_64_v2}"
OBJ_ROOT="${OBJ_ROOT:-$ROOT/.tmp/harfbuzz/obj}"
ALL="osx-arm64 osx-x64 linux-x64 linux-arm64 linux-musl-x64 linux-musl-arm64 win-x64 win-arm64"

"$ROOT/scripts/harfbuzz/fetch.sh" >/dev/null
# -ffp-contract=off: the same rounding on arm64 and x64.
CFLAGS="$HB_OPT -g0 -DNDEBUG -fPIC -fvisibility=hidden -ffunction-sections -fdata-sections -ffp-contract=off -fno-math-errno
  -fno-sanitize=undefined -ffile-prefix-map=$ROOT/= -Wframe-larger-than=65536 -Werror=frame-larger-than
  -I$ROOT/.tools/harfbuzz-7.3.0/src -I$ROOT/native/include -I$ROOT/native/src -I$ROOT/native/harfbuzz ${EXTRA_CFLAGS:-}"
sources=("$ROOT"/native/harfbuzz/*.c)
if [[ "${STANDALONE:-0}" == 1 ]]; then sources+=("$ROOT/native/src/clef_table.c")
else CFLAGS="$CFLAGS -DCLEF_FONT_READY=clef_ready"; fi  # defined in native/src/clef_host.c
# No C++ runtime: nothing here throws, uses RTTI or needs guarded statics (HarfBuzz builds itself the same way).
# -ftrivial-auto-var-init=zero: with a clip box of an unknown format, ClipList::get_extents of HarfBuzz 7.3.0 returns true without
# having set the box. The result must not depend on what was on the stack.
CXXFLAGS="-ftrivial-auto-var-init=zero -std=c++11 -fno-exceptions -fno-rtti -fno-threadsafe-statics -fno-unwind-tables -fno-asynchronous-unwind-tables
  -Wno-nontrivial-memcall"

for rid in ${@:-$ALL}; do
  cpu=""; plain=""
  if [[ "$rid" == *-x64 ]]; then cpu="-mcpu=$X64_CPU"; plain="-mcpu=x86_64"; fi
  case "$rid" in
    osx-arm64) target="-target aarch64-macos.11.0" ;;
    osx-x64) target="-target x86_64-macos.10.15" ;;
    linux-x64) target="-target x86_64-linux-gnu.2.17" ;;
    linux-arm64) target="-target aarch64-linux-gnu.2.17" ;;
    linux-musl-x64) target="-target x86_64-linux-musl" ;;
    linux-musl-arm64) target="-target aarch64-linux-musl" ;;
    win-x64) target="-target x86_64-windows-gnu" ;;
    win-arm64) target="-target aarch64-windows-gnu" ;;
    *) echo "error: unknown rid $rid (known: $ALL)" >&2; exit 1 ;;
  esac
  obj="$OBJ_ROOT/$rid"
  mkdir -p "$obj"
  # HarfBuzz takes 15 s, so it is compiled again only when something that goes into it has changed.
  key="$(cat "$ROOT"/native/harfbuzz/{clef_harfbuzz.cc,clef_plans.h} "$ROOT/.tools/harfbuzz-7.3.0/.sha256" <(echo "$target $cpu $CFLAGS $CXXFLAGS") | (if command -v sha256sum >/dev/null; then sha256sum; else shasum -a 256; fi) | cut -d' ' -f1)"
  if [[ ! -f "$obj/clef_harfbuzz.o" || "$(cat "$obj/key" 2>/dev/null)" != "$key" ]]; then
    rm -f "$obj/key"
    "$ZIG" c++ $target $cpu $CFLAGS $CXXFLAGS -c "$ROOT/native/harfbuzz/clef_harfbuzz.cc" -o "$obj/clef_harfbuzz.o"
    echo "$key" > "$obj/key"
  fi
  find "$obj" -name '*.o' ! -name clef_harfbuzz.o -delete
  for source in "${sources[@]}"; do
    "$ZIG" cc $target $plain $CFLAGS -std=gnu11 -Wall -Wextra -c "$source" -o "$obj/$(basename "$source" .c).o"
  done
  echo "$rid: $(cat "$obj"/*.o | wc -c | tr -d ' ') bytes of font objects"
done
