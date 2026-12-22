# Undo build\setup-test-volume.ps1: remove the startup task, detach the disk, clear MICROVM_TEST_NONNTFS_DIR for the
# current user, and delete the disk file (keep it with -KeepDisk). Run as administrator. Safe to run again.
param(
    [string]$Path = (Join-Path (Resolve-Path "$PSScriptRoot\..") "artifacts\test-volume\exfat.vhdx"),
    [switch]$KeepDisk
)
$ErrorActionPreference = "Stop"
$TaskName = "MicroVM test volume"
$Variable = "MICROVM_TEST_NONNTFS_DIR"

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this from an administrator PowerShell: detaching a virtual disk needs it."
}
$Path = [IO.Path]::GetFullPath($Path)

if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    Write-Host "== Removed the startup task '$TaskName'"
}

if (Test-Path $Path) {
    if ((Get-DiskImage -ImagePath $Path).Attached) {
        Dismount-DiskImage -ImagePath $Path | Out-Null
        Write-Host "== Detached $Path"
    }
    if (-not $KeepDisk) {
        Remove-Item -LiteralPath $Path -Force -Confirm:$false
        Write-Host "== Deleted $Path"
    }
} else {
    Write-Host "== No disk at $Path"
}

if ([Environment]::GetEnvironmentVariable($Variable, "User")) {
    [Environment]::SetEnvironmentVariable($Variable, $null, "User")
    Write-Host "== Cleared $Variable for user $env:USERNAME"
}
Write-Host "Done."
