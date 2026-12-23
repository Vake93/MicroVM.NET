# Makes an exFAT VHDX volume for the non-NTFS share tests and keeps it attached across restarts. Run as administrator;
# safe to run again. It creates the VHDX (reused if -Path exists), attaches it as drive -Letter with a folder t\,
# registers a startup task "MicroVM test volume" to reattach it, and sets MICROVM_TEST_NONNTFS_DIR for the user.
# build\remove-test-volume.ps1 undoes all of this.
# The disk and the diskpart script go under Program Files, where only administrators can write: this script and the
# startup task act on them with full rights. Give -Path another folder only on a throwaway machine.
param(
    [string]$Path = "$env:ProgramFiles\MicroVM test volume\exfat.vhdx",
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
    $scriptDir = New-Item -ItemType Directory -Force "$env:ProgramFiles\MicroVM test volume"
    $script = Join-Path $scriptDir.FullName "$([Guid]::NewGuid()).txt"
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
