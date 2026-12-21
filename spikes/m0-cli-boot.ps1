# M0.2: boot the OpenVMM test kernel + initrd from the command line.
# Console goes to a file. Extra openvmm arguments can be passed after the named ones.
param(
    [int]$Seconds = 15,
    [string]$Name = "cli-boot",
    [string]$Cmdline = "console=ttyS0 panic=-1 initcall_blacklist=hv_sock_init",
    [string[]]$Extra = @(),
    [string]$Kernel = ""
)
$ErrorActionPreference = "Stop"
$root = Resolve-Path "$PSScriptRoot\..\artifacts"
$out = Join-Path $root "run\$Name"
New-Item -ItemType Directory -Force $out | Out-Null
Remove-Item "$out\*" -Force -ErrorAction SilentlyContinue

$psi = [System.Diagnostics.ProcessStartInfo]::new((Join-Path $root "openvmm\ea38b801\openvmm.exe"))
# Windows PowerShell 5.1 has no ProcessStartInfo.ArgumentList, so quote by hand.
if (-not $Kernel) { $Kernel = "$root\testkernel\vmlinux" }
$argv = @('-k', $Kernel, '-r', "$root\testkernel\initrd",
          '-c', $Cmdline, '-m', '512MB', '--com1', "file=$out\console.txt") + $Extra
$psi.Arguments = ($argv | ForEach-Object { if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ } }) -join ' '
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true

$p = [System.Diagnostics.Process]::Start($psi)
$so = $p.StandardOutput.ReadToEndAsync()
$se = $p.StandardError.ReadToEndAsync()
$exited = $p.WaitForExit($Seconds * 1000)
if (-not $exited) { $p.Kill(); $p.WaitForExit() }
"exited by itself: $exited, exit code: $($p.ExitCode)"
"--- stdout"; $so.Result
"--- stderr"; $se.Result
"--- console (tail)"
if (Test-Path "$out\console.txt") { Get-Content "$out\console.txt" -Tail 30 } else { "(no console file)" }
