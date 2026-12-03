[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $InstallerPath,
    [Parameter(Mandatory)][string] $SignedHostPath
)

$ErrorActionPreference = 'Stop'
function Get-EmbeddedSigner([string] $Path) {
    $sig = Get-AuthenticodeSignature -LiteralPath $Path
    if ($sig.Status -ne 'Valid' -or $sig.SignatureType -ne 'Authenticode') {
        throw "Expected a valid embedded Authenticode signature on '$Path'; got $($sig.Status) ($($sig.SignatureType))."
    }
    return $sig.SignerCertificate.Thumbprint
}

# The staged app has already been signed with the release's Key Vault certificate.
$expected = Get-EmbeddedSigner $SignedHostPath
if ((Get-EmbeddedSigner $InstallerPath) -ne $expected) {
    throw "Installer '$InstallerPath' was not signed by the staged app's release signer ($expected)."
}

$temp = [IO.Directory]::CreateTempSubdirectory('unigetui-inno-')
try {
    $engine = Join-Path $temp.FullName 'setup-engine.exe'
    & "$PSScriptRoot\Extract-InnoSetupEngine.ps1" -InstallerPath $InstallerPath -DestinationPath $engine
    if ((Get-EmbeddedSigner $engine) -ne $expected) {
        throw "Embedded setup engine in '$InstallerPath' was not signed by the release signer ($expected)."
    }
    Write-Host "Verified installer and embedded setup engine: $InstallerPath (signer $expected)"
} finally {
    $temp.Delete($true)
}
