#!/bin/sh
# Installs the kernel build toolchain on ubuntu:24.04. One list for both build paths:
#   Docker: kernel/Dockerfile runs it while building the toolchain image.
#   VM:     build.ps1 -InVm runs it in a fresh ubuntu:24.04 VM before build.sh.
set -eu
apt-get update
DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
    build-essential flex bison bc libelf-dev libssl-dev xz-utils curl ca-certificates cpio file \
    gcc-aarch64-linux-gnu binutils-aarch64-linux-gnu
rm -rf /var/lib/apt/lists/*
