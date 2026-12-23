# Build the guest kernel. Output: kernel\prebuilt\<version>-<build>\<arch>\ (committed)
#   build.ps1          in a VM from this library (build\LinuxBuild), staging a runtime first if there is none. The
#                      tarball is cached in artifacts\kernel-cache.
#   build.ps1 -Docker  in a Linux container instead; the kernel tree lives in a Docker volume
param([string]$Arch = "x86_64", [switch]$Docker, [int]$MemoryMb = 16384)
$ErrorActionPreference = "Continue"  # docker and dotnet write progress to stderr
$repo = Resolve-Path "$PSScriptRoot\.."
$image = (Select-String -Path "$PSScriptRoot\Dockerfile" -Pattern '^FROM (\S+)').Matches[0].Groups[1].Value

if (-not $Docker) {
    # Any staged runtime will do. Restaging would ask for the kernel this builds, once VERSION names it.
    if (-not (Test-Path "$repo\artifacts\runtime\win-x64\VERSIONS.txt")) {
        dotnet msbuild "$repo\build\DevRuntime.proj" -t:Stage -v:m -nologo
        if ($LASTEXITCODE -ne 0) { throw "Staging a runtime to build in failed. If kernel\VERSION names a kernel that isn't built yet, use -Docker." }
    }
    dotnet build "$repo\build\LinuxBuild" -c Release -v q -nologo
    if ($LASTEXITCODE -ne 0) { throw "LinuxBuild build failed" }
    & "$repo\build\LinuxBuild\bin\Release\net10.0\LinuxBuild.exe" --memory $MemoryMb `
        --share $repo /src --env CACHE=/src/artifacts/kernel-cache `
        $image -- sh -c "sh /src/kernel/toolchain.sh >/dev/null && sh /src/kernel/build.sh $Arch"
    if ($LASTEXITCODE -ne 0) { throw "kernel build failed (exit code $LASTEXITCODE)" }
    return
}

docker build -q -t microvm-kernel-build "$PSScriptRoot"
if ($LASTEXITCODE -ne 0) { throw "toolchain image build failed" }

docker run --rm -v "${repo}:/src" -v microvm-kernel-work:/work microvm-kernel-build sh /src/kernel/build.sh $Arch
if ($LASTEXITCODE -ne 0) { throw "kernel build failed" }
