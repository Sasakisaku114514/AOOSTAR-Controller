#requires -Version 7.4
param([string]$Tag)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\CommunityVersion.ps1"

$release = Get-CommunityVersion -Tag $Tag
$release | Format-List
$valid = @{
    Package='1.2.3'; FileVersion='1.2.3.10'; DotnetVersion='1.2.3'
    CargoVersion='1.2.3'; Tag='v1.2.3.10'
}
if ((Resolve-CommunityVersion @valid).Installer -cne 'AOOSTAR-Controller-Setup-1.2.3.10-x64.exe') {
    throw 'The installer filename lost the build revision.'
}
$preview = Resolve-CommunityVersion '1.2.3-rc.2' '1.2.3.11' '1.2.3' '1.2.3-rc.2' 'v1.2.3.11-rc.2'
if ($preview.Installer -cne 'AOOSTAR-Controller-Setup-1.2.3.11-rc.2-x64.exe') { throw 'Lost release candidate suffix.' }
foreach ($change in @(
    @{FileVersion='1.2.3'}, @{FileVersion='1.2.3.04'}, @{FileVersion='1.2.3.65536'},
    @{FileVersion='1.2.4.10'}, @{Package='1.2.3.10'}, @{DotnetVersion='1.2.4'},
    @{CargoVersion='1.2.3-beta'}, @{Tag='v1.2.3'}, @{Tag='v1.2.3.11'}, @{Tag='v1.2.3.10-rc'}
)) {
    $bad = $valid.Clone()
    foreach ($key in $change.Keys) { $bad[$key] = $change[$key] }
    try { $null = Resolve-CommunityVersion @bad }
    catch { continue }
    throw "Incorrectly accepted $(ConvertTo-Json $bad -Compress)"
}
Write-Host 'Version consistency and regression tests passed.'
