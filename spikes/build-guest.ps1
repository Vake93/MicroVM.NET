# Publish an M0 guest project as a static linux-musl-x64 Native AOT binary,
# inside Microsoft's Alpine AOT SDK container. Output: artifacts/guest/<project>/
# gcompat: Grpc.Tools ships a glibc protoc, and Alpine is musl.
param([string]$Project = "M0.Guest")
# Not "Stop": Windows PowerShell treats docker's progress on stderr as an error.
$ErrorActionPreference = "Continue"
$repo = Resolve-Path "$PSScriptRoot\.."
$image = "mcr.microsoft.com/dotnet/sdk:10.0-alpine-aot"

docker run --rm `
    -v "${repo}:/src" `
    -v microvm-nuget:/root/.nuget/packages `
    -w "/src/spikes/$Project" `
    $image `
    sh -c "apk add --no-cache -q gcompat libstdc++ file && dotnet publish -c Release -o /src/artifacts/guest/$Project -p:IntermediateOutputPath=/tmp/obj/ -p:BaseOutputPath=/tmp/bin/ && file /src/artifacts/guest/$Project/* 2>/dev/null || ls -la /src/artifacts/guest/$Project"
if ($LASTEXITCODE -ne 0) { throw "guest build failed" }
