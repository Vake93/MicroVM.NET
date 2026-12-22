#!/bin/sh
# Linux: make an exFAT volume for the non-NTFS share tests (NonNtfsShareTests). The Windows version is
# setup-test-volume.ps1. Run with sudo: a loop mount needs root. It is safe to run again.
#
#   sudo build/setup-test-volume.sh [mount point]      default /mnt/microvm-exfat
#
#   1. Creates a sparse 8 GiB image formatted exFAT at artifacts/test-volume/exfat.img (reused if it exists).
#   2. Loop-mounts it, owned by the user who ran sudo, with a folder t/ for the tests.
#   3. Prints the MICROVM_TEST_NONNTFS_DIR line to export.
#
# The mount does not survive a restart: run this again. build/remove-test-volume.sh undoes it. Needs exfatprogs.
set -eu
mnt="${1:-/mnt/microvm-exfat}"
repo="$(cd "$(dirname "$0")/.." && pwd)"
img="$repo/artifacts/test-volume/exfat.img"
uid="${SUDO_UID:-$(id -u)}"
gid="${SUDO_GID:-$(id -g)}"

[ "$(id -u)" -eq 0 ] || { echo "Run with sudo: a loop mount needs root." >&2; exit 1; }
command -v mkfs.exfat >/dev/null || { echo "mkfs.exfat not found: install exfatprogs." >&2; exit 1; }

if [ ! -f "$img" ]; then
    echo "== Creating 8 GiB exFAT image at $img"
    mkdir -p "$(dirname "$img")"
    truncate -s 8G "$img"
    mkfs.exfat -L MICROVM "$img" >/dev/null
    # mkdir ran as root: give artifacts/ (which it may have created) back to the user, or later builds can't write there.
    chown "$uid:$gid" "$repo/artifacts" "$(dirname "$img")" "$img"
fi

if ! mountpoint -q "$mnt"; then
    mkdir -p "$mnt"
    mount -o "loop,uid=$uid,gid=$gid" "$img" "$mnt"
fi
mkdir -p "$mnt/t"
chown "$uid:$gid" "$mnt/t"
echo "== $mnt is exFAT ($img). For the share tests:"
echo "export MICROVM_TEST_NONNTFS_DIR=$mnt/t"
