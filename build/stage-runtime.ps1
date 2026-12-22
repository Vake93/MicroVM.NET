# Gather the pinned openvmm, kernel and agent into artifacts\runtime\<rid>\ for development runs.
# The same three files go into the MicroVM.NET.Runtime.<rid> package (M6 for win-x64).
# Prerequisite: src\MicroVM.Agent\publish.ps1. OpenVMM (with our patches) is committed under third_party\openvmm\prebuilt\ and the
# kernel under kernel\prebuilt\; rebuild them (third_party\openvmm\build.ps1, kernel\build.ps1) only after changing their pins,
# patches or config.
# -Rid: win-x64 or linux-x64; default this host's. Runs in Windows PowerShell 5.1 and in pwsh on Linux (forward slashes).
param([ValidateSet("win-x64", "linux-x64")] [string]$Rid = $(if ($PSVersionTable.PSEdition -eq "Core" -and -not $IsWindows) { "linux-x64" } else { "win-x64" }))
$ErrorActionPreference = "Stop"
$repo = Resolve-Path "$PSScriptRoot/.."
$openvmmName = if ($Rid -eq "win-x64") { "openvmm.exe" } else { "openvmm" }

function Read-Pin([string]$file) {
    $pin = @{}
    Get-Content $file | Where-Object { $_ -match '^[a-z_0-9]+=' } | ForEach-Object { $k, $v = $_ -split '=', 2; $pin[$k] = $v }
    $pin
}

$ov = Read-Pin "$repo/third_party/openvmm/VERSION"
$short = $ov.commit.Substring(0, 8)
. "$repo/third_party/openvmm/patchset.ps1"
$set = Get-OpenVmmPatchSet "$repo/third_party/openvmm"
$openvmm = "$repo/third_party/openvmm/prebuilt/$short-$($set.Id)/$Rid/$openvmmName"
# Committed; a missing one means the patches or pinned commit changed without a rebuild.
if (-not (Test-Path $openvmm)) { throw "$openvmmName ($Rid) for $short with patch set $($set.Id) not found. Run third_party\openvmm\build.ps1 (-Target $Rid) and commit its output." }

$k = Read-Pin "$repo/kernel/VERSION"
$kernel = "$repo/kernel/prebuilt/$($k.version)-$($k.build)/x86_64/vmlinux"
if (-not (Test-Path $kernel)) { throw "Kernel $($k.version)-$($k.build) not found. Run kernel\build.ps1." }

$agent = "$repo/artifacts/agent/linux-musl-x64/init"
if (-not (Test-Path $agent)) { throw "Agent not found. Run src\MicroVM.Agent\publish.ps1." }

$out = "$repo/artifacts/runtime/$Rid"
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
New-Item -ItemType Directory -Force "$out/licenses" | Out-Null
Copy-Item $openvmm "$out/$openvmmName" -Force
Copy-Item $kernel "$out/vmlinux" -Force
Copy-Item $agent "$out/init" -Force

# Licence files for the runtime package (SPEC M6): the kernel is GPL-2.0, so its licence text, exact config and
# source go with it.
$kernelDir = Split-Path $kernel
Copy-Item "$repo/kernel/prebuilt/GPL-2.0.txt" "$out/licenses/kernel-GPL-2.0.txt"
Copy-Item "$kernelDir/config" "$out/licenses/kernel-config"
Copy-Item "$kernelDir/SOURCE" "$out/licenses/kernel-SOURCE"
Copy-Item "$repo/kernel/SOURCE-OFFER.txt" "$out/licenses/kernel-SOURCE-OFFER.txt"
Copy-Item "$repo/third_party/openvmm/LICENSE" "$out/licenses/openvmm-LICENSE"
Copy-Item "$(Split-Path $openvmm)/PATCHES.txt" "$out/licenses/openvmm-PATCHES.txt"
Copy-Item "$repo/THIRD-PARTY-NOTICES.md" "$out/licenses/THIRD-PARTY-NOTICES.md"
Copy-Item "$repo/LICENSE" "$out/licenses/LICENSE"

# Repository-relative paths only: this file ships in the package. UTF-8 without BOM, also on PowerShell 5.1.
$relative = $openvmm.Substring("$repo".Length + 1).Replace('\', '/')
$versions = "openvmm=$($ov.commit) + patch set $($set.Id) ($relative)`nkernel=$($k.version)-$($k.build)`nagent_sha256=$((Get-FileHash $agent -Algorithm SHA256).Hash.ToLowerInvariant())`n"
[IO.File]::WriteAllText("$out/VERSIONS.txt", $versions, (New-Object System.Text.UTF8Encoding $false))
Get-ChildItem $out -Recurse -File | Select-Object @{ n = 'Name'; e = { $_.FullName.Substring("$out".Length + 1) } }, Length
