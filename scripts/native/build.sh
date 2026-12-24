#!/usr/bin/env bash
# Builds the native clef_writer shared library from a direct Stave `kind = "lib"` object (`host = "hooks"`).
# usage: build.sh [rid ...]   (default: linux-x64 linux-musl-x64)
# Output: native/bin/<rid>/libclef_writer.so
# env: OPT=-O2  TAG=suffix  JOBS=n  FRAME_MAX=bytes  X64_CPU=x86_64_v2  EXTRA_CFLAGS  LDEXTRA
#      WORK=directory instead of .tmp/native  BIN=directory instead of native/bin
#      STAVE_TARGET=x86_64-linux-v2  ENGINE_ANY=1 to reuse .tmp/native/clef_writer-<target>.o without freshness check
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WORK="${WORK:-$ROOT/.tmp/native}"
BIN="${BIN:-$ROOT/native/bin}"
ZIG="$ROOT/.tools/zig-0.17.1/zig"
OPT="${OPT:--O2}"
TAG="${TAG:-}"
JOBS="${JOBS:-$(getconf _NPROCESSORS_ONLN)}"
FRAME_MAX="${FRAME_MAX:-20480}"
ALL="linux-x64 linux-musl-x64"
# HarfBuzz uses X64_CPU; all C host/wrapper code and the link step use plain x86_64 so clefw_init can verify CPU support first.
X64_CPU="${X64_CPU:-x86_64_v2}"
STAVE_TARGET="${STAVE_TARGET:-x86_64-linux-v2}"
ENGINE_OBJ="$WORK/clef_writer-$STAVE_TARGET.o"

sha() { (if command -v sha256sum >/dev/null; then sha256sum; else shasum -a 256; fi) | cut -d' ' -f1; }

sources_digest() {
  python3 - "$ROOT" <<'PY'
import hashlib, os, sys
root = sys.argv[1]
roots = ["engine/stave.lock", "engine/stave.toml", "engine/src", "imaging/stave.toml", "imaging/src", "packages"]
files = []
for src in roots:
    p = os.path.join(root, src)
    if os.path.isfile(p):
        files.append(src)
    for folder, _, names in os.walk(p):
        files += [os.path.relpath(os.path.join(folder, n), root).replace(os.sep, "/") for n in names if n.endswith((".stv", ".toml"))]
lines = []
for name in sorted(files):
    with open(os.path.join(root, name), "rb") as f:
        data = f.read().replace(b"\r\n", b"\n")
    lines.append(f"{hashlib.sha256(data).hexdigest()}  {name}\n")
print(hashlib.sha256("".join(lines).encode()).hexdigest())
PY
}

ensure_engine() {
  local need=0
  if [[ ! -f "$ENGINE_OBJ" ]]; then
    need=1
  elif [[ "${ENGINE_ANY:-0}" != 1 ]]; then
    if [[ ! -f "$ENGINE_OBJ.sources" ]]; then
      need=1
    else
      local want_src got_src want_obj got_obj
      want_src="$(sed -n 's/^sources=//p' "$ENGINE_OBJ.sources")"
      want_obj="$(sed -n 's/^object=//p' "$ENGINE_OBJ.sources")"
      got_src="$(sources_digest)"
      got_obj="$(sha < "$ENGINE_OBJ")"
      [[ "$want_src" == "$got_src" && "$want_obj" == "$got_obj" ]] || need=1
    fi
  fi
  if [[ "$need" == 1 ]]; then
    echo "clef_writer: rebuilding $ENGINE_OBJ"
    "$ROOT/engine/build.sh" "$STAVE_TARGET" "$ENGINE_OBJ"
  fi
}

now() { node -p 'Date.now()'; }

