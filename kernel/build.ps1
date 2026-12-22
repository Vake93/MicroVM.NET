# Build the guest kernel. Output: kernel\prebuilt\<version>-<build>\<arch>\ (committed)
#   build.ps1        in a Linux container: the kernel tree lives in a Docker volume (a Linux file system)
#   build.ps1 -InVm  in a VM from this library (build\LinuxBuild, dogfooding): a fresh ubuntu:24.04 VM installs the
#                    toolchain (kernel\toolchain.sh) and builds the tree in guest memory; the repository is a share.
#                    Needs the staged runtime (build\stage-runtime.ps1). The tarball is kept in artifacts\kernel-cache.
param([string]$Arch = "x86_64", [switch]$InVm, [int]$MemoryMb = 16384)
$ErrorActionPreference = "Continue"  # docker and dotnet write progress to stderr
$repo = Resolve-Path "$PSScriptRoot\.."

if ($InVm) {
    dotnet build "$repo\build\LinuxBuild" -c Release -v q -nologo
    if ($LASTEXITCODE -ne 0) { throw "LinuxBuild build failed" }
    & "$repo\build\LinuxBuild\bin\Release\net10.0\LinuxBuild.exe" --memory $MemoryMb `
        --share $repo /src --env CACHE=/src/artifacts/kernel-cache `
        ubuntu:24.04 -- sh -c "sh /src/kernel/toolchain.sh >/dev/null && sh /src/kernel/build.sh $Arch"
    if ($LASTEXITCODE -ne 0) { throw "kernel build failed (exit code $LASTEXITCODE)" }
    return
}

docker build -q -t microvm-kernel-build "$PSScriptRoot"
if ($LASTEXITCODE -ne 0) { throw "toolchain image build failed" }

docker run --rm -v "${repo}:/src" -v microvm-kernel-work:/work microvm-kernel-build sh /src/kernel/build.sh $Arch
if ($LASTEXITCODE -ne 0) { throw "kernel build failed" }
