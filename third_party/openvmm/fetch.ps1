# Download the pinned OpenVMM CI binary and OpenVMM's x64 test kernel + initrd into <repo>\artifacts.
# Needs: gh, logged in (CI artifacts require a GitHub login). CI artifacts expire after ~90 days;
# after that, use build.ps1.
$ErrorActionPreference = "Continue"  # gh writes progress to stderr
$here = $PSScriptRoot
$repo = Resolve-Path "$here\..\.."
$pin = @{}
Get-Content "$here\VERSION" | ForEach-Object { $k, $v = $_ -split '=', 2; $pin[$k] = $v }
$short = $pin.commit.Substring(0, 8)

$bin = Join-Path $repo "artifacts\openvmm\$short"
if (-not (Test-Path "$bin\openvmm.exe")) {
    New-Item -ItemType Directory -Force $bin | Out-Null
    gh run download $pin.ci_run -R microsoft/openvmm -n $pin.ci_artifact -D $bin
    if ($LASTEXITCODE -ne 0) { throw "CI artifact download failed (expired?). Run build.ps1 instead." }
}
& "$bin\openvmm.exe" --version

$tk = Join-Path $repo "artifacts\testkernel"
if (-not (Test-Path "$tk\vmlinux")) {
    New-Item -ItemType Directory -Force "$tk\dl" | Out-Null
    $v = $pin.openvmm_deps
    gh release download $v -R microsoft/openvmm-deps -D "$tk\dl" --clobber `
        -p "openvmm-test-initrd.x86_64.$v.tar.gz" -p "openvmm-test-linux-6.18.x86_64.$v.tar.gz"
    if ($LASTEXITCODE -ne 0) { throw "test kernel download failed" }
    Get-ChildItem "$tk\dl\*.tar.gz" | ForEach-Object { tar -xzf $_.FullName -C $tk }
}
Get-ChildItem $tk -File | Select-Object Name, Length
