#!/bin/sh
# Build openvmm for linux-x64 from the commit pinned in VERSION, with the patches in patches/ applied in name order.
# Runs in a Linux VM from this library: build.ps1 -Target linux-x64 starts it with build\LinuxBuild in a rust image.
#   /src = repository (a share)
#   /work = source and target directory, in guest memory (a Rust build on a share would be slow)
#   $OUT = output folder under /src, named by build.ps1 from the commit and the patch set
# Output: $OUT/openvmm (stripped; committed; build.ps1 adds PATCHES.txt); with symbols in
# /src/artifacts/openvmm/linux-x64/openvmm.debug (not committed).
set -eu
: "${OUT:?OUT is not set}"
COMMIT=$(sed -n 's/^commit=//p' /src/third_party/openvmm/VERSION)
SRC=/work/openvmm
DEBUG_OUT=/src/artifacts/openvmm/linux-x64

echo "== packages"
# OpenVMM's Linux list (Guide: getting_started/linux.md), less the arm64 cross compiler, plus bsdtar
# (libarchive-tools), which flowey unpacks protoc with. Flowey installs that itself only on Ubuntu, with sudo.
apt-get update >/dev/null
DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
    binutils build-essential cmake libssl-dev pkg-config libarchive-tools >/dev/null

echo "== fetch $COMMIT"
mkdir -p "$SRC"
git -C "$SRC" init -q
git -C "$SRC" remote add origin https://github.com/microsoft/openvmm.git
git -C "$SRC" fetch -q --depth 1 origin "$COMMIT"
git -C "$SRC" -c core.autocrlf=false checkout -q FETCH_HEAD
for p in /src/third_party/openvmm/patches/*.patch; do
    [ -e "$p" ] || continue
    echo "== apply $(basename "$p")"
    git -C "$SRC" apply --whitespace=nowarn "$p"
done

cd "$SRC"
echo "== restore-packages"
# flowey asks once, on a configuration it hasn't tested (any Linux but its CI's), to press Enter. Press it.
echo | cargo xflowey restore-packages
# Panic messages embed source paths. Map them to the same neutral prefixes as the Windows build.
CARGO_DIR="${CARGO_HOME:-$HOME/.cargo}"
RUSTUP_DIR="${RUSTUP_HOME:-$HOME/.rustup}"
FLAGS="'--remap-path-prefix=$SRC=/openvmm','--remap-path-prefix=$CARGO_DIR=/cargo','--remap-path-prefix=$RUSTUP_DIR=/rustup'"
echo "== cargo build"
cargo build --release -p openvmm --config "target.x86_64-unknown-linux-gnu.rustflags=[$FLAGS]"

BIN=target/release/openvmm
mkdir -p "$OUT" "$DEBUG_OUT"
cp "$BIN" "$DEBUG_OUT/openvmm.debug"
strip --strip-all -o "$OUT/openvmm" "$BIN"
if grep -q -a -e "$SRC" "$OUT/openvmm"; then
    echo "openvmm still contains paths under $SRC; remapping failed" >&2
    exit 1
fi

echo "== result"
file "$OUT/openvmm"
echo "needs glibc $(objdump -T "$OUT/openvmm" | grep -o 'GLIBC_[0-9.]*' | sort -uV | tail -1)"
ls -la "$OUT"
"$OUT/openvmm" --version || true
