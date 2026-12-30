# Windows package metadata only. This script is never copied to the installed application.
function Resolve-CommunityVersion {
    param(
        [Parameter(Mandatory)][string]$Package,
        [Parameter(Mandatory)][string]$FileVersion,
        [Parameter(Mandatory)][string]$DotnetVersion,
        [Parameter(Mandatory)][string]$CargoVersion,
        [string]$Tag
    )
    $part = '(?:0|[1-9][0-9]*)'
    if ($Package -cnotmatch "^($part\.$part\.$part)(-(?:alpha|beta|rc)(?:\.$part)?)?\z") {
        throw "Invalid package version '$Package'."
    }
    $core = $Matches[1]
    $suffix = $Matches[2]
    if ($DotnetVersion -cne $core -or $CargoVersion -cne $Package) {
        throw "Version mismatch. .NET $DotnetVersion, package $Package, Cargo $CargoVersion."
    }
    if ($FileVersion -cnotmatch ('^' + [regex]::Escape($core) + '\.' + $part + '\z')) {
        throw "Expected a four-part file version starting with $core."
    }
    foreach ($number in $FileVersion.Split('.')) {
        if ([long]$number -gt 65534) { throw "Version component out of range in $FileVersion." }
    }
    $display = $FileVersion + $suffix
    if ($Tag -and $Tag -cne "v$display") { throw "Tag '$Tag' must be v$display." }
    [pscustomobject]@{
        Package = $Package
        Numeric = $FileVersion
        Display = $display
        Tag = "v$display"
        Installer = "AOOSTAR-Controller-Setup-$display-x64.exe"
    }
}

function Get-CommunityVersion {
    param([string]$Tag, [string]$Root = "$PSScriptRoot\..")
    $props = ([xml][IO.File]::ReadAllText("$Root\Directory.Build.props")).Project
    $manifest = "$Root\src\AOOSTAR.RustUI\Cargo.toml"
    $json = & cargo metadata --manifest-path $manifest --format-version 1 --locked --offline --no-deps
    if ($LASTEXITCODE) { throw 'Unable to read Cargo version.' }
    $desktop = @(($json | ConvertFrom-Json -Depth 100).packages | Where-Object name -eq 'aoostar-desktop')
    if ($desktop.Count -ne 1) { throw 'Expected exactly one desktop package.' }
    $versions = @{
        Package = $props.SelectSingleNode('PropertyGroup/AOOSTARAlphaVersion').InnerText
        FileVersion = $props.SelectSingleNode('PropertyGroup/FileVersion').InnerText
        DotnetVersion = $props.SelectSingleNode('PropertyGroup/Version').InnerText
        CargoVersion = $desktop[0].version
        Tag = $Tag
    }
    Resolve-CommunityVersion @versions
}

function Test-SetupResources {
    param([string]$Exe, [string]$LogDir, [switch]$WithPayload)
    $ErrorActionPreference = 'Stop'
    $null = New-Item -ItemType Directory -Path $LogDir -Force
    $probes = @('--probe-text=all')
    if ($WithPayload) { $probes += '--dry-run' }
    foreach ($probe in $probes) {
        $name = if ($probe -eq '--dry-run') { 'dry-run' } else { 'languages' }
        $log = Join-Path $LogDir "$name.log"
        $stdout = Join-Path $LogDir "$name.txt"
        $process = Start-Process -FilePath $Exe -ArgumentList @($probe,'--log',('"' + $log + '"')) -WindowStyle Hidden -PassThru -RedirectStandardOutput $stdout
        try {
            if (!$process.WaitForExit(120000)) {
                $process.Kill()
                throw "Setup $probe timed out."
            }
            $process.WaitForExit()
            if ($process.ExitCode -ne 0) { throw "Setup $probe failed. See $log." }
        } finally { $process.Dispose() }
        if ($name -eq 'languages') {
            if (!(Select-String -LiteralPath $stdout -Quiet -Pattern '^PROBE-TEXT-SUMMARY total=8 failed=0')) {
                throw "Expected all eight setup languages. See $stdout."
            }
        } elseif (!(Select-String -LiteralPath $log -Quiet -SimpleMatch 'result=PASS')) {
            throw "Missing setup dry run result. See $log."
        }
        Write-Host "Passed $probe"
    }
}
