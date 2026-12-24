#!/usr/bin/env bash
# Makes a folder and an archive with tests that run on another computer without any tools: .tmp/hosttest-bundle/clef-tests-<rid>.tar.gz
# There, unpack with tar -xzf and start one command. It prints a summary and fails when anything failed:
#   Linux, macOS:  sh clef-tests-<rid>/run.sh
#   Windows:       powershell -ExecutionPolicy Bypass -File clef-tests-win-x64\run.ps1
# Inside: the native tests of the writer, the images and the fonts, with the output they gave on the computer that made the bundle, and the
# .NET suites with their own runtime.
#
# usage: make.sh [rid ...]   (default: linux-x64 linux-musl-x64)
#        make.sh --here      make no bundle, only run the native tests on this computer
# env: BIN=directory instead of native/bin, for the native tests   SUITES="tests/Clef.Pdf.Tests ..."
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
BIN="$(cd "${BIN:-$ROOT/native/bin}" && pwd)"
CALLS="${CALLS:+$(cd "$CALLS" && pwd)}"
SUITES="${SUITES:-tests/Clef.Pdf.Tests}"
ZIG="$ROOT/.tools/zig-0.17.1/zig"
WORK="${ROOT:?}/.tmp/hosttest-bundle"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
rm -rf "${WORK:?}"
mkdir -p "$WORK/native/images" "$WORK/native/fonts" "$WORK/expected"

case "$(uname -s)-$(uname -m)" in
  Darwin-arm64) host=osx-arm64 ;;
  Linux-x86_64) host=linux-x64 ;;
  Linux-aarch64) host=linux-arm64 ;;
  *) echo "error: cannot run the native tests here" >&2; exit 1 ;;
esac

# <rid> <directory>: the native test programs and the library
native() {
  local rid="$1" to="$2" target flags='-Wl,-rpath,$ORIGIN -Wl,-z,norelro -lpthread -lm' suffix="" libname="libclef_writer.so" library source # norelro: see scripts/native/test-linux.sh
  case "$rid" in
    linux-x64) target=x86_64-linux-gnu.2.17 ;;
    linux-arm64) target=aarch64-linux-gnu.2.17 ;;
    linux-musl-x64) target=x86_64-linux-musl ;;
    osx-arm64) target=aarch64-macos.11.0; flags="-Wl,-rpath,@executable_path"; libname="libclef_writer.dylib" ;;
    win-x64) target=x86_64-windows-gnu; flags=""; suffix=.exe; libname="clef_writer.dll" ;;
    *) echo "error: no bundle for $rid" >&2; exit 1 ;;
  esac
  mkdir -p "$to"
  library="$BIN/$rid/$libname"
  [[ -f "$library" ]] || { echo "error: missing $library" >&2; exit 1; }
  cp "$library" "$to/"
  "$ZIG" cc -target "$target" -O2 -D_GNU_SOURCE -fno-sanitize=undefined -I"$ROOT/native/include" -I"$ROOT/native/src" "$ROOT"/native/{src/clef_table,test/table_test}.c $flags -o "$to/table_test$suffix"
  for source in native/test/writer_test.c native/test/zip_test.c tests/Imaging/imaging_test.c native/harfbuzz/test/font_test.c; do
    "$ZIG" cc -target "$target" -dynamic -O2 -D_GNU_SOURCE -fno-sanitize=undefined -I"$ROOT/native/include" "$ROOT/$source" "$library" $flags -o "$to/$(basename "$source" .c)$suffix"
  done
  rm -f "${to:?}"/*.pdb "${to:?}"/*.lib
}

# ---- Data and list of the native tests: name|lines that must be the same everywhere|program and arguments
# (The lines of fonts-threads depend on the timing, so there only the exit code counts.)

cd "$WORK/native"
cp -R "$ROOT/tests/Imaging/Data/." images/
cp "$ROOT"/tests/Clef.Pdf.Tests/Fonts/*.ttf fonts/
"$ROOT/scripts/harfbuzz/fetch.sh" >/dev/null
HB="$ROOT/.tools/harfbuzz-7.3.0/test"
cp "$HB"/api/fonts/{test_glyphs-glyf_colr_1_variable,chromacheck-cbdt,sbix}.ttf "$HB/subset/data/fonts/colr-table.ttf" fonts/
node "$ROOT/scripts/harfbuzz/woff.mjs" fonts/Lato-Regular.ttf fonts/Lato-Regular.woff
cp "$ROOT/native/harfbuzz/test/corpus.txt" .
export LC_ALL=C
fonts="$(echo fonts/*)"
if [[ -n "$CALLS" ]]; then mkdir calls; cp "$CALLS"/*.calls calls/; fi
{
  echo "table|^table|table_test 5"
  echo "writer|hash,^fuzz|writer_test - 20000 1"
  echo "zip|^zip|zip_test ."
  echo "images|^images|imaging_test 5000 1 $(echo images/*/*)"
  echo "fonts-api|.|font_test api fonts/Lato-Regular.ttf - corpus.txt"
  echo "fonts-dump|.|font_test dump corpus.txt $fonts"
  echo "fonts-threads|^WRONG|font_test threads corpus.txt 16 10 $fonts"
  echo "fonts-close|^close|font_test close corpus.txt 16 5000 fonts/Lato-Regular.ttf fonts/colr-table.ttf fonts/Lato-Regular.woff"
  echo "fonts-damaged|^fuzz|font_test fuzz corpus.txt 1 200 $fonts"
  echo "fonts-documents|^embed|font_test embed corpus.txt 1 5 $fonts"
  echo "fonts-colors|.|font_test colors colors.pdf 0 fonts/test_glyphs-glyf_colr_1_variable.ttf fonts/colr-table.ttf fonts/sbix.ttf"
} > "$WORK/tests.txt"