build() {
  local rid="$1" out="libclef_writer.so"
  local -a cc ld
  local -a elf=(-shared -Wl,-soname,libclef_writer.so -Wl,--gc-sections -Wl,-z,relro -Wl,-z,now -Wl,-z,noexecstack -Wl,-z,nodelete "-Wl,--version-script=$ROOT/native/src/clef_writer.vers" -s)
  case "$rid" in
    linux-x64) cc=("$ZIG" cc -target x86_64-linux-gnu.2.17 -mcpu=x86_64 -fno-sanitize=undefined); ld=("${elf[@]}") ;;
    linux-musl-x64) cc=("$ZIG" cc -target x86_64-linux-musl -mcpu=x86_64 -fno-sanitize=undefined); ld=("${elf[@]}") ;;
    osx-arm64|osx-x64|linux-arm64|linux-musl-arm64|win-x64|win-arm64)
      echo "error: Stave native-lib target for $rid is not available yet (supported: $ALL)" >&2
      exit 1 ;;
    *) echo "error: unknown rid $rid (supported: $ALL)" >&2; exit 1 ;;
  esac

  ensure_engine
  local engine_sha
  engine_sha="$(sha < "$ENGINE_OBJ")"

  X64_CPU="$X64_CPU" OBJ_ROOT="$WORK/fonts-$X64_CPU" "$ROOT/scripts/harfbuzz/build.sh" "$rid"
  local -a fonts=("$WORK/fonts-$X64_CPU/$rid"/*.o)

  local needs_sse42=1
  [[ "$X64_CPU" == x86_64 ]] && needs_sse42=0
  local -a cflags=(
    -std=gnu11 "$OPT" -g0 -DNDEBUG -fPIC -fvisibility=hidden -ffunction-sections -fdata-sections
    -fno-strict-aliasing -ffp-contract=off -fno-math-errno -Wno-everything
    "-Wframe-larger-than=$FRAME_MAX" -Werror=frame-larger-than -Werror=implicit-function-declaration
    "-ffile-prefix-map=$ROOT=." "-DCLEF_NEEDS_SSE42=$needs_sse42"
    "-DCLEF_ENGINE_SHA256=\"$engine_sha\"" "-DCLEF_RID=\"$rid\""
    "-I$ROOT/native/include" "-I$ROOT/native/src" "-I$ROOT/native/harfbuzz" "-I$ROOT/.tools/harfbuzz-7.3.0/src"
  )
  if [[ -n "${EXTRA_CFLAGS:-}" ]]; then
    read -r -a extra_arr <<< "$EXTRA_CFLAGS"
    cflags+=("${extra_arr[@]}")
  fi
  local -a ldextra=()
  if [[ -n "${LDEXTRA:-}" ]]; then
    read -r -a ldextra <<< "$LDEXTRA"
  fi

  local obj="$WORK/obj/writer-$rid$TAG" dest="$BIN/$rid$TAG"
  [[ -n "$TAG" ]] && dest="$WORK/variants/writer-$rid$TAG"
  local own=(
    "$ROOT/native/src/clef_host.c"
    "$ROOT/native/src/clef_writer.c"
    "$ROOT/native/src/clef_table.c"
    "$ROOT/native/src/clef_share.c"
    "$ROOT/native/src/clef_zip.c"
    "$ROOT/imaging/native/clef_imaging.c"
  )

  rm -rf "$obj" "$dest"; mkdir -p "$obj" "$dest"
  local t0 t1 t2
  t0="$(now)"
  local -a pids=()
  for src in "${own[@]}"; do
    local o="$obj/$(basename "$src" .c).o"
    "${cc[@]}" "${cflags[@]}" -c "$src" -o "$o" &
    pids+=($!)
    if (( ${#pids[@]} >= JOBS )); then
      wait "${pids[0]}"
      pids=("${pids[@]:1}")
    fi
  done
  for pid in "${pids[@]}"; do wait "$pid"; done
  t1="$(now)"
  "${cc[@]}" "${ld[@]}" ${ldextra[@]+"${ldextra[@]}"} "$obj"/*.o "$ENGINE_OBJ" "${fonts[@]}" -o "$dest/$out"
  t2="$(now)"
  # No path of the build machine may end up in the file (fixed-string matching avoids regex edge cases and short usernames).
  local user_name
  user_name="$(id -un)"
  local -a forbidden=(-e "$ROOT" -e "$HOME" -e "/Users/" -e "/home/" -e ".tmp/")
  if (( ${#user_name} > 3 )); then
    forbidden+=(-e "/Users/$user_name" -e "/home/$user_name")
  fi
  if strings -a "$dest/$out" | grep -F -i -m 5 "${forbidden[@]}"; then
    echo "error: $out for $rid contains build paths (above)" >&2; exit 1
  fi
  echo "writer $rid$TAG $OPT: compile $((t1 - t0)) ms (jobs=$JOBS), link $((t2 - t1)) ms, $(wc -c < "$dest/$out" | tr -d ' ') bytes (engine=${engine_sha:0:12})"
}

for rid in ${@:-$ALL}; do build "$rid"; done
