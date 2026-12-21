# Gather the pinned openvmm.exe, kernel and agent into artifacts\runtime\win-x64\ for development runs.
# The same three files go into the MicroVM.NET.Runtime.win-x64 package in M6.
# Prerequisites: third_party\openvmm\fetch.ps1 (or build.ps1) and src\MicroVM.Agent\publish.ps1. The kernel is committed
# under kernel\prebuilt\; rebuild it with kernel\build.ps1 only after changing kernel\VERSION or its config.
$ErrorActionPreference = "Stop"
$repo = Resolve-Path "$PSScriptRoot\.."

function Read-Pin([string]$file) {
    $pin = @{}
    Get-Content $file | Where-Object { $_ -match '^[a-z_0-9]+=' } | ForEach-Object { $k, $v = $_ -split '=', 2; $pin[$k] = $v }
    $pin
}

$ov = Read-Pin "$repo\third_party\openvmm\VERSION"
$short = $ov.commit.Substring(0, 8)
$openvmm = @("$repo\artifacts\openvmm\$short\openvmm.exe", "$repo\artifacts\openvmm\$short-local\openvmm.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $openvmm) { throw "openvmm.exe for $short not found. Run third_party\openvmm\fetch.ps1 or build.ps1." }

$k = Read-Pin "$repo\kernel\VERSION"
$kernel = "$repo\kernel\prebuilt\$($k.version)-$($k.build)\x86_64\vmlinux"
if (-not (Test-Path $kernel)) { throw "Kernel $($k.version)-$($k.build) not found. Run kernel\build.ps1." }

$agent = "$repo\artifacts\agent\linux-musl-x64\init"
if (-not (Test-Path $agent)) { throw "Agent not found. Run src\MicroVM.Agent\publish.ps1." }

$out = "$repo\artifacts\runtime\win-x64"
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item $openvmm "$out\openvmm.exe" -Force
Copy-Item $kernel "$out\vmlinux" -Force
Copy-Item $agent "$out\init" -Force
@"
openvmm=$($ov.commit) ($openvmm)
kernel=$($k.version)-$($k.build)
agent_sha256=$((Get-FileHash $agent -Algorithm SHA256).Hash.ToLowerInvariant())
"@ | Set-Content "$out\VERSIONS.txt" -Encoding utf8
Get-ChildItem $out | Select-Object Name, Length
