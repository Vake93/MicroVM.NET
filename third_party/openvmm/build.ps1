# Build openvmm.exe from the commit pinned in VERSION, with the patches in patches\ applied in name order.
# Windows x64, release profile.
# Needs: git, Rust (rustup, MSVC toolchain, 1.97 or newer), Visual Studio C++ build tools + Windows SDK.
# Output: <repo>\artifacts\openvmm\<short commit>-<patch set>\openvmm.exe, plus PATCHES.txt naming what was applied.
#
# The source goes in a short path, because Rust builds on Windows hit MAX_PATH.
param([string]$WorkDir = (Join-Path $env:LOCALAPPDATA "microvm\ob"))

$ErrorActionPreference = "Continue"  # git and cargo write progress to stderr
$here = $PSScriptRoot
$repo = Resolve-Path "$here\..\.."
. "$here\patchset.ps1"
$pin = @{}
Get-Content "$here\VERSION" | ForEach-Object { $k, $v = $_ -split '=', 2; $pin[$k] = $v }
$commit = $pin.commit
$short = $commit.Substring(0, 8)
$src = Join-Path $WorkDir $short
$set = Get-OpenVmmPatchSet $here

function Invoke-Step([string]$what, [scriptblock]$cmd) {
    Write-Host "== $what"
    & $cmd
    if ($LASTEXITCODE -ne 0) { throw "$what failed with exit code $LASTEXITCODE" }
}

if (-not (Test-Path "$src\.git")) {
    New-Item -ItemType Directory -Force $src | Out-Null
    Invoke-Step "git init" { git -C $src init -q }
    Invoke-Step "git remote" { git -C $src remote add origin https://github.com/microsoft/openvmm.git }
}
Invoke-Step "fetch $commit" { git -C $src fetch -q --depth 1 origin $commit }
# --force and clean undo any earlier patching, so the patches always apply to the pristine commit.
Invoke-Step "checkout" { git -C $src -c core.autocrlf=false checkout -q --force FETCH_HEAD }
Invoke-Step "clean" { git -C $src clean -q -fd -e target }
foreach ($p in $set.Files) {
    Invoke-Step "apply $($p.Name)" { git -C $src apply --whitespace=nowarn $p.FullName }
}

Push-Location $src
try {
    Invoke-Step "restore-packages" { cargo xflowey restore-packages }
    Invoke-Step "cargo build" { cargo build --release -p openvmm }
} finally { Pop-Location }

$out = Join-Path $repo "artifacts\openvmm\$short-$($set.Id)"
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item "$src\target\release\openvmm.exe" $out -Force
$set.Description | Set-Content "$out\PATCHES.txt" -Encoding utf8
& "$out\openvmm.exe" --version
Write-Host "Built $out\openvmm.exe"
