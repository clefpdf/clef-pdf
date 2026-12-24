#!/usr/bin/env bash
# Checks x64 builds of libclef_writer.so:
# 1. Zero post-SSE2 instructions in C host/wrapper code outside the Stave engine and HarfBuzz.
# 2. Zero stave_* (or legacy w2c_* regression-guard) dynamic symbols exported by libclef_writer.so.
# usage: check-x64.sh [rid ...]   (default: linux-x64 linux-musl-x64)
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WORK="${WORK:-$ROOT/.tmp/native}"
BIN="${BIN:-$ROOT/native/bin}"
X64_CPU="${X64_CPU:-x86_64_v2}"
# SSE3, SSSE3, SSE4, POPCNT, AVX, BMI and others. Not TZCNT: older CPUs run it as BSF.
BEYOND='[[:space:]](v[a-z0-9]+|p(shufb|alignr|abs[bwd]|maddubsw|mulhrsw|h(add|sub)s?[wd]|blend[a-z]*|insr[bdq]|extr[bdq]|min(sb|sd|uw|ud)|max(sb|sd|uw|ud)|mov[sz]x[a-z]+|mulld|muldq|test|ackusdw|cmpeqq|cmpgtq|cmp[ei]str[im])|round[ps][sd]|blendv?p[sd]|dpp[sd]|insertps|extractps|popcnt[wlq]?|crc32[bwlq]?|lzcnt[wlq]?|andn[lq]|blsr[lq]?|blsi[lq]?|blsmsk[lq]?|bextr[lq]?|sh[lr]x[lq]?|sarx[lq]?|rorx[lq]?|mulx[lq]?|pdep[lq]?|pext[lq]?|movbe[wlq]?|h?addsubp[sd]|haddp[sd]|movddup|movs[hl]dup|lddqu)([[:space:]]|$)'

OBJDUMP=""
if command -v objdump >/dev/null 2>&1; then
  OBJDUMP=objdump
elif command -v llvm-objdump >/dev/null 2>&1; then
  OBJDUMP=llvm-objdump
else
  echo "error: objdump or llvm-objdump is required" >&2
  exit 1
fi

count_file() { "$OBJDUMP" -d --no-show-raw-insn "$1" | grep -E -c "$BEYOND" || true; }

check_syms() {
  local so="$1" bad=""
  if command -v readelf >/dev/null 2>&1; then
    bad="$(readelf --dyn-syms -W "$so" | awk '$4 != "UND" && $7 != "UND" && ($8 ~ /^stave_/ || $8 ~ /^w2c_/) {print $8}')"
  elif command -v nm >/dev/null 2>&1; then
    bad="$(nm -D --defined-only "$so" | awk '$3 ~ /^stave_/ || $3 ~ /^w2c_/ {print $3}')"
  elif command -v llvm-nm >/dev/null 2>&1; then
    bad="$(llvm-nm -D --defined-only "$so" | awk '$3 ~ /^stave_/ || $3 ~ /^w2c_/ {print $3}')"
  else
    bad="$(python3 - "$so" <<'PY'
import sys, struct
data = open(sys.argv[1], "rb").read()
assert data[:4] == b"\x7fELF" and data[4] == 2
e_shoff = struct.unpack_from("<Q", data, 40)[0]
e_shentsize, e_shnum = struct.unpack_from("<HH", data, 58)
secs = [struct.unpack_from("<IIQQQQIIQQ", data, e_shoff + i * e_shentsize) for i in range(e_shnum)]
for sh in secs:
    if sh[1] == 11:  # SHT_DYNSYM
        off, size, link, entsize = sh[4], sh[5], sh[6], sh[9]
        strtab = secs[link]
        strings = data[strtab[4]:strtab[4] + strtab[5]]
        for p in range(off, off + size, entsize):
            st_name, _, _, st_shndx = struct.unpack_from("<IBBH", data, p)
            if st_shndx != 0:
                end = strings.find(b"\0", st_name)
                name = strings[st_name:end].decode("utf-8", "replace")
                if name.startswith(("stave_", "w2c_")):
                    print(name)
PY
)"
  fi
  if [[ -n "$bad" ]]; then
    echo "error: $so exports forbidden dynamic symbols:" >&2
    echo "$bad" >&2
    exit 1
  fi
}

for rid in ${@:-linux-x64 linux-musl-x64}; do
  so="$BIN/$rid/libclef_writer.so"
  [[ -f "$so" ]] || { echo "error: missing $so; run scripts/native/build.sh $rid" >&2; exit 1; }
  total=0
  for o in "$WORK/obj/writer-$rid"/*.o "$WORK/fonts-$X64_CPU/$rid"/*.o; do
    [[ -f "$o" ]] || continue
    [[ "$(basename "$o")" == "clef_harfbuzz.o" ]] && continue
    n="$(count_file "$o")"
    if [[ "$n" != 0 ]]; then
      echo "error: $(basename "$o") ($rid) has $n instructions beyond SSE2:" >&2
      "$OBJDUMP" -d --no-show-raw-insn "$o" | grep -E "$BEYOND" | head -20 >&2
      total=$((total + n))
    fi
  done
  [[ "$total" == 0 ]] || exit 1
  full="$(count_file "$so")"
  [[ "$full" -gt 0 ]] || { echo "error: the pattern finds nothing in $so" >&2; exit 1; }
  check_syms "$so"
  echo "$rid: 0 instructions beyond SSE2 outside the engine/HarfBuzz ($full in full .so); 0 stave_*/w2c_* dynamic symbols"
done
