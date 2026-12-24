#!/usr/bin/env bash
# Builds native/bin/<rid>/libclef_writer.so from the direct Stave native object using pinned Zig and HarfBuzz.
# usage: native.sh [rid ...]   (default: linux-x64 linux-musl-x64)
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
"$ROOT/scripts/native/fetch-tools.sh"
"$ROOT/scripts/harfbuzz/fetch.sh"
"$ROOT/scripts/native/build.sh" "$@"
