# Build openvmm.exe from the commit pinned in VERSION, with the patches in patches\ applied in name order.
# Windows x64, release profile. Needs git, Rust (MSVC toolchain, 1.97+), Visual Studio C++ build tools + Windows SDK.
# Output (committed): <repo>\third_party\openvmm\prebuilt\<short commit>-<patch set>\win-x64\openvmm.exe + PATCHES.txt.
# Symbols stay in target\release\openvmm.pdb. Local paths are remapped so the binary doesn't carry the builder's user
# name, and the build fails if any remain. The source goes in a short path because Rust builds hit MAX_PATH.
#
# -Target linux-x64 or linux-arm64: builds for Linux in a VM from this library (needs the staged runtime, no Rust on
# the host; build-linux.sh does the work). Output: prebuilt\<short commit>-<patch set>\<rid>\openvmm.
param(
    [string]$WorkDir = (Join-Path $env:LOCALAPPDATA "microvm\ob"),
    [ValidateSet("win-x64", "linux-x64", "linux-arm64")] [string]$Target = "win-x64",
    [string]$RustImage = "rust:1.100.1-bookworm@sha256:ee8a3230f0354f37138a93947f3e75893448215e160623e125340aa2da114b1d",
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

# stage-runtime.ps1 checks the binary against SHA256SUMS.
function Write-BuildFacts([string]$dir, [string]$binary) {
    $set.Description | Set-Content "$dir\PATCHES.txt" -Encoding utf8
    $hash = (Get-FileHash "$dir\$binary" -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$dir\SHA256SUMS", "$hash  $binary`n")
}

function Invoke-Step([string]$what, [scriptblock]$cmd) {
    Write-Host "== $what"
    & $cmd
    if ($LASTEXITCODE -ne 0) { throw "$what failed with exit code $LASTEXITCODE" }
}

if ($Target -like "linux-*") {
    $rel = "third_party/openvmm/prebuilt/$short-$($set.Id)/$Target"
    $arch = if ($Target -eq "linux-arm64") { "aarch64" } else { "x86_64" }
    # Any staged runtime will do. Restaging would ask for openvmm with the current patches, which may not be built yet.
    if (-not (Test-Path "$repo\artifacts\runtime\win-x64\VERSIONS.txt")) {
        Invoke-Step "stage the runtime" { dotnet msbuild "$repo\build\DevRuntime.proj" -t:Stage -v:m -nologo }
    }
    Invoke-Step "build LinuxBuild" { dotnet build "$repo\build\LinuxBuild" -c Release -v q -nologo }
    Invoke-Step "openvmm for $Target in a VM ($RustImage)" {
        & "$repo\build\LinuxBuild\bin\Release\net10.0\LinuxBuild.exe" --memory $MemoryMb --share $repo /src `
            --env "OUT=/src/$rel" --env "ARCH=$arch" $RustImage -- sh /src/third_party/openvmm/build-linux.sh
    }
    Write-BuildFacts ([IO.Path]::GetFullPath("$repo\$rel")) "openvmm"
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

# Panic messages and the PDB path embed local paths; map them to neutral prefixes. Cargo joins every matching
# rustflags table, so this adds to OpenVMM's .cargo\config.toml rather than replacing it.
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
    Invoke-Step "cargo build" { cargo build --locked --release -p openvmm --config $rustflags }
} finally { Pop-Location }

$exe = "$src\target\release\openvmm.exe"
$text = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($exe))
$leaks = [regex]::Matches($text, [regex]::Escape($env:USERPROFILE), "IgnoreCase").Count
if ($leaks -gt 0) { throw "openvmm.exe still contains $leaks paths under $env:USERPROFILE; not copying it." }

$out = Join-Path $here "prebuilt\$short-$($set.Id)\win-x64"
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item $exe $out -Force
Write-BuildFacts $out "openvmm.exe"
& "$out\openvmm.exe" --version
Write-Host "Built $out\openvmm.exe"
