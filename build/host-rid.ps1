# Outputs this host's runtime RID. Windows PowerShell 5.1 has no $IsWindows, and runs only on Windows.
if ($PSVersionTable.PSEdition -ne "Core" -or $IsWindows) { "win-x64" }
elseif ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq "Arm64") { "linux-arm64" }
else { "linux-x64" }
