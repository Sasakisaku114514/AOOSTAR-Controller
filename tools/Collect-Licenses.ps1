#requires -Version 7.4
param([Parameter(Mandatory)][string]$Stage, [Parameter(Mandatory)][System.Collections.IDictionary]$CargoInfo)
$ErrorActionPreference = 'Stop'
$notices = "$Stage\licenses"
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$HOME\.nuget\packages" }
$packages = Get-ChildItem -LiteralPath "$Stage\app" -Filter '*.deps.json' -Recurse -File |
    ForEach-Object { (Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json -AsHashtable).libraries.Keys } |
    Where-Object { $_ -notlike 'AOOSTAR*' } | Sort-Object -Unique
$index = @('Community build dependencies', '', '.NET packages and runtime packs', '')
foreach ($package in $packages) {
    $id = $package -replace '^runtimepack\.', ''
    $path = Join-Path $cache $id.ToLowerInvariant()
    $name = $id.Replace('/', '-')
    [xml]$spec = Get-Content -LiteralPath (Get-ChildItem -LiteralPath $path -Filter '*.nuspec' -File | Select-Object -First 1).FullName -Raw
    $info = $spec.package.metadata
    $index += "$id    $($info.authors)    $($info.copyright)    https://www.nuget.org/packages/$id"
    foreach ($item in Get-ChildItem -LiteralPath $path -File | Where-Object Name -Match '^(LICENSE|THIRD-PARTY-NOTICES|NOTICE)\b') {
        Copy-Item -LiteralPath $item.FullName -Destination "$notices\$name-$($item.Name)"
    }
}
$index += @('', 'Cargo packages for Windows, including build tools', '')
foreach ($crate in $CargoInfo.packages) {
    if (!$crate.source) { continue }
    $path = Split-Path -LiteralPath $crate.manifest_path
    $name = "$($crate.name)-$($crate.version)"
    $index += "$name    $($crate.license)    $($crate.repository)"
    foreach ($item in Get-ChildItem -LiteralPath $path -File | Where-Object Name -Match '^(LICEN[CS]E|COPYING|NOTICE|COPYRIGHT)') {
        Copy-Item -LiteralPath $item.FullName -Destination "$notices\$name-$($item.Name)"
    }
    if ($crate.name -eq 'epaint_default_fonts') {
        foreach ($item in Get-ChildItem -LiteralPath "$path\fonts" -Filter '*.txt' -File) {
            Copy-Item -LiteralPath $item.FullName -Destination "$notices\$name-$($item.Name)"
        }
    }
    if ($crate.name -eq 'ab_glyph') {
        Copy-Item -LiteralPath "$path\LICENSE" -Destination "$notices\Apache-2.0.txt"
    }
    if ($crate.name -eq 'error-code') {
        Copy-Item -LiteralPath "$path\LICENSE" -Destination "$notices\BSL-1.0.txt"
    }
}
$index += @('', 'For packages without a bundled text file, see Apache-2.0.txt (including egui and HidSharp),',
    'BSL-1.0.txt (clipboard-win), MPL-2.0.txt (hardware libraries), and the .NET runtime MIT terms.',
    'See THIRD-PARTY-NOTICES.md and docs/DEPENDENCIES.md for credits and corresponding source links.')
$index | Set-Content -LiteralPath "$notices\INDEX.txt" -Encoding utf8
foreach ($name in @('Apache-2.0.txt','BSL-1.0.txt','MPL-2.0.txt','bibibobo-MIT.txt','AOOSTAR-Gauge-MIT.txt')) {
    if (!(Test-Path -LiteralPath "$notices\$name")) { throw "Missing license $name" }
}
