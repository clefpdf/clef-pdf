#!/usr/bin/env bash
# Builds the PDF writer as a native Stave object (`kind = "lib"`, `host = "hooks"`).
# Usage: engine/build.sh [stave-target] [out.o]
# Sources are staged under a neutral path (/tmp/clef-pdf-src) so no host paths or usernames leak
# into the object's panic location strings. On Linux-x86_64 it runs directly; on other hosts (e.g. macOS)
# it runs inside the Lima VM.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TARGET="${1:-x86_64-linux-v2}"
OUT="${2:-$ROOT/.tmp/native/clef_writer-$TARGET.o}"
. "$ROOT/scripts/engine/stave.sh"
REMOTE="/tmp/clef_writer_$$.o"
STAGE="/tmp/clef-pdf-src"

sha256() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$1" | cut -d' ' -f1
  else
    shasum -a 256 "$1" | cut -d' ' -f1
  fi
}

mkdir -p "$(dirname "$OUT")"
if [[ "$STAVE_HOST" == "Linux-x86_64" ]]; then
  trap 'rm -f "$OUT.raw"' EXIT
else
  command -v limactl >/dev/null || { echo "error: the engine must be compiled, which needs the Stave compiler in a Lima VM (limactl)" >&2; exit 1; }
  trap 'limactl shell "$VM" -- rm -f "$REMOTE" >/dev/null 2>&1 || true; rm -f "$OUT.raw"' EXIT
fi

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

stream_sources() {
  python3 - "$ROOT" <<'PY'
import os, sys, tarfile
root = sys.argv[1]
with tarfile.open(fileobj=sys.stdout.buffer, mode="w|") as tf:
    for top in ("engine", "imaging", "packages"):
        base = os.path.join(root, top)
        for dirpath, dirnames, filenames in os.walk(base):
            dirnames[:] = sorted(d for d in dirnames if not d.startswith(".") and d != "test")
            for fn in sorted(filenames):
                if not fn.startswith("."):
                    full = os.path.join(dirpath, fn)
                    rel = os.path.relpath(full, root).replace(os.sep, "/")
                    tf.add(full, arcname=rel)
PY
}

SOURCES="$(sources_digest)"
if [[ "$STAVE_HOST" == "Linux-x86_64" ]]; then
  stream_sources | flock /tmp/clef-pdf-src.lock bash -c '
    set -euo pipefail
    stave="$1"; std="$2"; target="$3"; stage="$4"; out="$5"
    rm -rf "$stage" && mkdir -p "$stage"
    trap '\''rm -rf "$stage"'\'' EXIT
    tar -xf - -C "$stage"
    (cd /tmp && STAVE_STD_DIR="$std" "$stave" build --release --target "$target" "$stage/engine" -o "$out")
  ' _ "$STAVE" "$STAVE_STD_DIR" "$TARGET" "$STAGE" "$OUT.raw"
else
  stream_sources | limactl shell --workdir /tmp "$VM" -- bash -c '
    set -euo pipefail
    stave="${1/#\$HOME/$HOME}"; std="$2"; target="$3"; stage="$4"; remote="$5"
    flock /tmp/clef-pdf-src.lock bash -c '\''
      set -euo pipefail
      stave="$1"; std="$2"; target="$3"; stage="$4"; remote="$5"
      rm -rf "$stage" && mkdir -p "$stage"
      trap "rm -rf \"$stage\"" EXIT
      tar -xf - -C "$stage"
      STAVE_STD_DIR="$std" "$stave" build --release --target "$target" "$stage/engine" -o "$remote"
    '\'' _ "$stave" "$std" "$target" "$stage" "$remote"
  ' _ "$STAVE" "$STAVE_STD_DIR" "$TARGET" "$STAGE" "$REMOTE"
  limactl shell --workdir /tmp "$VM" -- cat "$REMOTE" > "$OUT.raw"
fi

[[ "$(sources_digest)" == "$SOURCES" ]] || { echo "error: the sources changed while they were compiled" >&2; exit 1; }
mv "$OUT.raw" "$OUT"
OBJ_SHA="$(sha256 "$OUT")"
printf 'target=%s\nobject=%s\nsources=%s\n' "$TARGET" "$OBJ_SHA" "$SOURCES" > "$OUT.sources"
echo "$OUT: $(wc -c < "$OUT" | tr -d ' ') bytes (sha256=${OBJ_SHA:0:12})"
