<#
  Installs the claude-skydive test-signed driver. Run from the unpacked package folder, in an
  elevated PowerShell:   .\install-driver.ps1
  First time only:       .\install-driver.ps1 -EnableTestSigning   (then reboot and run again)
#>
param([switch]$EnableTestSigning)
$ErrorActionPreference = "Stop"

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { throw "Run this from an elevated PowerShell (Run as administrator)." }

$testsigning = (bcdedit /enum "{current}" | Select-String -Pattern "testsigning\s+Yes") -ne $null
if (-not $testsigning) {
    if ($EnableTestSigning) {
        bcdedit /set testsigning on | Out-Null
        Write-Host "Test signing is now on. Reboot, then run .\install-driver.ps1 again." -ForegroundColor Yellow
        Write-Host "Secure Boot must be off in the firmware for test signing to take effect."
        exit 0
    }
    throw "Test signing is off, so Windows will not load this test-signed driver. Run .\install-driver.ps1 -EnableTestSigning, reboot, and run it again."
}

$root = $PSScriptRoot
$cer = Join-Path $root "driver\ClaudeSkydiveVhf.cer"
$inf = Join-Path $root "driver\ClaudeSkydiveVhf.inf"
if (-not (Test-Path $inf)) { throw "No driver\ClaudeSkydiveVhf.inf next to this script." }

# Trust the test certificate the driver was signed with, on this machine only.
Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null

& (Join-Path $root "claude-skydive-install.exe") install $inf
if ($LASTEXITCODE) { exit $LASTEXITCODE }
& (Join-Path $root "claude-skydive-install.exe") status
Write-Host "Done. Start skydived.exe; its tray menu should say 'Backend: driver'."
