# Publish the agent as a static linux-musl Native AOT binary, inside Microsoft's Alpine AOT SDK container.
# Output: <repo>\artifacts\agent\linux-musl-x64\init  (plus init.dbg)
# Fails on any trim or AOT warning (warnings are errors).
param([string]$Rid = "linux-musl-x64")
$ErrorActionPreference = "Continue"  # docker writes progress to stderr
$repo = Resolve-Path "$PSScriptRoot\..\.."
$image = "mcr.microsoft.com/dotnet/sdk:10.0-alpine-aot"
$out = "/src/artifacts/agent/$Rid"

docker run --rm `
    -v "${repo}:/src" `
    -v microvm-nuget:/root/.nuget/packages `
    -w /src/src/MicroVM.Agent `
    $image `
    sh -c "apk add --no-cache -q gcompat libstdc++ file >/dev/null && dotnet publish -c Release -r $Rid -o $out -p:IntermediateOutputPath=/tmp/obj/ -p:BaseOutputPath=/tmp/bin/ && file $out/init && ls -l $out/init"
if ($LASTEXITCODE -ne 0) { throw "agent publish failed" }
