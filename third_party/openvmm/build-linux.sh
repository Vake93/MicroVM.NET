#!/bin/sh
# Build openvmm for Linux from the commit pinned in VERSION, with the patches in patches/ applied in name order.
# Runs in a Linux VM started by build/build.cs --rid=linux-x64 or linux-arm64 (arm64 is cross-compiled).
#   /src = repository (a share); /work = source and target directory, on the VM's temporary disk (a Rust build on a share is slow)
#   $OUT = output folder under /src, named by build.cs; $ARCH = x86_64 (default) or aarch64
# Output: $OUT/openvmm (stripped; build.cs, target Upload, puts it in a GitHub release); symbols in
#   /src/artifacts/openvmm/<rid>/openvmm.debug (kept on this machine only).
# With $TEST_CRATES (names separated by spaces) it runs those crates' unit tests instead, and writes nothing.
set -eu
TEST_CRATES="${TEST_CRATES:-}"
[ -n "$TEST_CRATES" ] || : "${OUT:?OUT is not set}"
ARCH="${ARCH:-x86_64}"
case "$ARCH" in
    x86_64) RID=linux-x64 ;;
    aarch64) RID=linux-arm64 ;;
    *) echo "ARCH must be x86_64 or aarch64, not $ARCH" >&2; exit 1 ;;
esac
TRIPLE="$ARCH-unknown-linux-gnu"
COMMIT=$(sed -n 's/^commit=//p' /src/third_party/openvmm/VERSION)
SRC=/work/openvmm
DEBUG_OUT=/src/artifacts/openvmm/$RID

echo "== packages"
# OpenVMM's Linux package list (getting_started/linux.md), plus bsdtar, which flowey unpacks protoc with but installs
# itself only on Ubuntu with sudo. For aarch64 also arm64 OpenSSL through Debian multiarch, for openssl-sys.
apt-get update >/dev/null
DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
    binutils build-essential cmake libssl-dev pkg-config libarchive-tools >/dev/null
TOOLS=""
if [ "$ARCH" = aarch64 ]; then
    dpkg --add-architecture arm64
    apt-get update >/dev/null
    DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        gcc-aarch64-linux-gnu libc6-dev-arm64-cross libssl-dev:arm64 >/dev/null
    rustup target add "$TRIPLE"
    export CARGO_TARGET_AARCH64_UNKNOWN_LINUX_GNU_LINKER=aarch64-linux-gnu-gcc
    export CC_aarch64_unknown_linux_gnu=aarch64-linux-gnu-gcc
    export PKG_CONFIG_ALLOW_CROSS=1
    export PKG_CONFIG_PATH=/usr/lib/aarch64-linux-gnu/pkgconfig
    TOOLS=aarch64-linux-gnu-
fi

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
# Host packages only (protoc runs on the build machine); the per-arch ones are musl sysroots for OpenHCL.
# flowey asks once, on a configuration it hasn't tested (any Linux but its CI's), to press Enter. Press it.
echo | cargo xflowey restore-packages

if [ -n "$TEST_CRATES" ]; then
    echo "== cargo test $TEST_CRATES"
    PACKAGES=""
    for crate in $TEST_CRATES; do PACKAGES="$PACKAGES -p $crate"; done
    # Leave out what only a debugger or a second build needs.
    export CARGO_PROFILE_DEV_DEBUG=0 CARGO_INCREMENTAL=0
    # shellcheck disable=SC2086
    exec cargo test --locked --lib --no-fail-fast $PACKAGES
fi

# Panic messages embed source paths. Map them to the same neutral prefixes as the Windows build.
CARGO_DIR="${CARGO_HOME:-$HOME/.cargo}"
RUSTUP_DIR="${RUSTUP_HOME:-$HOME/.rustup}"
FLAGS="'--remap-path-prefix=$SRC=/openvmm','--remap-path-prefix=$CARGO_DIR=/cargo','--remap-path-prefix=$RUSTUP_DIR=/rustup'"
echo "== cargo build ($TRIPLE)"
# --target only when cross-compiling: the native build stays as it was, so linux-x64 rebuilds the same binary.
if [ "$ARCH" = x86_64 ]; then
    cargo build --locked --release -p openvmm --config "target.$TRIPLE.rustflags=[$FLAGS]"
    BIN=target/release/openvmm
else
    cargo build --locked --release -p openvmm --target "$TRIPLE" --config "target.$TRIPLE.rustflags=[$FLAGS]"
    BIN="target/$TRIPLE/release/openvmm"
fi
mkdir -p "$OUT" "$DEBUG_OUT"
cp "$BIN" "$DEBUG_OUT/openvmm.debug"
"${TOOLS}strip" --strip-all -o "$OUT/openvmm" "$BIN"
if grep -q -a -e "$SRC" "$OUT/openvmm"; then
    echo "openvmm still contains paths under $SRC; remapping failed" >&2
    exit 1
fi

echo "== result"
file "$OUT/openvmm" 2>/dev/null || true
echo "needs glibc $("${TOOLS}objdump" -T "$OUT/openvmm" | grep -o 'GLIBC_[0-9.]*' | sort -uV | tail -1)"
ls -la "$OUT"
if [ "$ARCH" = x86_64 ]; then "$OUT/openvmm" --version; fi
