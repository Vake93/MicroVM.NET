# Build the NuGet packages into artifacts\packages (SPEC M6, M7): MicroVM.NET and a runtime package per host,
# MicroVM.NET.Runtime.win-x64, .linux-x64 and .linux-arm64. Stages every runtime first (build\stage-runtime.ps1),
# so the agents must be published (src\MicroVM.Agent\publish.ps1 -Rid linux-musl-x64, and -Rid linux-musl-arm64).
#   build\pack.ps1 [-VersionSuffix preview.2]    # default: the VersionSuffix in Directory.Build.props
#   build\pack.ps1 -VersionSuffix ""             # a release version without suffix
param([string]$VersionSuffix)
$ErrorActionPreference = "Stop"
$repo = Resolve-Path "$PSScriptRoot\.."
$out = "$repo\artifacts\packages"
$rids = @("win-x64", "linux-x64", "linux-arm64")

foreach ($rid in $rids) { & "$PSScriptRoot\stage-runtime.ps1" -Rid $rid | Out-Null }

if (Test-Path $out) { Remove-Item -Recurse -Force $out }
$common = @("-c", "Release", "-o", $out, "--nologo")
if ($PSBoundParameters.ContainsKey("VersionSuffix")) { $common += "-p:VersionSuffix=$VersionSuffix" }

# Packing MicroVM.NET also builds the runtime projects it references, but doesn't pack them: pack those first.
$projects = @($rids | ForEach-Object { "src\MicroVM.Runtime.$_\MicroVM.Runtime.$_.csproj" }) + "src\MicroVM\MicroVM.csproj"
foreach ($project in $projects) {
    dotnet pack "$repo\$project" @common
    if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed for $project" }
}
Get-ChildItem $out -Filter *.nupkg | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