echo "== native tests on this computer ($host)"
cp -R "$WORK/native" "$WORK/host"
native "$host" "$WORK/host"
while IFS='|' read -r name lines command; do
  (cd "$WORK/host" && ./$command) > "$WORK/$name.log" 2>&1 || { tail -5 "$WORK/$name.log" >&2; echo "error: $name fails here" >&2; exit 1; }
  grep -E "${lines//,/|}" "$WORK/$name.log" > "$WORK/expected/$name.txt" || true
  echo "$name: $(wc -l < "$WORK/expected/$name.txt" | tr -d ' ') lines to compare"
done < "$WORK/tests.txt"
for zip in some many; do  # for other programs too
  unzip -tq "$WORK/host/$zip.zip"
  python3 -I -m zipfile -t "$WORK/host/$zip.zip" > "$WORK/zip.log"
  unzip -p "$WORK/host/$zip.zip" | cmp - "$WORK/host/$zip.raw"
done

[[ "${1:-}" != --here ]] || exit 0

# ---- Bundles

for rid in ${@:-linux-x64 linux-musl-x64}; do
  echo "== $rid"
  out="$WORK/clef-tests-$rid"
  mkdir "$out"
  cp "$HERE/run.sh" "$HERE/run.ps1" "$WORK/tests.txt" "$out/"
  cp -R "$WORK/expected" "$WORK/native" "$out/"
  native "$rid" "$out/native"
  for suite in $SUITES; do
    project="$(basename "$ROOT/$suite"/*.csproj .csproj)"
    for tfm in net8.0 net10.0; do
      dotnet publish "$ROOT/$suite" -c Release -f "$tfm" -r "$rid" --self-contained --artifacts-path "$WORK/artifacts-$rid-$tfm" -o "$out/suites/$project-$tfm" -v q -nologo \
        -p:HostTestProject="$project" -p:GenerateProgramFile=false -p:CustomAfterMicrosoftCommonTargets="$HERE/HostTest.targets" \
        -p:ClefTargetRuntime="$rid" -p:ClefNativeDirectory="$BIN" -p:PathMap="$ROOT=/_" -p:EnableSourceLink=false > "$WORK/publish.log" 2>&1 ||
        { grep -E 'error' "$WORK/publish.log" | sort -u | head >&2; echo "error: dotnet publish $suite ($tfm)" >&2; exit 1; }
    done
  done
  # Every suite has the same runtime: one copy in the archive.
  python3 - "$out" <<'PY'
import hashlib, os, sys
seen = {}
for folder, _, names in os.walk(sys.argv[1]):
    for name in names:
        path = os.path.join(folder, name)
        if os.path.getsize(path) > 4096:
            with open(path, "rb") as file:
                key = hashlib.sha256(file.read()).digest(), os.stat(path).st_mode
            if seen.setdefault(key, path) != path:
                os.remove(path)
                os.link(seen[key], path)
PY
  # Our own files. Those of other packages contain paths of the people who built them.
  find "$out/suites" -type f -name 'Clef.*' -print0 |
    xargs -0 python3 "$ROOT/scripts/check-personal-data.py" "$out/tests.txt" "$out/expected"
  COPYFILE_DISABLE=1 tar -C "$WORK" $([[ "$host" == osx-* ]] && echo --no-xattrs --no-mac-metadata) -czf "$out.tar.gz" "clef-tests-$rid"
  echo "$out.tar.gz: $(($(wc -c < "$out.tar.gz") / 1048576)) MiB"
done
