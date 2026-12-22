# Build openvmm.exe from the commit pinned in VERSION, with the patches in patches\ applied in name order.
# Windows x64, release profile.
# Needs: git, Rust (rustup, MSVC toolchain, 1.97 or newer), Visual Studio C++ build tools + Windows SDK.
# Output: <repo>\third_party\openvmm\prebuilt\<short commit>-<patch set>\win-x64\openvmm.exe, plus PATCHES.txt naming
# what was applied. That binary is committed (the runtime package ships it); commit the new one after changing a patch.
# Debug symbols stay in target\release\openvmm.pdb (not committed). Local paths (source, cargo home, toolchain) are
# remapped so the committed binary doesn't carry the builder's user name, and the build fails if any remain.
#
# The source goes in a short path, because Rust builds on Windows hit MAX_PATH.
#
# -Target linux-x64 or linux-arm64: builds openvmm for Linux instead, in a Linux VM from this library (build\LinuxBuild,
# dogfooding; needs the staged runtime and no Rust on the host); arm64 is cross-compiled. build-linux.sh does the work
# in the VM. Output: prebuilt\<short commit>-<patch set>\<rid>\openvmm (stripped; committed), symbols in
# artifacts\openvmm\<rid>.
param(
    [string]$WorkDir = (Join-Path $env:LOCALAPPDATA "microvm\ob"),
    [ValidateSet("win-x64", "linux-x64", "linux-arm64")] [string]$Target = "win-x64",
    [string]$RustImage = "rust:1.100.1-bookworm",
    [int]$MemoryMb = 24576
)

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

if ($Target -like "linux-*") {
    $rel = "third_party/openvmm/prebuilt/$short-$($set.Id)/$Target"
    $arch = if ($Target -eq "linux-arm64") { "aarch64" } else { "x86_64" }
    Invoke-Step "build LinuxBuild" { dotnet build "$repo\build\LinuxBuild" -c Release -v q -nologo }
    Invoke-Step "openvmm for $Target in a VM ($RustImage)" {
        & "$repo\build\LinuxBuild\bin\Release\net10.0\LinuxBuild.exe" --memory $MemoryMb --share $repo /src `
            --env "OUT=/src/$rel" --env "ARCH=$arch" $RustImage -- sh /src/third_party/openvmm/build-linux.sh
    }
    $set.Description | Set-Content "$repo\$rel\PATCHES.txt" -Encoding utf8
    Write-Host "Built $repo\$rel\openvmm"
    return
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

# Panic messages embed source paths, and the linker records the PDB's full path. Map them to neutral prefixes.
# OpenVMM's .cargo\config.toml sets rustflags per target cfg; cargo joins every matching target table, so this adds
# to them rather than replacing them. TOML literal strings ('...') keep the backslashes as they are.
$cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $env:USERPROFILE ".cargo" }
$rustupHome = if ($env:RUSTUP_HOME) { $env:RUSTUP_HOME } else { Join-Path $env:USERPROFILE ".rustup" }
$flags = @(
    "--remap-path-prefix=$src=/openvmm",
    "--remap-path-prefix=$cargoHome=/cargo",
    "--remap-path-prefix=$rustupHome=/rustup",
    "-Clink-arg=/PDBALTPATH:%_PDB%"
) | ForEach-Object { "'$_'" }
$rustflags = "target.x86_64-pc-windows-msvc.rustflags=[$($flags -join ',')]"

Push-Location $src
try {
    Invoke-Step "restore-packages" { cargo xflowey restore-packages }
    Invoke-Step "cargo build" { cargo build --release -p openvmm --config $rustflags }
} finally { Pop-Location }

$exe = "$src\target\release\openvmm.exe"
$text = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($exe))
$leaks = [regex]::Matches($text, [regex]::Escape($env:USERPROFILE), "IgnoreCase").Count
if ($leaks -gt 0) { throw "openvmm.exe still contains $leaks paths under $env:USERPROFILE; not copying it." }

$out = Join-Path $here "prebuilt\$short-$($set.Id)\win-x64"
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item $exe $out -Force
$set.Description | Set-Content "$out\PATCHES.txt" -Encoding utf8
& "$out\openvmm.exe" --version
Write-Host "Built $out\openvmm.exe"
