# Do not replace the supplied AOOSTAR artwork during a community build.
$ErrorActionPreference = 'Stop'
$assets = Join-Path $PSScriptRoot '../src/AOOSTAR.UI/Assets'
foreach ($name in 'appicon.ico','brand-light.png','brand-dark.png','badge-light.png','badge-dark.png') {
    $asset = Get-Item -LiteralPath (Join-Path $assets $name)
    if ($asset.Length -eq 0) { throw "Missing artwork $name" }
    Get-FileHash -LiteralPath $asset.FullName -Algorithm SHA256
}
