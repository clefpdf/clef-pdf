# Sourced by the scripts that compile Stave: engine/build.sh, scripts/test-stave.sh, and downstream build scripts. Needs ROOT.
# Sets:
#   STAVE_HOST     "$(uname -s)-$(uname -m)"
#   STAVE_DIRECT   1 when running directly on Linux (x86_64 or aarch64); 0 when running via Lima VM
#   STAVE_ARCH     compiler archive arch ("x86_64-linux" or "aarch64-linux", auto-detected)
#   VM             Lima VM name when not running directly on Linux (default: "default")
#   STAVE          path to the pinned Stave compiler binary (auto-downloaded from engine/stave.lock when unset)
#   STAVE_STD_DIR  path to Stave's std/runtime folder (defaults to lib/stave beside the unpacked binary)
# Stops if the compiler binary SHA-256 does not match engine/stave.lock (set STAVE_ANY=1 to override).
[[ ! -f "$ROOT/engine/local.env" ]] || . "$ROOT/engine/local.env"
STAVE_HOST="$(uname -s)-$(uname -m)"
VM="${LIMA_VM:-default}"
case "$STAVE_HOST" in
  Linux-x86_64) STAVE_DIRECT=1; STAVE_ARCH="${STAVE_ARCH:-x86_64-linux}" ;;
  Linux-aarch64|Linux-arm64) STAVE_DIRECT=1; STAVE_ARCH="${STAVE_ARCH:-aarch64-linux}" ;;
  *)
    STAVE_DIRECT=0
    if [[ -z "${STAVE_ARCH:-}" ]]; then
      _vm_arch=""
      if command -v limactl >/dev/null 2>&1; then
        _vm_arch="$(limactl shell --workdir /tmp "$VM" -- uname -m 2>/dev/null || true)"
      fi
      case "${_vm_arch:-$(uname -m)}" in
        aarch64|arm64) STAVE_ARCH="aarch64-linux" ;;
        x86_64|amd64) STAVE_ARCH="x86_64-linux" ;;
        *) echo "error: unsupported Stave host arch: ${_vm_arch:-$(uname -m)}" >&2; exit 1 ;;
      esac
    fi
    ;;
esac

stave_lock() { sed -n "s/^$1=//p" "$ROOT/engine/stave.lock" | head -n 1; }
stave_sha256() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$1" | cut -d' ' -f1
  else
    shasum -a 256 "$1" | cut -d' ' -f1
  fi
}

if [[ -z "${STAVE:-}" ]]; then
  _ver="$(stave_lock version)"
  _url="$(stave_lock "url-$STAVE_ARCH")"
  [[ -n "$_url" ]] || _url="$(stave_lock url)"
  _arch_sha="$(stave_lock "archive-sha256-$STAVE_ARCH")"
  [[ -n "$_arch_sha" ]] || _arch_sha="$(stave_lock archive-sha256)"
  [[ -n "$_ver" && -n "$_url" && "$_arch_sha" =~ ^[0-9a-f]{64}$ ]] || {
    echo "error: engine/stave.lock must set version, url-$STAVE_ARCH, and archive-sha256-$STAVE_ARCH" >&2
    exit 1
  }
  _dest="${STAVE_CACHE_DIR:-$ROOT/.tmp/stave-$_ver-$STAVE_ARCH}"
  if [[ ! -x "$_dest/bin/stave" || ! -f "$_dest/.archive-sha256" || "$(cat "$_dest/.archive-sha256")" != "$_arch_sha" ]]; then
    echo "==> Fetching Stave $_ver from $_url"
    mkdir -p "$(dirname "$_dest")"
    _stage="$(mktemp -d "$(dirname "$_dest")/stave-fetch.XXXXXX")"
    trap 'rm -rf "$_stage"' EXIT
    curl -fsSL --retry 3 -o "$_stage/stave.tar.xz" "$_url"
    _got="$(stave_sha256 "$_stage/stave.tar.xz")"
    if [[ "$_got" != "$_arch_sha" ]]; then
      echo "error: sha256 mismatch for $_url: expected $_arch_sha, got $_got" >&2
      exit 1
    fi
    mkdir -p "$_stage/out"
    tar -xJf "$_stage/stave.tar.xz" -C "$_stage/out" --strip-components=1
    printf '%s\n' "$_arch_sha" > "$_stage/out/.archive-sha256"
    rm -rf "$_dest"
    mv "$_stage/out" "$_dest"
    rm -rf "$_stage"
    trap - EXIT
  fi
  STAVE="$_dest/bin/stave"
  STAVE_STD_DIR="${STAVE_STD_DIR:-$_dest/lib/stave}"
fi

if [[ -z "${STAVE_STD_DIR:-}" ]]; then
  _sibling="$(dirname "$STAVE")/../lib/stave"
  if [[ -d "$_sibling/std" ]]; then
    STAVE_STD_DIR="$(cd "$_sibling" && pwd)"
  else
    _commit="$(stave_lock stave-std)"
    [[ "$_commit" =~ ^[0-9a-f]{40}$ ]] || { echo "error: engine/stave.lock has no full stave-std commit" >&2; exit 1; }
    STAVE_STD_DIR="$ROOT/.tmp/engine/stave-$_commit"
    if [[ ! -d "$STAVE_STD_DIR/runtime" ]]; then
      _repo="${STAVE_REPO:-$ROOT/../stave}"
      mkdir -p "$ROOT/.tmp/engine"
      _part="$(mktemp -d "$ROOT/.tmp/engine/stave.XXXXXX")"
      git -C "$_repo" archive "$_commit" std runtime | tar -x -C "$_part" ||
        { rm -rf "$_part"; echo "error: $_repo has no Stave commit $_commit" >&2; exit 1; }
      chmod 755 "$_part"
      rm -rf "$STAVE_STD_DIR"
      mv "$_part" "$STAVE_STD_DIR"
    fi
  fi
fi

if [[ "${STAVE_ANY:-0}" != 1 ]]; then
  _want="$(stave_lock "stave-$STAVE_ARCH")"
  [[ -n "$_want" ]] || _want="$(stave_lock stave)"
  [[ "$_want" =~ ^[0-9a-f]{64}$ ]] || { echo "error: engine/stave.lock has no full stave-$STAVE_ARCH sha256" >&2; exit 1; }
  if [[ -f "$STAVE" ]]; then
    _actual="$(stave_sha256 "$STAVE")"
  elif [[ "$STAVE_DIRECT" != 1 ]]; then
    command -v limactl >/dev/null 2>&1 || { echo "error: limactl is required to inspect VM Stave compiler $STAVE" >&2; exit 1; }
    _actual="$(limactl shell --workdir /tmp "$VM" -- bash -c 'p=$1; sha256sum "${p/#\$HOME/$HOME}" | cut -d" " -f1' _ "$STAVE")"
  else
    echo "error: Stave compiler not found at $STAVE" >&2
    exit 1
  fi
  if [[ "$_actual" != "$_want" ]]; then
    echo "error: Stave compiler sha256 mismatch: expected $_want, got $_actual (STAVE_ANY=1 to build anyway)" >&2
    exit 1
  fi
fi
