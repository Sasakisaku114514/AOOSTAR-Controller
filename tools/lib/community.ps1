# Windows PowerShell 5.1 compatible. All operations below are read-only.
function Assert-CommunityPackage([string]$Root, [string]$Pin) {
    if ($Pin -notmatch '^[0-9A-F]{64}$') { throw 'Missing community integrity pin.' }
    Add-Type -AssemblyName System.Security
    $ui = Join-Path $Root 'app\ui\AOOSTARController.UI.exe'
    foreach ($part in @('manifest.json', 'capability.json', 'app\ui\AOOSTARController.UI.exe.sha256')) {
        $file = Join-Path $Root $part
        $data = [System.Security.Cryptography.Pkcs.ContentInfo]::new([IO.File]::ReadAllBytes($file))
        $cms = [System.Security.Cryptography.Pkcs.SignedCms]::new($data, $true)
        $cms.Decode([IO.File]::ReadAllBytes($file + '.p7s'))
        $cms.CheckSignature($true)
        if ($cms.SignerInfos.Count -ne 1 -or $cms.SignerInfos[0].DigestAlgorithm.Value -ne '2.16.840.1.101.3.4.2.1') {
            throw "Invalid signature format for $part"
        }
        $cert = $cms.SignerInfos[0].Certificate
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($sha.ComputeHash($cert.RawData)).Replace('-', '') }
        finally { $sha.Dispose() }
        if ($actual -ne $Pin -or $cert.NotAfter -lt (Get-Date) -or $cert.NotBefore -gt (Get-Date)) {
            throw "Invalid or expired internal signer for $part"
        }
    }
    $caps = [IO.File]::ReadAllText((Join-Path $Root 'capability.json')) | ConvertFrom-Json
    $manifest = [IO.File]::ReadAllText((Join-Path $Root 'manifest.json')) | ConvertFrom-Json
    $exeHash = (Get-FileHash -LiteralPath $ui -Algorithm SHA256).Hash
    $dllHash = (Get-FileHash -LiteralPath ([IO.Path]::ChangeExtension($ui, '.dll')) -Algorithm SHA256).Hash
    $expected = 'AOOSTAR-UI-v1' + [char]10 + $exeHash + [char]10 + $dllHash
    if ($manifest.channel -ne 'community' -or $manifest.mode -ne 'selfcontained' -or
        $manifest.signerThumbprint -ne $Pin -or ($caps.trust.certThumbprints -join ',') -ne $Pin -or
        ($caps.trust.imageSha256 -join ',') -ne $exeHash -or [IO.File]::ReadAllText("$ui.sha256") -cne $expected) {
        throw 'Community package and application integrity records do not match.'
    }
    if (($manifest.components.name -join ',') -ne 'agent,guardian,displaywatchdog,ui') { throw 'Incomplete component set.' }
    foreach ($component in $manifest.components) {
        $dir = Join-Path $Root $component.dir
        if ($component.fileCount -ne @($component.files).Count -or $component.fileCount -lt 1) { throw 'Incomplete manifest.' }
        foreach ($item in $component.files) {
            $file = Join-Path $dir $item.path
            if ((Get-FileHash -LiteralPath $file -Algorithm SHA256 -ErrorAction Stop).Hash -ne $item.sha256) {
                throw "Invalid component file $file"
            }
        }
    }
}

function Assert-PawnIoSetup([string]$Path) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne '1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032') {
        throw 'Unexpected PawnIO setup SHA-256.'
    }
    if ((Get-AuthenticodeSignature -LiteralPath $Path).Status -ne 'Valid') {
        throw 'Windows could not verify the PawnIO installer signature.'
    }
}
