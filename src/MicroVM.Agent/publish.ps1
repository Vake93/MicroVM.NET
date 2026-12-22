# Publish the agent as a static linux-musl Native AOT binary. Output: <repo>\artifacts\agent\<rid>\init (plus init.dbg)
#   publish.ps1                         linux-musl-x64, in Microsoft's Alpine AOT SDK container
#   publish.ps1 -Rid linux-musl-arm64   cross-compiled on x64, in .NET's arm64 musl cross-build image (clang, lld and an
#                                       arm64 musl sysroot; the SDK is installed in the container, per global.json)
#   -InVm                               the same image as a VM from this library (build\LinuxBuild) instead of Docker;
#                                       needs the staged runtime
# Fails on any trim or AOT warning (warnings are errors).
param(
    [ValidateSet("linux-musl-x64", "linux-musl-arm64")][string]$Rid = "linux-musl-x64",
    [switch]$InVm,
    [int]$MemoryMb = 12288
)
$ErrorActionPreference = "Continue"  # docker and dotnet write progress to stderr
$repo = Resolve-Path "$PSScriptRoot\..\.."
$out = "/src/artifacts/agent/$Rid"

if ($Rid -eq "linux-musl-arm64") {
    $image = "mcr.microsoft.com/dotnet-buildtools/prereqs:azurelinux-3.0-net10.0-cross-arm64-musl"
    $nuget = "microvm-nuget-cross"
    $script = "curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh" +
        " && bash /tmp/dotnet-install.sh --jsonfile /src/global.json --install-dir /tmp/dotnet >/dev/null" +
        " && /tmp/dotnet/dotnet publish -c Release -r $Rid -p:SysRoot=/crossrootfs/arm64 -p:LinkerFlavor=lld -o $out" +
        " && ls -l $out/init"
}
else {
    $image = "mcr.microsoft.com/dotnet/sdk:10.0-alpine-aot"
    $nuget = "microvm-nuget"
    $script = "apk add --no-cache -q gcompat libstdc++ file >/dev/null" +
        " && dotnet publish -c Release -r $Rid -o $out && file $out/init && ls -l $out/init"
}

if ($InVm) {
    dotnet build "$repo\build\LinuxBuild" -c Release -v q -nologo
    if ($LASTEXITCODE -ne 0) { throw "LinuxBuild build failed" }
    & "$repo\build\LinuxBuild\bin\Release\net10.0\LinuxBuild.exe" --memory $MemoryMb `
        --share $repo /src --env MICROVM_CONTAINER_BUILD=1 `
        $image -- sh -c "cd /src/src/MicroVM.Agent && $script"
    if ($LASTEXITCODE -ne 0) { throw "agent publish failed (exit code $LASTEXITCODE)" }
    return
}

docker run --rm `
    -v "${repo}:/src" `
    -v "${nuget}:/root/.nuget/packages" `
    -e MICROVM_CONTAINER_BUILD=1 `
    -w /src/src/MicroVM.Agent `
    $image `
    sh -c $script
if ($LASTEXITCODE -ne 0) { throw "agent publish failed" }
