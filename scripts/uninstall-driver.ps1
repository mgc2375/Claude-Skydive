<# Removes the claude-skydive device. Run in an elevated PowerShell. #>
$ErrorActionPreference = "Stop"
& (Join-Path $PSScriptRoot "claude-skydive-install.exe") uninstall
Write-Host "To also turn test signing off: bcdedit /set testsigning off, then reboot."
