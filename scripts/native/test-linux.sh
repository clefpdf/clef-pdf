#!/usr/bin/env bash
# Runs the native and .NET tests of the Linux x64 builds inside the Lima VM "default" (arm64 Debian; x64
# goes through Rosetta). Each rid gets its own minimal root filesystem in the VM's /tmp, entered with
# an unprivileged user namespace, so nothing is installed in the VM. Everything is removed at the end.
# usage: test-linux.sh [rid ...]   (default: linux-x64 linux-musl-x64)
# env: TESTS="table writer imaging zip font dotnet"  FUZZ=20000  SEED=1  IMAGES=5000  BIN=directory instead of native/bin
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
CACHE="$ROOT/.tools/rootfs"
ZIG="$ROOT/.tools/zig-0.17.1/zig"
BIN="${BIN:-$ROOT/native/bin}"
TESTS="${TESTS:-table writer imaging zip font dotnet}"
ALPINE=https://dl-cdn.alpinelinux.org/alpine/v3.22
DEBIAN=https://deb.debian.org/debian/pool/main/g
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
mkdir -p "$CACHE"

sha256() { (if command -v sha256sum >/dev/null; then sha256sum "$1"; else shasum -a 256 "$1"; fi) | cut -d' ' -f1; }

get() { # <file> <sha256> <url>
  if [[ ! -f "$CACHE/$1" ]]; then curl -fsSL --retry 3 -o "$CACHE/$1.part" "$3"; mv "$CACHE/$1.part" "$CACHE/$1"; fi
  [[ "$(sha256 "$CACHE/$1")" == "$2" ]] || { echo "error: sha256 mismatch: $1" >&2; rm "$CACHE/$1"; exit 1; }
}

alpine() { # <arch> <rootfs sha> <libgcc sha> <libstdc++ sha> <dest>
  get "alpine-$1.tar.gz" "$2" "$ALPINE/releases/$1/alpine-minirootfs-3.22.8-$1.tar.gz"
  get "libgcc-$1.apk" "$3" "$ALPINE/main/$1/libgcc-14.2.0-r6.apk"
  get "libstdc++-$1.apk" "$4" "$ALPINE/main/$1/libstdc%2B%2B-14.2.0-r6.apk"
  tar -xf "$CACHE/alpine-$1.tar.gz" -C "$5"
  tar -xf "$CACHE/libgcc-$1.apk" -C "$5" usr; tar -xf "$CACHE/libstdc++-$1.apk" -C "$5" usr
}
debian_x64() { # <dest>
  get libc6.deb ba4f88f73dbc3ae9055f3c20f4523bfdbaf1ad13ff95e258924f77d20b4fbedf "$DEBIAN/glibc/libc6_2.36-9+deb12u14_amd64.deb"
  get libgcc.deb 3016e62cb4b7cd8038822870601f5ed131befe942774d0f745622cc77d8a88f7 "$DEBIAN/gcc-12/libgcc-s1_12.2.0-14+deb12u1_amd64.deb"
  get libstdc++.deb 5cd3171216d4ab0fc911cfe9c35509bf2dd8f47761c43b7f6a4296701551a24d "$DEBIAN/gcc-12/libstdc++6_12.2.0-14+deb12u1_amd64.deb"
  get zlib1g.deb d7dd1d1411fedf27f5e27650a6eff20ef294077b568f4c8c5e51466dc7c08ce4 "https://deb.debian.org/debian/pool/main/z/zlib/zlib1g_1.2.13.dfsg-1_amd64.deb"
  mkdir -p "$1/usr/lib" "$1/tmp" "$1/etc"; ln -s usr/lib "$1/lib"; mkdir "$1/lib64"
  printf 'root:x:0:0:root:/root:/bin/sh\n' > "$1/etc/passwd"
  local d; for d in libc6 libgcc "libstdc++" zlib1g; do tar -xOf "$CACHE/$d.deb" 'data.tar.*' | tar -xf - -C "$1" --exclude ./usr/share; done
}

