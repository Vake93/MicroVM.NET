# Toolchain for building the guest kernel. build/build.cs takes the image for its VM from here too.
FROM ubuntu:24.04@sha256:541f4bc68ba6724c7bbf055e3f8e9fd1be134f690a5521a22e7904249ed82f09
COPY toolchain.sh /tmp/toolchain.sh
RUN sh /tmp/toolchain.sh && rm /tmp/toolchain.sh
