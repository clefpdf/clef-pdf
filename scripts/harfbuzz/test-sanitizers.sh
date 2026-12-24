#!/usr/bin/env bash
# Compiles HarfBuzz, native/harfbuzz and its test with Apple clang and the sanitizers and runs: damaged files with AddressSanitizer
# and UBSan, threads with ThreadSanitizer, and every allocation failing in turn with AddressSanitizer. And the test of the numbers of
# objects (native/test/table_test.c) with none, ThreadSanitizer and AddressSanitizer, with slots that are new and that are almost used up. macOS only.
# usage: test-sanitizers.sh [asan|tsan|oom|table ...]   (default: all four, at the same time)
# env: ITERATIONS=damaged files per font   SEED   WORK=directory instead of .tmp/harfbuzz/sanitizers
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WORK="${WORK:-$ROOT/.tmp/harfbuzz/sanitizers}"
"$ROOT/scripts/harfbuzz/fetch.sh" >/dev/null
HB="$ROOT/.tools/harfbuzz-7.3.0"
CORPUS="$ROOT/native/harfbuzz/test/corpus.txt"
mkdir -p "$WORK/fonts"

# The library takes these from the engine. Here zlib does the first, and the other splits before every eighth unit.
cat > "$WORK/pool.c" <<'C'
#include <stdint.h>
#include <string.h>
#include <zlib.h>
int32_t clef_inflate(const uint8_t* data, uint32_t length, uint8_t* out, uint32_t out_length);
int32_t clef_inflate(const uint8_t* data, uint32_t length, uint8_t* out, uint32_t out_length) {
  z_stream z;
  memset(&z, 0, sizeof z);
  if (inflateInit(&z) != Z_OK) return 1;
  z.next_in = (Bytef*)(uintptr_t)data; z.avail_in = length;
  z.next_out = out; z.avail_out = out_length;
  inflate(&z, Z_FINISH);
  int whole = z.avail_out == 0;
  inflateEnd(&z);
  return whole ? 0 : 7;
}
int32_t clef_split(const uint16_t* text, uint32_t length, uint32_t direction, int by_script, void* runs, uint32_t* count, uint32_t* level);
int32_t clef_split(const uint16_t* text, uint32_t length, uint32_t direction, int by_script, void* runs, uint32_t* count, uint32_t* level) {
  uint32_t* run = runs;
  *level = direction == 2;
  for (*count = 0; *count * 8 < length; ++*count) {
    uint32_t end = *count * 8 + 8;
    *run++ = end < length ? end : length;
    *run++ = (text[end - 8] >> 5) % 3 + (by_script && *count % 4 ? 256 : 0);
  }
  return 0;
}
C

for f in "$ROOT"/tests/Clef.Pdf.Tests/Fonts/*.ttf "$ROOT"/.tools/{compat,bench}-fonts/*.[ot]tf \
  "$HB"/test/api/fonts/{test_glyphs-glyf_colr_1_variable,bad_colrv1,chromacheck-cbdt,sbix}.ttf "$HB"/test/subset/data/fonts/{colr-table,Roboto-Variable.ABC}.ttf; do
  [[ -f "$f" ]] && cp "$f" "$WORK/fonts/"
done
for name in Lato-Regular LibreBarcode39-Regular; do node "$ROOT/scripts/harfbuzz/woff.mjs" "$WORK/fonts/$name.ttf" "$WORK/fonts/$name.woff"; done

compile() { # <name> <flags>
  local name="$1"; shift
  local flags=(-O1 -g -DSTANDALONE -I"$HB/src" -I"$ROOT/native/include" -I"$ROOT/native/src" -I"$ROOT/native/harfbuzz" "$@")
  xcrun clang++ "${flags[@]}" -ftrivial-auto-var-init=zero -std=c++11 -fno-exceptions -fno-rtti -fno-threadsafe-statics -w -c "$ROOT/native/harfbuzz/clef_harfbuzz.cc" -o "$WORK/$name.o"
  xcrun clang "${flags[@]}" -Wall -Wextra "$ROOT"/native/harfbuzz/*.c "$ROOT/native/src/clef_table.c" "$ROOT/native/harfbuzz/test/font_test.c" "$WORK/pool.c" "$WORK/$name.o" -lz -o "$WORK/$name"
}
run() {
  cd "$WORK"
  case "$1" in
    asan) compile asan -fsanitize=address,undefined -fno-sanitize-recover=undefined
      ./asan api fonts/Lato-Regular.ttf - "$CORPUS"
      ./asan dump "$CORPUS" fonts/* > asan-dump.txt
      ./asan close "$CORPUS" 12 2000 fonts/{Lato-Regular.ttf,LibreBarcode39-Regular.woff,Roboto-Variable.ABC.ttf}
      ./asan fuzz "$CORPUS" "${SEED:-1}" "${ITERATIONS:-300}" fonts/* ;;
    tsan) compile tsan -fsanitize=thread
      ./tsan threads "$CORPUS" 8 3 fonts/*
      ./tsan close "$CORPUS" 12 2000 fonts/{Lato-Regular.ttf,LibreBarcode39-Regular.woff,Roboto-Variable.ABC.ttf} ;;
    oom) compile oom -fsanitize=address -DCLEF_FONT_TEST_ALLOC
      ./oom oom "$CORPUS" fonts/{Lato-Regular.ttf,LibreBarcode39-Regular.woff,colr-table.ttf,Roboto-Variable.ABC.ttf} ;;
    table) local flags first
      for flags in -O2 "-O1 -g -fsanitize=thread" "-O1 -g -fsanitize=address,undefined -fno-sanitize-recover=undefined"; do
        for first in "" -DFIRST_GENERATION=0xFFFFFFF0u; do
          echo "table_test $flags $first"
          xcrun clang $flags $first -Wall -Wextra -I"$ROOT/native/include" -I"$ROOT/native/src" "$ROOT"/native/{src/clef_table,test/table_test}.c -o table
          ./table 5
        done
      done ;;
    *) echo "error: unknown test $1" >&2; exit 1 ;;
  esac
}

jobs=()
for name in ${@:-asan tsan oom table}; do (run "$name") > "$WORK/$name.log" 2>&1 & jobs+=("$!:$name"); done
failed=0
for job in "${jobs[@]}"; do
  wait "${job%%:*}" || { echo "FAILED: ${job#*:}"; failed=1; }
  echo "== ${job#*:}"; tail -n 40 "$WORK/${job#*:}.log"
done
exit $failed
