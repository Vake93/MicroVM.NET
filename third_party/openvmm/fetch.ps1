# Download OpenVMM's x64 test kernel + initrd (pinned openvmm-deps release) into <repo>\artifacts\testkernel.
# Needs: gh. openvmm.exe itself comes from build.ps1: we apply patches (patches\), so the CI binary won't do.
$ErrorActionPreference = "Continue"  # gh writes progress to stderr
$here = $PSScriptRoot
$repo = Resolve-Path "$here\..\.."
$pin = @{}
Get-Content "$here\VERSION" | ForEach-Object { $k, $v = $_ -split '=', 2; $pin[$k] = $v }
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
