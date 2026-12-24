#!/usr/bin/env bash
# Packs Clef.Pdf, checks what is inside, builds a netstandard2.0 consumer, and runs the packed core sample
# on linux-x64 and linux-musl-x64 (via Lima chroot when not on Linux x64).
# Everything goes to .tmp/packaging. Needs native/bin/{linux-x64,linux-musl-x64}/libclef_writer.so and Python 3.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
work=$root/.tmp/packaging
cache=$root/.tools/rootfs
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
rm -rf "$work"
mkdir -p "$work/feed" "$work/core" "$work/ns2"

fail() { echo "FAIL: $*" >&2; exit 1; }
sha256() { (if command -v sha256sum >/dev/null; then sha256sum "$1"; else shasum -a 256 "$1"; fi) | cut -d' ' -f1; }

if [ -n "${CLEF_PACKAGE_VERSION:-}" ]; then
    [[ "$CLEF_PACKAGE_VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || fail "invalid CLEF_PACKAGE_VERSION: $CLEF_PACKAGE_VERSION"
    dotnet pack "$root/src/Clef.Pdf" -c Release -p:Version="$CLEF_PACKAGE_VERSION" -o "$work/feed" -v q -nologo >"$work/pack.log" 2>&1 || { tail -20 "$work/pack.log" >&2; fail "dotnet pack Clef.Pdf"; }
else
    dotnet pack "$root/src/Clef.Pdf" -c Release -o "$work/feed" -v q -nologo >"$work/pack.log" 2>&1 || { tail -20 "$work/pack.log" >&2; fail "dotnet pack Clef.Pdf"; }
fi
dotnet build "$root/tests/tools/ApiTool" -c Release -v q -nologo >"$work/tool.log" 2>&1 || { tail -20 "$work/tool.log" >&2; fail "tests/tools/ApiTool"; }

value() { sed -n "s:.*<$1>\(.*\)</$1>.*:\1:p" "$2" | head -1; }

unpack() {
    id=$1 nuspec=$work/$1/$1.nuspec
    dir=$work/$id
    local -a matches=("$work/feed/$id".[0-9]*.nupkg)
    [[ ${#matches[@]} -eq 1 && -f "${matches[0]}" ]] || fail "expected one .nupkg for $id"
    package="${matches[0]}"
    mkdir "$dir" "$dir.symbols"
    unzip -q "$package" -d "$dir"
    unzip -q "${package%.nupkg}.snupkg" -d "$dir.symbols"
    [ -s "$nuspec" ] || fail "$id.nuspec is missing"
    version=$(value version "$nuspec")
    [ -n "$version" ] && [ "$(value id "$nuspec")" = "$id" ] && [ "$(basename "$package")" = "$id.$version.nupkg" ] || fail "unexpected name $(basename "$package")"
    grep -q '<license type="expression">MIT</license>' "$nuspec" || fail "$id.nuspec must declare MIT license expression"
    python3 "$root/scripts/check-personal-data.py" "$dir" "$dir.symbols" >"$work/personal.txt" || { cat "$work/personal.txt" >&2; fail "$id: personal data"; }
}

contains() {
    id=$1; shift
    cat >"$work/expected.txt" <<LIST
$id.nuspec
LICENSE
README.md
THIRD_PARTY_NOTICES.md
build/$id.targets
buildTransitive/$id.targets
$(for framework in "$@"; do echo "lib/$framework/$id.dll"; done)
$(for file in "$root"/native/licenses/*.txt; do
    base=$(basename "$file")
    [ "$base" = "mingw-w64-COPYING.txt" ] && continue
    echo "licenses/$base"
done)
runtimes/linux-musl-x64/native/libclef_writer.so
runtimes/linux-x64/native/libclef_writer.so
LIST
    (cd "$work/$id" && find . -type f) | sed 's:^\./::' | grep -vE '^(_rels/|package/|\[Content_Types\]\.xml$)' | grep -vE "^lib/[^/]*/$id\.xml$" | LC_ALL=C sort >"$work/actual.txt"
    LC_ALL=C sort -o "$work/expected.txt" "$work/expected.txt"
    diff "$work/expected.txt" "$work/actual.txt" >&2 || fail "$id must have exactly these files (<) but has others (>)"
    cmp -s "$root/LICENSE" "$work/$id/LICENSE" || fail "$id: LICENSE does not match repository LICENSE"
    cmp -s "$root/THIRD_PARTY_NOTICES.md" "$work/$id/THIRD_PARTY_NOTICES.md" || fail "$id: THIRD_PARTY_NOTICES.md does not match repository"
    for file in "$root"/native/licenses/*.txt; do
        base=$(basename "$file")
        [ "$base" = "mingw-w64-COPYING.txt" ] && continue
        cmp -s "$file" "$work/$id/licenses/$base" || fail "$id: licenses/$base is not the one in native/licenses"
    done
    engine=$(strings -a "$work/$id/runtimes/linux-x64/native/libclef_writer.so" | grep -oE 'engine=[0-9a-f]{64}' | head -1)
    [ -n "$engine" ] || fail "$id: no engine hash"
    for file in "$work/$id"/runtimes/*/native/*; do
        grep -aq "$engine" "$file" || fail "$file was made from another engine"
    done
}

# ---- Clef.Pdf

id=Clef.Pdf
unpack $id
contains $id net10.0 net8.0 netstandard2.0
cd "$work/$id"

for name in clef-pdf HarfBuzz 'RFC 6386' 'RFC 9649' 'T.81' 'Liberation Fonts' Stave Zig; do
    grep -qF "$name" THIRD_PARTY_NOTICES.md || fail "THIRD_PARTY_NOTICES.md does not mention $name"
done

references() { dotnet "$root/tests/tools/ApiTool/bin/Release/net8.0/ApiTool.dll" references "$@"; }
references lib/*/$id.dll >"$work/references.txt"
[ "$(grep -c 'native library clef_writer$' "$work/references.txt")" = 3 ] || fail "not every assembly uses clef_writer"

# ---- Consumer project setup (core + netstandard2.0 build verification)

cat >"$work/nuget.config" <<EOF
<configuration><packageSources><clear /><add key="local" value="feed" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
<config><add key="globalPackagesFolder" value="packages" /></config></configuration>
EOF
echo '<Project />' >"$work/Directory.Build.props"
cp "$root/samples/Hello/Program.cs" "$work/core/Program.cs"
cat >"$work/core/core.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFrameworks>net8.0;net10.0</TargetFrameworks><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
<ItemGroup><PackageReference Include="Clef.Pdf" Version="[$version]" /><Content Include="$root/tests/Clef.Pdf.Tests/Fonts/*.ttf" LinkBase="Fonts" CopyToOutputDirectory="PreserveNewest" /></ItemGroup></Project>
EOF

cat >"$work/ns2/Class1.cs" <<'EOF'
using System;
using System.IO;
using Clef.Pdf;
public static class Ns2Smoke
{
    public static void Write(byte[] fontBytes, Stream output)
    {
        using var font = PdfFont.Open(fontBytes);
        using var pdf = new PdfWriter(output);
        var page = pdf.BeginPage(200, 200);
        page.DrawText(font, 12, 10, 20, "Hello".AsSpan(), PdfColor.Black);
        page.Finish();
        pdf.Finish();
    }
}
EOF
cat >"$work/ns2/ns2.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework><LangVersion>12</LangVersion><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup>
<ItemGroup><PackageReference Include="Clef.Pdf" Version="[$version]" /></ItemGroup></Project>
EOF

cd "$work"
dotnet build ns2 -c Release -v q -nologo >ns2.log 2>&1 || { grep error ns2.log | sort -u | head >&2; fail "netstandard2.0 consumer build"; }
echo "ns2 consumer build: ok"

if [ "$(uname -s)-$(uname -m)" = "Linux-x86_64" ]; then
    dotnet build core -c Release -v q -nologo >core.log 2>&1 || { grep error core.log | sort -u | head >&2; fail "a project that uses the package (core)"; }
    for framework in net8.0 net10.0; do
        (cd "core/bin/Release/$framework" && dotnet "core.dll" "$work/core-$framework.pdf") || fail "the program core for $framework"
        [ "$(head -c 5 "$work/core-$framework.pdf")" = %PDF- ] || fail "core-$framework.pdf"
    done
else
    command -v limactl >/dev/null || fail "limactl is required to run the packed linux-x64/linux-musl-x64 core samples from $(uname -s)-$(uname -m)"
    mkdir -p "$cache"
    get_cached() {
        if [ ! -f "$cache/$1" ]; then curl -fsSL --retry 3 -o "$cache/$1.part" "$3"; mv "$cache/$1.part" "$cache/$1"; fi
        [ "$(sha256 "$cache/$1")" = "$2" ] || { echo "error: sha256 mismatch: $1" >&2; rm "$cache/$1"; exit 1; }
    }
    DEBIAN=https://deb.debian.org/debian/pool/main/g
    get_cached libc6.deb ba4f88f73dbc3ae9055f3c20f4523bfdbaf1ad13ff95e258924f77d20b4fbedf "$DEBIAN/glibc/libc6_2.36-9+deb12u14_amd64.deb"
    get_cached libgcc.deb 3016e62cb4b7cd8038822870601f5ed131befe942774d0f745622cc77d8a88f7 "$DEBIAN/gcc-12/libgcc-s1_12.2.0-14+deb12u1_amd64.deb"
    get_cached libstdc++.deb 5cd3171216d4ab0fc911cfe9c35509bf2dd8f47761c43b7f6a4296701551a24d "$DEBIAN/gcc-12/libstdc++6_12.2.0-14+deb12u1_amd64.deb"
    ALPINE=https://dl-cdn.alpinelinux.org/alpine/v3.22
    get_cached alpine-x86_64.tar.gz 2d7f46af9b7e86ad64ebeba3fe9b75b62dd5b259e708afb2ab21268f627696e5 "$ALPINE/releases/x86_64/alpine-minirootfs-3.22.8-x86_64.tar.gz"
    get_cached libgcc-x86_64.apk 04f3467bc967e705221a843fe4d3de5850db826e571686e0c0ed453d38cb5c59 "$ALPINE/main/x86_64/libgcc-14.2.0-r6.apk"
    get_cached libstdc++-x86_64.apk 939f7c99898f3e8154207a17f4acbe8bc40437e1bb1b43f5525620ca9e452a2e "$ALPINE/main/x86_64/libstdc%2B%2B-14.2.0-r6.apk"

    for rid in linux-x64 linux-musl-x64; do
        for framework in net8.0 net10.0; do
            dotnet publish core -c Release -f "$framework" -r "$rid" --self-contained -o "$work/pub-$rid-$framework" -v q -nologo >"$work/pub-$rid-$framework.log" 2>&1 ||
                { grep error "$work/pub-$rid-$framework.log" | sort -u | head >&2; fail "publish core ($rid $framework)"; }
        done
        fs="$work/fs-$rid"
        mkdir -p "$fs/tmp" "$fs/app"
        if [ "$rid" = linux-x64 ]; then
            mkdir -p "$fs/usr/lib" "$fs/lib64"
            ln -s usr/lib "$fs/lib"
            for d in libc6 libgcc "libstdc++"; do tar -xOf "$cache/$d.deb" 'data.tar.*' | tar -xf - -C "$fs" --exclude ./usr/share; done
        else
            tar -xf "$cache/alpine-x86_64.tar.gz" -C "$fs"
            tar -xf "$cache/libgcc-x86_64.apk" -C "$fs" usr
            tar -xf "$cache/libstdc++-x86_64.apk" -C "$fs" usr
        fi
        cp -R "$work/pub-$rid-net8.0" "$fs/app/net8.0"
        cp -R "$work/pub-$rid-net10.0" "$fs/app/net10.0"
        if [ "$(uname -s)" = Darwin ]; then
            COPYFILE_DISABLE=1 tar --no-xattrs --no-mac-metadata -C "$fs" -czf "$work/fs-$rid.tgz" .
        else
            tar -C "$fs" -czf "$work/fs-$rid.tgz" .
        fi
        limactl shell default -- bash -s "$work/fs-$rid.tgz" "$rid" <<'VM'
set -euo pipefail
dir="$(mktemp -d /tmp/clef-pkg.XXXXXX)"
trap 'chmod -R u+w "$dir"; rm -rf "$dir"' EXIT
tar -xzf "$1" -C "$dir"
mkdir -p "$dir/proc" "$dir/dev"
for fw in net8.0 net10.0; do
  DOTNET_EnableDiagnostics=0 DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 unshare -rmpf bash -c 'mount --rbind /proc "$1/proc" && mount --rbind /dev "$1/dev" && exec python3 -c "import os, sys; root, cwd = sys.argv[1], sys.argv[2]; cmd = sys.argv[3:]; os.chroot(root); os.chdir(cwd); os.execve(cmd[0], cmd, os.environ)" "$1" "/app/$2" "/app/$2/core" "/tmp/core-$2.pdf"' _ "$dir" "$fw"
  [ "$(head -c 5 "$dir/tmp/core-$fw.pdf")" = %PDF- ] || { echo "FAIL: $2 core-$fw.pdf missing %PDF- header" >&2; exit 1; }
  echo "core ($2 $fw): ok ($(wc -c < "$dir/tmp/core-$fw.pdf") bytes)"
done
VM
    done
fi

for package in feed/*.nupkg; do echo "OK: $(basename "$package"), $(($(wc -c <"$package") / 1024)) KiB"; done
echo "$engine"
