#!/bin/sh
# Build the guest kernel. Runs in the VM that build/build.cs starts.
#   /src  = repository
#   /work = Linux file system for the kernel tree (it doesn't unpack on NTFS)
#   $CACHE = where the tarball is kept between builds (default /work; build.cs sets a share, as the VM's /work is gone after the run)
# Output: /src/kernel/prebuilt/<version>-<build>/<arch>/{vmlinux or Image,config,SHA256SUMS,SOURCE,compiled-files.txt}
#   The kernel goes to a GitHub release (build.cs, target Upload), the rest to git.
# Symbols, kept on this machine only: /src/artifacts/kernel/<version>-<build>/<arch>/vmlinux.debug
set -eu
ARCH_NAME="${1:-x86_64}"

get() { sed -n "s/^$1=//p" /src/kernel/VERSION; }
VERSION=$(get version)
URL=$(get url)
SHA=$(get sha256)
BUILD=$(get build)

# IMAGE: the make target and the file OpenVMM loads (x86_64: uncompressed ELF; aarch64: flat Image, not an ELF).
case "$ARCH_NAME" in
  x86_64) KARCH=x86; IMAGE=vmlinux; BUILT=vmlinux ;;
  aarch64) KARCH=arm64; IMAGE=Image; BUILT=arch/arm64/boot/Image ;;
  *) echo "unsupported arch $ARCH_NAME" >&2; exit 2 ;;
esac
# Cross-compile when the build machine is another architecture.
if [ "$(uname -m)" != "$ARCH_NAME" ]; then
  export CROSS_COMPILE="$ARCH_NAME-linux-gnu-"
fi

OUT="/src/kernel/prebuilt/$VERSION-$BUILD/$ARCH_NAME"
DEBUG_OUT="/src/artifacts/kernel/$VERSION-$BUILD/$ARCH_NAME"

# Fixed build identity, so the binary doesn't change with the time or machine of the build.
export KBUILD_BUILD_TIMESTAMP="1970-01-01 00:00:00 UTC"
export KBUILD_BUILD_USER=microvm
export KBUILD_BUILD_HOST=build
CACHE="${CACHE:-/work}"
TARBALL="$CACHE/linux-$VERSION.tar.xz"
TREE="/work/linux-$VERSION"
mkdir -p /work "$CACHE"

if [ ! -f "$TARBALL" ]; then
  curl -fsSL -o "$TARBALL.tmp" "$URL"
  mv "$TARBALL.tmp" "$TARBALL"
fi
ACTUAL=$(sha256sum "$TARBALL" | cut -d' ' -f1)
if [ -z "$SHA" ]; then
  echo "WARNING: no sha256 pinned in kernel/VERSION. Tarball sha256: $ACTUAL" >&2
elif [ "$SHA" != "$ACTUAL" ]; then
  echo "sha256 mismatch: expected $SHA, got $ACTUAL" >&2
  exit 1
fi

# The release's own signature covers the uncompressed tar. gregkh.gpg is Greg Kroah-Hartman's key, who signs the stable
# releases: 647F 2865 4894 E3BD 4571 99BE 38DB BDC8 6092 693E, as listed on https://www.kernel.org/category/signatures.html
SIGNATURE="/work/linux-$VERSION.tar.sign"
curl -fsSL -o "$SIGNATURE" "${URL%.xz}.sign"
if ! xz -dc "$TARBALL" | gpgv --keyring /src/kernel/gregkh.gpg "$SIGNATURE" - 2>/tmp/gpgv.out; then
  cat /tmp/gpgv.out >&2
  echo "$TARBALL isn't signed by the key in kernel/gregkh.gpg" >&2
  exit 1
fi
echo "signature check passed"

if [ ! -d "$TREE" ]; then
  tar -xJf "$TARBALL" -C /work
fi

cd "$TREE"
make ARCH=$KARCH mrproper >/dev/null
make ARCH=$KARCH defconfig >/dev/null
make ARCH=$KARCH kvm_guest.config >/dev/null
./scripts/kconfig/merge_config.sh -m .config /src/kernel/config/common.config "/src/kernel/config/$ARCH_NAME.config" >/dev/null
make ARCH=$KARCH olddefconfig >/dev/null

# olddefconfig drops options it can't satisfy, silently. Check every required one.
FAILED=0
grep -v '^#' /src/kernel/required.txt | while read -r arch check; do
  [ -z "$arch" ] && continue
  [ "$arch" != all ] && [ "$arch" != "$ARCH_NAME" ] && continue
  case "$check" in
    !*) opt=${check#!}
        if grep -q "^$opt=" .config; then echo "REQUIRED UNSET but set: $opt" >&2; echo fail; fi ;;
    *)  if ! grep -qx "$check" .config; then echo "REQUIRED missing: $check" >&2; echo fail; fi ;;
  esac
done > /tmp/check.out
if grep -q fail /tmp/check.out; then
  echo "kernel config check failed" >&2
  exit 1
fi
echo "config check passed"

make ARCH=$KARCH -j"$(nproc)" $IMAGE

# The host skips KVM's vendor initcalls by name (initcall_blacklist in VmBoot.cs) when nested virtualization is off.
# A renamed function would make that do nothing, silently.
if [ "$ARCH_NAME" = x86_64 ]; then
  for fn in svm_init vt_init; do
    "${CROSS_COMPILE:-}nm" vmlinux | grep -q " t $fn$\| T $fn$" || { echo "initcall $fn not found in vmlinux" >&2; exit 1; }
  done
fi

mkdir -p "$OUT" "$DEBUG_OUT"
cp vmlinux "$DEBUG_OUT/vmlinux.debug"
if [ "$IMAGE" = vmlinux ]; then
  # The ELF symbol table isn't loaded at boot; the kernel symbolizes panics from its built-in kallsyms.
  "${CROSS_COMPILE:-}strip" --strip-all -o "$OUT/vmlinux" vmlinux
else
  cp "$BUILT" "$OUT/$IMAGE"  # already a flat binary without symbols
fi
cp .config "$OUT/config"
# The source files and headers in this kernel, from kbuild's dependency files. build/upstream.cs reads them to tell
# which kernel CVEs concern us.
find . -name '.*.o.cmd' ! -path './scripts/*' ! -path './tools/*' -exec sed -n \
  -e 's/^source_[^ ]* := //p' -e 's/^  \([a-z][^ ]*\)\( \\\)*$/\1/p' {} + |
  grep -v '/generated/' | LC_ALL=C sort -u > "$OUT/compiled-files.txt"
grep -qx net/core/dev.c "$OUT/compiled-files.txt" || { echo "compiled-files.txt is incomplete" >&2; exit 1; }
(cd "$OUT" && sha256sum "$IMAGE" config > SHA256SUMS)
echo "tarball sha256 $ACTUAL" > "$OUT/SOURCE"
echo "source $URL" >> "$OUT/SOURCE"
file "$OUT/$IMAGE"
ls -la "$OUT"
