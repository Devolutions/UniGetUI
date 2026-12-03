#!/usr/bin/env pwsh
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $InstallerPath,

    [int] $TimeoutSeconds = 60
)

$ErrorActionPreference = 'Stop'

function Assert-ValidSignature {
    param([string] $Path, [string] $What)

    $Signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($Signature.Status -ne 'Valid') {
        throw "$What is not validly signed (status: $($Signature.Status)): $Path"
    }
    Write-Host "$What is signed by $($Signature.SignerCertificate.Subject)"
    return $Signature.SignerCertificate.Thumbprint
}

function Stop-ProcessTree {
    param([int] $ProcessId)

    Get-CimInstance Win32_Process -Filter "ParentProcessId=$ProcessId" -ErrorAction SilentlyContinue |
        ForEach-Object { Stop-ProcessTree -ProcessId $_.ProcessId }
    Stop-Process -Id $ProcessId -Force -ErrorAction SilentlyContinue
}

$InstallerPath = (Resolve-Path -LiteralPath $InstallerPath).Path
$InstallerThumbprint = Assert-ValidSignature -Path $InstallerPath -What 'Installer'

$TempRoot = Join-Path ([System.IO.Path]::GetTempPath()) "installer-signature-check-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $TempRoot | Out-Null
$SavedTemp = $env:TEMP
$SavedTmp = $env:TMP
$Process = $null

try {
    $env:TEMP = $TempRoot
    $env:TMP = $TempRoot
    $Process = Start-Process -FilePath $InstallerPath -PassThru
    $env:TEMP = $SavedTemp
    $env:TMP = $SavedTmp

    $SetupEngine = $null
    $Deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while (-not $SetupEngine -and [DateTime]::UtcNow -lt $Deadline) {
        Start-Sleep -Milliseconds 500
        $SetupEngine = Get-ChildItem -LiteralPath $TempRoot -Directory -Filter 'is-*.tmp' -ErrorAction SilentlyContinue |
            ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -File -Filter '*.tmp' } |
            Where-Object { $_.Length -gt 0 } |
            Select-Object -First 1
        if (-not $SetupEngine -and $Process.HasExited) {
            throw "Installer exited with code $($Process.ExitCode) before extracting its setup program."
        }
    }
    if (-not $SetupEngine) {
        throw "Installer did not extract its setup program within $TimeoutSeconds seconds."
    }

    $Snapshot = Join-Path $TempRoot 'setup-engine.bin'
    $Copied = $false
    for ($i = 0; $i -lt 20 -and -not $Copied; $i++) {
        try {
            Copy-Item -LiteralPath $SetupEngine.FullName -Destination $Snapshot -Force
            $Copied = $true
        }
        catch {
            Start-Sleep -Milliseconds 500
        }
    }
    if (-not $Copied) {
        throw "Could not read the extracted setup program: $($SetupEngine.FullName)"
    }

    $EngineThumbprint = Assert-ValidSignature -Path $Snapshot -What "Extracted setup program ($($SetupEngine.Name))"
    if ($EngineThumbprint -ne $InstallerThumbprint) {
        throw "Extracted setup program is signed with a different certificate ($EngineThumbprint) than the installer ($InstallerThumbprint)."
    }
}
finally {
    $env:TEMP = $SavedTemp
    $env:TMP = $SavedTmp
    if ($Process) {
        Stop-ProcessTree -ProcessId $Process.Id
    }
    Start-Sleep -Seconds 1
    Remove-Item -LiteralPath $TempRoot -Recurse -Force -ErrorAction SilentlyContinue
}
