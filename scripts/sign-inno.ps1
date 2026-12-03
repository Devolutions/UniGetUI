[CmdletBinding()]
param([Parameter(Mandatory)][string] $Path)

$ErrorActionPreference = 'Stop'
# ISCC logs its SignTool command line. Only the target path belongs there.
& "$PSScriptRoot\sign.ps1" `
    -InstallerPath (Resolve-Path -LiteralPath $Path).Path `
    -AzureTenantId $env:AZURE_TENANT_ID `
    -KeyVaultUrl $env:CODE_SIGNING_KEYVAULT_URL `
    -ClientId $env:CODE_SIGNING_CLIENT_ID `
    -ClientSecret $env:CODE_SIGNING_CLIENT_SECRET `
    -CertificateName $env:CODE_SIGNING_CERTIFICATE_NAME `
    -TimestampServer $env:CODE_SIGNING_TIMESTAMP_SERVER
