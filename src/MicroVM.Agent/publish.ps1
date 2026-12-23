# Publish the agent as a static linux-musl Native AOT binary. Output: <repo>\artifacts\agent\<rid>\init (plus init.dbg)
#   publish.ps1                         linux-musl-x64, in Microsoft's Alpine AOT SDK image
#   publish.ps1 -Rid linux-musl-arm64   cross-compiled on x64, in .NET's arm64 musl cross-build image (clang, lld and an
#                                       arm64 musl sysroot; the SDK is installed in the image, per global.json)
# The image runs as a VM from this library (build\LinuxBuild), booted with the staged runtime. When no staged agent
# speaks the current protocol (a clean tree, or a protocol change), it runs in Docker instead; -Docker forces that.
# Fails on any trim or AOT warning (warnings are errors).
param(
    [ValidateSet("linux-musl-x64", "linux-musl-arm64")][string]$Rid = "linux-musl-x64",
    [switch]$Docker,
    [int]$MemoryMb = 12288
)
$ErrorActionPreference = "Continue"  # docker and dotnet write progress to stderr
$repo = Resolve-Path "$PSScriptRoot/../.."
$out = "/src/artifacts/agent/$Rid"

# The protocol the source speaks, and the one the staged runtime's agent speaks (stage-runtime.ps1 records it).
$protocol = [regex]::Match((Get-Content "$repo/src/MicroVM.Protocol/AgentProtocol.cs" -Raw), 'Version\s*=\s*(\d+)').Groups[1].Value
$onWindows = $PSVersionTable.PSEdition -ne "Core" -or $IsWindows
$hostRid = if ($onWindows) { "win-x64" } elseif ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq "Arm64") { "linux-arm64" } else { "linux-x64" }
$versions = "$repo/artifacts/runtime/$hostRid/VERSIONS.txt"
$staged = if (Test-Path $versions) { (Select-String -Path $versions -Pattern '^agent_protocol=(\d+)$').Matches.Groups[1].Value }
if (-not $Docker -and $staged -ne $protocol) {
    Write-Host "No staged agent speaks protocol $protocol, so this build runs in Docker. Later builds run in a VM."
    $Docker = $true
}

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

if ($Docker) {
    docker run --rm `
        -v "${repo}:/src" `
        -v "${nuget}:/root/.nuget/packages" `
        -e MICROVM_CONTAINER_BUILD=1 `
        -w /src/src/MicroVM.Agent `
        $image `
        sh -c $script
    if ($LASTEXITCODE -ne 0) { throw "agent publish failed (exit code $LASTEXITCODE). Is Docker running?" }
}
else {
    dotnet build "$repo/build/LinuxBuild" -c Release -v q -nologo
    if ($LASTEXITCODE -ne 0) { throw "LinuxBuild build failed" }
    $linuxBuild = if ($onWindows) { "LinuxBuild.exe" } else { "LinuxBuild" }
    & "$repo/build/LinuxBuild/bin/Release/net10.0/$linuxBuild" --memory $MemoryMb `
        --share $repo /src --env MICROVM_CONTAINER_BUILD=1 `
        $image -- sh -c "cd /src/src/MicroVM.Agent && $script"
    if ($LASTEXITCODE -ne 0) { throw "agent publish failed (exit code $LASTEXITCODE)" }
}
[IO.File]::WriteAllText("$repo/artifacts/agent/$Rid/protocol", "$protocol`n")
