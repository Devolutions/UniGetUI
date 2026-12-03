#!/usr/bin/env pwsh
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Path
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
    throw "File to sign not found: $Path"
}

$Required = @(
    'AZURE_TENANT_ID',
    'CODE_SIGNING_KEYVAULT_URL',
    'CODE_SIGNING_CLIENT_ID',
    'CODE_SIGNING_CLIENT_SECRET',
    'CODE_SIGNING_CERTIFICATE_NAME'
)
$Missing = $Required | Where-Object { -not [Environment]::GetEnvironmentVariable($_) }
if ($Missing) {
    throw "Missing code-signing environment variables: $($Missing -join ', ')"
}

$SignArgs = @{
    InstallerPath   = $Path
    AzureTenantId   = $env:AZURE_TENANT_ID
    KeyVaultUrl     = $env:CODE_SIGNING_KEYVAULT_URL
    ClientId        = $env:CODE_SIGNING_CLIENT_ID
    ClientSecret    = $env:CODE_SIGNING_CLIENT_SECRET
    CertificateName = $env:CODE_SIGNING_CERTIFICATE_NAME
}
if ($env:CODE_SIGNING_TIMESTAMP_SERVER) {
    $SignArgs.TimestampServer = $env:CODE_SIGNING_TIMESTAMP_SERVER
}

& (Join-Path $PSScriptRoot 'sign.ps1') @SignArgs
