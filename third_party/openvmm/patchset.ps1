# Shared by build.ps1 and build\stage-runtime.ps1: identifies the set of OpenVMM patches, so a binary built from an
# older set is never staged by mistake.
function Get-OpenVmmPatchSet([string]$openvmmDir) {
    $files = @(Get-ChildItem "$openvmmDir\patches\*.patch" -ErrorAction SilentlyContinue | Sort-Object Name)
    $lines = $files | ForEach-Object { "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)" }
    $joined = ($lines -join "`n")
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($joined))
    } finally { $sha.Dispose() }
    $id = "p" + (-join ($hash[0..3] | ForEach-Object { $_.ToString("x2") }))
    if ($files.Count -eq 0) { $id = "local" }
    [pscustomobject]@{ Files = $files; Id = $id; Description = $joined }
}
