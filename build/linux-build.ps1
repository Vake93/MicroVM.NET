# Dot-sourced by the scripts that build in a VM from this library (build\LinuxBuild). Runs in Windows PowerShell 5.1
# and in pwsh on Linux, so use forward slashes.

# Stages a runtime if none is. Any will do: restaging would ask for what the caller is about to build.
# Sets $LASTEXITCODE for the caller to check.
function Initialize-AnyRuntime {
    if (Test-Path "$PSScriptRoot/../artifacts/runtime/win-x64/VERSIONS.txt") {
        $global:LASTEXITCODE = 0
        return
    }
    Write-Host "== stage the runtime"
    dotnet msbuild "$PSScriptRoot/DevRuntime.proj" -t:Stage -v:m -nologo
}

# Builds LinuxBuild and runs it with these arguments, given as one array so that "--" reaches it.
# $LASTEXITCODE is the exit code of the command in the VM.
function Invoke-LinuxBuild([string[]]$Arguments) {
    dotnet build "$PSScriptRoot/LinuxBuild" -c Release -v q -nologo
    if ($LASTEXITCODE -ne 0) { throw "LinuxBuild build failed" }
    $exe = if ((& "$PSScriptRoot/host-rid.ps1") -like "win-*") { "LinuxBuild.exe" } else { "LinuxBuild" }
    & "$PSScriptRoot/LinuxBuild/bin/Release/net10.0/$exe" @Arguments
}