# Prepare font test assets once when requested.
FONT_STAGE="$ROOT/.tmp/native/linux-fonts"
if [[ "$TESTS" == *font* ]]; then
  rm -rf "$FONT_STAGE"; mkdir -p "$FONT_STAGE/fonts"
  cp "$ROOT"/tests/Clef.Pdf.Tests/Fonts/*.ttf "$FONT_STAGE/fonts/"
  "$ROOT/scripts/harfbuzz/fetch.sh" >/dev/null
  HB="$ROOT/.tools/harfbuzz-7.3.0/test"
  cp "$HB"/api/fonts/{test_glyphs-glyf_colr_1_variable,chromacheck-cbdt,sbix}.ttf "$HB/subset/data/fonts/colr-table.ttf" "$FONT_STAGE/fonts/"
  node "$ROOT/scripts/harfbuzz/woff.mjs" "$FONT_STAGE/fonts/Lato-Regular.ttf" "$FONT_STAGE/fonts/Lato-Regular.woff"
  cp "$ROOT/native/harfbuzz/test/corpus.txt" "$FONT_STAGE/"
fi

# Publish .NET test suites once for linux-x64 when requested.
NET_STAGE="$ROOT/.tmp/native/linux-dotnet"
publish_suite() {
  local label="$1" tfm="$2" extra="${3:-}"
  local out="$NET_STAGE/$label"
  rm -rf "$out"
  dotnet publish "$ROOT/tests/Clef.Pdf.Tests" -c Release -f "$tfm" -r linux-x64 --self-contained \
    --artifacts-path "$NET_STAGE/artifacts-$label" -o "$out" -v q -nologo \
    -p:HostTestProject=Clef.Pdf.Tests -p:GenerateProgramFile=false \
    -p:CustomAfterMicrosoftCommonTargets="$ROOT/scripts/hosttest/HostTest.targets" \
    -p:ClefTargetRuntime=linux-x64 -p:ClefNativeDirectory="$BIN" \
    -p:PathMap="$ROOT=/_" -p:EnableSourceLink=false $extra
}

baseline_hashes=""
baseline_rid=""

for rid in ${@:-linux-x64 linux-musl-x64}; do
  work="$ROOT/.tmp/native/linux/$rid"; rm -rf "$work"; mkdir -p "$work/fs/smoke"
  case "$rid" in
    linux-x64) target=x86_64-linux-gnu.2.17; debian_x64 "$work/fs" ;;
    linux-musl-x64) target=x86_64-linux-musl
      alpine x86_64 2d7f46af9b7e86ad64ebeba3fe9b75b62dd5b259e708afb2ab21268f627696e5 04f3467bc967e705221a843fe4d3de5850db826e571686e0c0ed453d38cb5c59 939f7c99898f3e8154207a17f4acbe8bc40437e1bb1b43f5525620ca9e452a2e "$work/fs" ;;
    *) echo "error: unsupported rid for test-linux.sh: $rid (supported: linux-x64 linux-musl-x64)" >&2; exit 1 ;;
  esac
  so="$BIN/$rid/libclef_writer.so"
  [[ -f "$so" ]] || { echo "error: missing $so; run scripts/native/build.sh $rid" >&2; exit 1; }
  cp "$so" "$work/fs/smoke/"

  # norelro: Rosetta refuses executables with the bss-only segment lld makes next to RELRO data.
  if [[ "$TESTS" == *table* ]]; then
    "$ZIG" cc -target "$target" -dynamic -O2 -D_GNU_SOURCE -fno-sanitize=undefined -I"$ROOT/native/include" -I"$ROOT/native/src" \
      "$ROOT/native/src/clef_table.c" "$ROOT/native/test/table_test.c" -Wl,-rpath,'$ORIGIN' -Wl,-z,norelro -lpthread -o "$work/fs/smoke/table_test"
  fi
  if [[ "$TESTS" == *writer* ]]; then
    "$ZIG" cc -target "$target" -dynamic -O2 -D_GNU_SOURCE -fno-sanitize=undefined -I"$ROOT/native/include" \
      "$ROOT/native/test/writer_test.c" "$so" -Wl,-rpath,'$ORIGIN' -Wl,-z,norelro -lpthread -lm -o "$work/fs/smoke/writer_test"
  fi
  if [[ "$TESTS" == *imaging* ]]; then
    cp -R "$ROOT/tests/Imaging/Data" "$work/fs/smoke/images"
    "$ZIG" cc -target "$target" -dynamic -O2 -D_GNU_SOURCE -fno-sanitize=undefined -I"$ROOT/native/include" \
      "$ROOT/tests/Imaging/imaging_test.c" "$so" -Wl,-rpath,'$ORIGIN' -Wl,-z,norelro -lpthread -lm -o "$work/fs/smoke/imaging_test"
  fi
  if [[ "$TESTS" == *zip* ]]; then
    "$ZIG" cc -target "$target" -dynamic -O2 -D_GNU_SOURCE -fno-sanitize=undefined -I"$ROOT/native/include" \
      "$ROOT/native/test/zip_test.c" "$so" -Wl,-rpath,'$ORIGIN' -Wl,-z,norelro -o "$work/fs/smoke/zip_test"
  fi
  if [[ "$TESTS" == *font* ]]; then
    cp -R "$FONT_STAGE/fonts" "$FONT_STAGE/corpus.txt" "$work/fs/smoke/"
    "$ZIG" cc -target "$target" -dynamic -O2 -D_GNU_SOURCE -fno-sanitize=undefined -I"$ROOT/native/include" \
      "$ROOT/native/harfbuzz/test/font_test.c" "$so" -Wl,-rpath,'$ORIGIN' -Wl,-z,norelro -lpthread -lm -o "$work/fs/smoke/font_test"
  fi
  if [[ "$TESTS" == *dotnet* && "$rid" == linux-x64 ]]; then
    echo "== Publishing Clef.Pdf.Tests for linux-x64 (net8.0, net10.0, netstandard2.0)"
    rm -rf "$NET_STAGE"; mkdir -p "$NET_STAGE"
    publish_suite net8.0 net8.0
    publish_suite net10.0 net10.0
    publish_suite netstandard2.0 net8.0 "-p:ClefLibraryFramework=netstandard2.0"
    cp -R "$NET_STAGE/net8.0" "$work/fs/smoke/net8.0"
    cp -R "$NET_STAGE/net10.0" "$work/fs/smoke/net10.0"
    cp -R "$NET_STAGE/netstandard2.0" "$work/fs/smoke/netstandard2.0"
  fi

  if [[ "$(uname -s)" == Darwin ]]; then
    COPYFILE_DISABLE=1 tar --no-xattrs --no-mac-metadata -C "$work/fs" -czf "$work/fs.tgz" .
  else
    tar -C "$work/fs" -czf "$work/fs.tgz" .
  fi
  echo "== $rid"
  limactl shell default -- bash -s "$work/fs.tgz" "$rid" "${FUZZ:-20000}" "${SEED:-1}" "${IMAGES:-5000}" "$TESTS" <<'VM' | tee "$work/log"
set -euo pipefail
dir="$(mktemp -d /tmp/clef-smoke.XXXXXX)"
trap 'chmod -R u+w "$dir"; rm -rf "$dir"' EXIT
tar -xzf "$1" -C "$dir"
mkdir -p "$dir/proc" "$dir/dev"
run() {
  unshare -rmpf bash -c 'mount --rbind /proc "$1/proc" && mount --rbind /dev "$1/dev" && exec chroot "$1" "${@:2}"' _ "$dir" "$@"
}
run_in() {
  local cwd="$1"; shift
  unshare -rmpf bash -c 'mount --rbind /proc "$1/proc" && mount --rbind /dev "$1/dev" && exec python3 -c "import os, sys; root, cwd = sys.argv[1], sys.argv[2]; cmd = sys.argv[3:]; os.chroot(root); os.chdir(cwd); os.execve(cmd[0], cmd, os.environ)" "$1" "$2" "${@:3}"' _ "$dir" "$cwd" "$@"
}
tests="$6"
if [[ "$tests" == *table* ]]; then
  run /smoke/table_test 2
fi
if [[ "$tests" == *writer* ]]; then
  run /smoke/writer_test - "$3" "$4"
fi
if [[ "$tests" == *imaging* ]]; then
  files="$(cd "$dir" && ls smoke/images/*/* | sed 's|^|/|')"
  run /smoke/imaging_test "$5" "$4" $files
