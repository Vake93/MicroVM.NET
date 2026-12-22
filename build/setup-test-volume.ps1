# Make an exFAT volume for the non-NTFS share tests (NonNtfsShareTests) and keep it attached across restarts.
# Run once, as administrator: attaching a virtual disk needs it. It is safe to run again.
#
#   1. Creates a dynamically expanding VHDX formatted exFAT (unless -Path already exists, which is reused as is).
#   2. Attaches it and gives it drive letter -Letter, with a folder t\ for the tests.
#   3. Registers the scheduled task "MicroVM test volume", run as SYSTEM at startup, to attach it again.
#   4. Sets MICROVM_TEST_NONNTFS_DIR for the current user, so new shells run the share suite there.
#
# The disk file is not tracked by git (artifacts\ is ignored). build\remove-test-volume.ps1 undoes all of this.
param(
    [string]$Path = (Join-Path (Resolve-Path "$PSScriptRoot\..") "artifacts\test-volume\exfat.vhdx"),
    [ValidatePattern('^[D-Zd-z]$')][string]$Letter = "R",
    [ValidateRange(8, 256)][int]$SizeGB = 16
)
$ErrorActionPreference = "Stop"
$TaskName = "MicroVM test volume"
$Variable = "MICROVM_TEST_NONNTFS_DIR"

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this from an administrator PowerShell: attaching a virtual disk needs it."
}
$Path = [IO.Path]::GetFullPath($Path)
$Letter = $Letter.ToUpperInvariant()

# Attach the disk if it isn't, and give its largest partition the letter. Run here and, as the same text, by the
# startup task, so the two can't drift apart.
$attach = @"
`$ErrorActionPreference = 'Stop'
`$p = '$($Path.Replace("'", "''"))'
if (-not (Get-DiskImage -ImagePath `$p).Attached) { Mount-DiskImage -ImagePath `$p | Out-Null }
`$part = Get-DiskImage -ImagePath `$p | Get-Disk | Get-Partition | Sort-Object Size -Descending | Select-Object -First 1
if ([string]`$part.DriveLetter -ne '$Letter') { `$part | Set-Partition -NewDriveLetter '$Letter' }
"@

function Test-OurVolume {
    if (-not (Test-Path $Path)) { return $false }
    $img = Get-DiskImage -ImagePath $Path
    if (-not $img.Attached) { return $false }
    $parts = $img | Get-Disk | Get-Partition
    return [bool]($parts | Where-Object { [string]$_.DriveLetter -eq $Letter })
}

# The letter must be free, or already ours.
if ((Get-Volume -DriveLetter $Letter -ErrorAction SilentlyContinue) -and -not (Test-OurVolume)) {
    throw "Drive $Letter`: is used by another volume. Pick a free letter with -Letter."
}

if (-not (Test-Path $Path)) {
    Write-Host "== Creating $SizeGB GB exFAT disk at $Path"
    New-Item -ItemType Directory -Force (Split-Path $Path) | Out-Null
    $script = Join-Path ([IO.Path]::GetTempPath()) "microvm-test-volume.txt"
    @"
create vdisk file="$Path" maximum=$($SizeGB * 1024) type=expandable
select vdisk file="$Path"
attach vdisk
create partition primary
format fs=exfat label=MICROVM quick
assign letter=$Letter
"@ | Set-Content $script -Encoding ascii
    try {
        diskpart /s $script | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "diskpart failed with exit code $LASTEXITCODE" }
    } finally { Remove-Item $script -ErrorAction SilentlyContinue }
} else {
    Write-Host "== Using the existing disk $Path"
}

Write-Host "== Attaching as $Letter`:"
& ([scriptblock]::Create($attach))
$fs = (Get-Volume -DriveLetter $Letter).FileSystem
if ($fs -eq "NTFS") { throw "$Letter`: is NTFS; the share tests need another file system (exFAT or FAT32)." }
$testDir = "$Letter`:\t"
New-Item -ItemType Directory -Force $testDir | Out-Null

Write-Host "== Registering the startup task '$TaskName'"
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($attach))
$action = New-ScheduledTaskAction -Execute "powershell.exe" `
    -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand $encoded"
$trigger = New-ScheduledTaskTrigger -AtStartup
$system = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $system `
    -Description "Attaches $Path as $Letter`: for MicroVM.NET's share tests. Remove with build\remove-test-volume.ps1." `
    -Force | Out-Null

# Set for the user running this; with UAC that is the signed-in user.
[Environment]::SetEnvironmentVariable($Variable, $testDir, "User")
Write-Host "== $Variable=$testDir set for user $env:USERNAME (new shells see it)"
Write-Host "Done: $testDir on $fs."
