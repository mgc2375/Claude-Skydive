<#
  Installs the fast ONNX decision model from the "laya-onnx" CI artifact (a zip you downloaded from
  the repository's Actions page), checking each file against the manifest's SHA-256.
      .\install-models.ps1 -Zip C:\Users\me\Downloads\laya-onnx.zip
  Without it the daemon still works: it downloads the Laya checkpoint itself and runs the exact
  pure-C# engine, only slower.
#>
param([Parameter(Mandatory = $true)][string]$Zip)
$ErrorActionPreference = "Stop"
$target = Join-Path $env:LOCALAPPDATA "MultiCursor\models\onnx"
New-Item -ItemType Directory -Force $target | Out-Null
$tmp = Join-Path $env:TEMP ("laya-onnx-" + [guid]::NewGuid())
Expand-Archive -Path $Zip -DestinationPath $tmp
$manifest = Get-Content (Join-Path $tmp "manifest.json") | ConvertFrom-Json
foreach ($p in $manifest.files.PSObject.Properties) {
    $file = Join-Path $tmp $p.Name
    $hash = (Get-FileHash $file -Algorithm SHA256).Hash.ToLower()
    if ($hash -ne $p.Value) { throw "$($p.Name) does not match the manifest ($hash); not installing." }
    Copy-Item $file $target -Force
}
Copy-Item (Join-Path $tmp "manifest.json") $target -Force
Remove-Item $tmp -Recurse -Force
Write-Host "Installed to $target. Restart multicursord.exe; its state.md names the decision model in use."
