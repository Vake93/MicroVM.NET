# Toolchain for building the guest kernel.
FROM ubuntu:24.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        build-essential flex bison bc libelf-dev libssl-dev xz-utils curl ca-certificates cpio file \
    && rm -rf /var/lib/apt/lists/*
