#!/bin/sh
# Linux: undo setup-test-volume.sh. Run with sudo. --keep-disk keeps the image file.
#
#   sudo build/remove-test-volume.sh [--keep-disk] [mount point]      default /mnt/microvm-exfat
set -eu
keep=0
if [ "${1:-}" = "--keep-disk" ]; then keep=1; shift; fi
mnt="${1:-/mnt/microvm-exfat}"
repo="$(cd "$(dirname "$0")/.." && pwd)"
img="$repo/artifacts/test-volume/exfat.img"

[ "$(id -u)" -eq 0 ] || { echo "Run with sudo: unmounting needs root." >&2; exit 1; }
if mountpoint -q "$mnt"; then umount "$mnt"; fi
rmdir "$mnt" 2>/dev/null || true
if [ "$keep" -eq 0 ]; then rm -f "$img"; fi
echo "== Removed the test volume at $mnt."
