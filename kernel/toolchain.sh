#!/bin/sh
# Installs the kernel build toolchain on ubuntu:24.04, in the VM that build/build.cs starts.
set -eu
apt-get update
DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
    build-essential flex bison bc libelf-dev libssl-dev xz-utils curl ca-certificates cpio file gpgv \
    gcc-aarch64-linux-gnu binutils-aarch64-linux-gnu
rm -rf /var/lib/apt/lists/*
