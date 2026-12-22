#!/bin/sh
# Linux: makes an exFAT volume for the non-NTFS share tests (Windows version: setup-test-volume.ps1). Needs root and
# exfatprogs; safe to run again.
#
#   sudo build/setup-test-volume.sh [mount point]      default /mnt/microvm-exfat
#
# It creates a sparse 8 GiB image (artifacts/test-volume/exfat.img, reused if present), loop-mounts it owned by the
# sudo user with a folder t/, and prints the MICROVM_TEST_NONNTFS_DIR line to export. The mount does not survive a
# restart; build/remove-test-volume.sh undoes it.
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
