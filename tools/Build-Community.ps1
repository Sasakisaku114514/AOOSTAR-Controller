#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PawnIoSetup,
    [string]$OutputDir = "$PSScriptRoot\..\artifacts\community",
    [string]$VcRuntimeDir = "$env:windir\System32",
    [switch]$Offline
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..").Path
$PawnIoSetup = (Resolve-Path -LiteralPath $PawnIoSetup).Path
$properties = ([xml][IO.File]::ReadAllText("$root\Directory.Build.props")).Project
$versionLabel = $properties.SelectSingleNode('PropertyGroup/AOOSTARAlphaVersion').InnerText
$numericVersion = $properties.SelectSingleNode('PropertyGroup/FileVersion').InnerText
if ($versionLabel -notmatch '^\d+\.\d+\.\d+(-(?:alpha|beta|rc)(?:\.\d+)?)?$' -or
    $numericVersion -notmatch '^\d+\.\d+\.\d+\.\d+$' -or
    !($numericVersion.StartsWith($versionLabel.Split('-')[0] + '.'))) {
    throw 'Invalid community package version.'
}
$OutputDir = [IO.Path]::GetFullPath($OutputDir, $PWD.Path)
. "$PSScriptRoot\lib\community.ps1"
Assert-PawnIoSetup $PawnIoSetup
$work = Join-Path $OutputDir ('work-' + [guid]::NewGuid().ToString('N'))
$stage = Join-Path $work 'package'
$null = New-Item -ItemType Directory -Path "$stage\docs" -Force
Write-Host "Build workspace $work"
function Get-CommunityHash([string]$File) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $File -ErrorAction Stop).Hash
}
function Publish-CommunityProject([string]$Project, [string]$Destination, [string[]]$Extra = @()) {
    $name = 'AOOSTAR.' + $Project
    $folder = if ($Project -eq 'PowerGate') { 'tools' } else { 'src' }
    $options = @('publish', "$root\$folder\$name\$name.csproj", '-c','Release','-r','win-x64',
        '-o',$Destination, '--self-contained','true','--nologo','-v:q','-m:1','-nr:false',
        '-p:UseSharedCompilation=false',"-p:PathMap=$root=/src",'-p:DebugType=None','-p:DebugSymbols=false','-p:AOOSTAR_SMU_CHANNEL=1')
    if ($Offline) {
        $cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$HOME\.nuget\packages" }
        $options += @('--source', $cache, '-p:NuGetAudit=false')
    }
    Write-Host "Publishing $Project"
    & dotnet @options @Extra
    if ($LASTEXITCODE) { throw "Failed to publish $Project" }
}
function Write-CommunitySignature([string]$File) {
    $content = [Security.Cryptography.Pkcs.ContentInfo]::new([IO.File]::ReadAllBytes($File))
    $cms = [Security.Cryptography.Pkcs.SignedCms]::new($content, $true)
    $signer = [Security.Cryptography.Pkcs.CmsSigner]::new($cert)
    $signer.IncludeOption = 'EndCertOnly'
    $signer.DigestAlgorithm = [Security.Cryptography.Oid]::new('2.16.840.1.101.3.4.2.1')
    $cms.ComputeSignature($signer, $true)
    [IO.File]::WriteAllBytes("$File.p7s", $cms.Encode())
}

