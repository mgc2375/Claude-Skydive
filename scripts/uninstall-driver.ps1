<# Removes the multi-cursor device. Run in an elevated PowerShell. #>
$ErrorActionPreference = "Stop"
& (Join-Path $PSScriptRoot "multicursor-install.exe") uninstall
Write-Host "To also turn test signing off: bcdedit /set testsigning off, then reboot."
