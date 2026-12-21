# Build the guest kernel in a Linux container. Output: kernel\prebuilt\<version>-<build>\<arch>\ (committed)
# The kernel tree lives in a Docker volume (a Linux file system), not under the repository.
param([string]$Arch = "x86_64")
$ErrorActionPreference = "Continue"  # docker writes progress to stderr
$repo = Resolve-Path "$PSScriptRoot\.."

docker build -q -t microvm-kernel-build "$PSScriptRoot"
if ($LASTEXITCODE -ne 0) { throw "toolchain image build failed" }

docker run --rm -v "${repo}:/src" -v microvm-kernel-work:/work microvm-kernel-build sh /src/kernel/build.sh $Arch
if ($LASTEXITCODE -ne 0) { throw "kernel build failed" }