fi
if [[ "$tests" == *zip* ]]; then
  run /smoke/zip_test /smoke
fi
if [[ "$tests" == *font* ]]; then
  fonts="$(cd "$dir/smoke" && ls fonts/*)"
  run_in /smoke /smoke/font_test api fonts/Lato-Regular.ttf - corpus.txt >/dev/null
  run_in /smoke /smoke/font_test dump corpus.txt $fonts >/dev/null
  run_in /smoke /smoke/font_test threads corpus.txt 8 5 $fonts >/dev/null
  run_in /smoke /smoke/font_test close corpus.txt 8 1000 fonts/Lato-Regular.ttf fonts/colr-table.ttf fonts/Lato-Regular.woff >/dev/null
  run_in /smoke /smoke/font_test fuzz corpus.txt 1 100 $fonts >/dev/null
  run_in /smoke /smoke/font_test embed corpus.txt 1 3 $fonts >/dev/null
  run_in /smoke /smoke/font_test colors colors.pdf 0 fonts/test_glyphs-glyf_colr_1_variable.ttf fonts/colr-table.ttf fonts/sbix.ttf >/dev/null
  echo "font: ok"
fi
if [[ "$tests" == *dotnet* && "$2" == linux-x64 ]]; then
  for suite in net8.0 net10.0 netstandard2.0; do
    echo "--- Clef.Pdf.Tests ($suite) ---"
    DOTNET_EnableDiagnostics=0 DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 run_in "/smoke/$suite" "/smoke/$suite/Clef.Pdf.Tests" --noheader --nocolor --noresult
  done
fi
VM
  hashes="$(grep -E '^(images|zip):' "$work/log" || true)"
  if [[ -n "$hashes" ]]; then
    if [[ -z "$baseline_hashes" ]]; then
      baseline_hashes="$hashes"
      baseline_rid="$rid"
    elif [[ "$hashes" != "$baseline_hashes" ]]; then
      echo "error: $rid gave different images:/zip: hashes than $baseline_rid" >&2
      diff <(echo "$baseline_hashes") <(echo "$hashes") >&2 || true
      exit 1
    fi
  fi
done
echo "All requested Linux tests passed!"