$rustArgs = @('--manifest-path', "$root\src\AOOSTAR.RustUI\Cargo.toml", '--locked', '--target','x86_64-pc-windows-msvc')
if ($Offline) { $rustArgs += '--offline' }
$cargoJson = & cargo metadata --format-version 1 @($rustArgs -replace '^--target$','--filter-platform')
if ($LASTEXITCODE) { throw 'cargo metadata failed' }
$cargoInfo = $cargoJson | ConvertFrom-Json -AsHashtable -Depth 100
$desktopPackage = @($cargoInfo.packages | Where-Object { $_.id -eq $cargoInfo.resolve.root })
if ($desktopPackage.Count -ne 1 -or $desktopPackage[0].version -cne $versionLabel) {
    throw 'Rust and .NET release versions must match.'
}
$cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { "$HOME\.cargo" }
$previousFlags = $env:CARGO_ENCODED_RUSTFLAGS
try {
    $env:CARGO_ENCODED_RUSTFLAGS = @("--remap-path-prefix=$HOME=/home", "--remap-path-prefix=$root=/src",
        "--remap-path-prefix=$cargoHome=/cargo", "--remap-path-prefix=$($cargoInfo.target_directory)=/target") -join [char]31
    & cargo build --release @rustArgs
} finally { $env:CARGO_ENCODED_RUSTFLAGS = $previousFlags }
if ($LASTEXITCODE) { throw 'cargo build failed' }
$desktop = Join-Path $cargoInfo.target_directory 'x86_64-pc-windows-msvc\release\aoostar-desktop.exe'
$desktopHash = Get-CommunityHash $desktop
$projects = [ordered]@{agent='AgentService';guardian='Guardian';displaywatchdog='DisplayWatchdog';ui='UI'}
foreach ($component in $projects.Keys) {
    $dest = "$stage\app\$component"
    $extra = @('-p:PublishSingleFile=false')
    if ($component -eq 'ui') { $extra += @("-p:RustDesktopPath=$desktop","-p:RustDesktopSHA256=$desktopHash") }
    Publish-CommunityProject $projects[$component] $dest $extra
    if ($component -eq 'agent') { Publish-CommunityProject PowerGate $dest $extra }
    foreach ($name in @('vcruntime140.dll','vcruntime140_1.dll')) {
        $library = Join-Path $VcRuntimeDir $name
        $signature = Get-AuthenticodeSignature -LiteralPath $library
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
            throw "Unverified Microsoft runtime $library"
        }
        Copy-Item -LiteralPath $library -Destination $dest -Force
    }
}
# The installer handshake loads compiled XAML before it connects to the service.
$resourceLog = Join-Path $work 'check-resources.log'
$probe = Start-Process -FilePath "$stage\app\ui\AOOSTARController.UI.exe" -ArgumentList '--check-resources' -WindowStyle Hidden -RedirectStandardError $resourceLog -PassThru
try {
    if (!$probe.WaitForExit(30000)) {
        $probe.Kill()
        throw 'UI resource check timed out.'
    }
    $probe.WaitForExit()
    if ($probe.ExitCode -ne 0) { throw "UI resource check failed ($($probe.ExitCode)). See $resourceLog" }
    Write-Host 'UI resource check passed'
} finally { $probe.Dispose() }

$single = @('-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:EnableCompressionInSingleFile=true')
Publish-CommunityProject Launcher "$work\launcher" $single
Copy-Item -LiteralPath "$work\launcher\AOOSTARController.exe" -Destination $stage
Publish-CommunityProject Setup "$work\uninstaller" ($single + '-p:AssemblyName=AOOSTARController.Uninstall')
Copy-Item -LiteralPath "$work\uninstaller\AOOSTARController.Uninstall.exe" -Destination $stage
Copy-Item -LiteralPath $PawnIoSetup -Destination "$stage\PawnIO_setup.exe"
Assert-PawnIoSetup "$stage\PawnIO_setup.exe"
Set-Content -LiteralPath "$stage\PawnIO_setup.sha256" -Value (Get-CommunityHash "$stage\PawnIO_setup.exe") -Encoding ascii
Copy-Item -LiteralPath "$PSScriptRoot\uninstall_aoostar.ps1" -Destination "$stage\uninstall.ps1"
Copy-Item -LiteralPath "$PSScriptRoot\lib" -Destination $stage -Recurse
Copy-Item -LiteralPath "$root\LICENSE","$root\THIRD-PARTY-NOTICES.md","$root\licenses" -Destination $stage -Recurse
Copy-Item -LiteralPath "$root\docs\DEPENDENCIES.md" -Destination "$stage\docs"
Copy-Item -LiteralPath "$root\src\AOOSTAR.RustUI\fonts\LICENSE-MIT.txt" -Destination "$stage\licenses\AOOSTAR-Gauge-MIT.txt"
& "$PSScriptRoot\Collect-Licenses.ps1" -Stage $stage -CargoInfo $cargoInfo
$batch = @'
@echo off
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "%~dp0install.ps1" %*
exit /b %errorlevel%
'@
Set-Content -LiteralPath "$stage\install.cmd" -Value ($batch -replace '\r?\n',"`r`n") -Encoding ascii

