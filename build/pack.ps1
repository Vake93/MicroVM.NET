# Build the NuGet packages into artifacts\packages (SPEC M6): MicroVM.NET and MicroVM.NET.Runtime.win-x64.
# Stages the runtime first (build\stage-runtime.ps1), so the agent must be published (src\MicroVM.Agent\publish.ps1).
#   build\pack.ps1 [-VersionSuffix preview.2]    # default: the VersionSuffix in Directory.Build.props
#   build\pack.ps1 -VersionSuffix ""             # a release version without suffix
param([string]$VersionSuffix)
$ErrorActionPreference = "Stop"
$repo = Resolve-Path "$PSScriptRoot\.."
$out = "$repo\artifacts\packages"

& "$PSScriptRoot\stage-runtime.ps1" | Out-Null

if (Test-Path $out) { Remove-Item -Recurse -Force $out }
$common = @("-c", "Release", "-o", $out, "--nologo")
if ($PSBoundParameters.ContainsKey("VersionSuffix")) { $common += "-p:VersionSuffix=$VersionSuffix" }

# Packing MicroVM.NET also builds the runtime project it references, but doesn't pack it: pack that one first.
foreach ($project in @("src\MicroVM.Runtime.win-x64\MicroVM.Runtime.win-x64.csproj", "src\MicroVM\MicroVM.csproj")) {
    dotnet pack "$repo\$project" @common
    if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed for $project" }
}
Get-ChildItem $out -Filter *.nupkg | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