# Ephemeral application key. Nothing is exported to a Windows certificate store.
$key = [Security.Cryptography.RSA]::Create(3072)
try {
    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
        'CN=AOOSTAR Community Package Integrity', $key, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $now = [DateTimeOffset]::UtcNow
    $cert = $request.CreateSelfSigned($now.AddDays(-1), $now.AddYears(5))
    $pin = $cert.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256)
    $scriptText = [IO.File]::ReadAllText("$PSScriptRoot\install_aoostar.ps1").Replace('__COMMUNITY_PIN__', $pin)
    [IO.File]::WriteAllText("$stage\install.ps1", $scriptText, [Text.UTF8Encoding]::new($true))
    $ui = "$stage\app\ui\AOOSTARController.UI.exe"
    $hash = Get-CommunityHash $ui
    $record = 'AOOSTAR-UI-v1' + [char]10 + $hash + [char]10 + (Get-CommunityHash ([IO.Path]::ChangeExtension($ui, '.dll')))
    [IO.File]::WriteAllText("$ui.sha256", $record, [Text.Encoding]::ASCII)
    Write-CommunitySignature "$ui.sha256"
    & "$PSScriptRoot\gen_capability.ps1" -OutDir $stage -ImageSha256 $hash -thumb $pin
    Write-CommunitySignature "$stage\capability.json"
    $components = foreach ($component in $projects.Keys) {
        $dir = "$stage\app\$component"
        $files = @(foreach ($file in Get-ChildItem -LiteralPath $dir -File -Recurse | Sort-Object FullName) {
            [ordered]@{path=[IO.Path]::GetRelativePath($dir,$file.FullName);sha256=(Get-CommunityHash $file.FullName)}
        })
        [ordered]@{name=$component;dir="app\$component";fileCount=$files.Count;files=$files}
    }
    $head = if ((Test-Path "$root\.git") -and (Get-Command git -ErrorAction SilentlyContinue)) {
        git -C $root rev-parse HEAD
    } else { 'source-archive' }
    $manifest = [ordered]@{
        mode='selfcontained';channel='community';head=$head;builtAt=$now.ToString('o')
        packageVersion=($versionLabel -replace '^[0-9.]+', $numericVersion)
        packageVersionNumeric=$numericVersion;versionUnknown=$false
        signerThumbprint=$pin;integrityExpiresUtc=$cert.NotAfter.ToUniversalTime().ToString('o')
        components=$components
    }
    $manifest | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath "$stage\manifest.json" -Encoding utf8NoBOM
    Write-CommunitySignature "$stage\manifest.json"
}
finally {
    if ($cert) { $cert.Dispose() }
    $key.Dispose()
}
Assert-CommunityPackage $stage $pin
$zip = "$work\payload.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Fastest, $false)
$payloadHash = Get-CommunityHash $zip
Publish-CommunityProject Setup "$work\setup" ($single + @("-p:AOOSTAR_PAYLOAD_ZIP=$zip", "-p:CommunityPayloadSha256=$payloadHash"))
$exe = "$OutputDir\AOOSTAR-Controller-Setup-$versionLabel-x64.exe"
Copy-Item -LiteralPath "$work\setup\AOOSTARController.Setup.exe" -Destination $exe
Write-Host "Unsigned community installer $exe"
Write-Host "SHA256 $(Get-CommunityHash $exe)"
