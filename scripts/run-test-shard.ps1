[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('engine-windows', 'engine-portable', 'app')]
    [string]$Shard,

    [string]$Platform = 'x64',

    [switch]$Build,

    [switch]$ListOnly,

    [string]$ResultsDirectory
)

$ErrorActionPreference = 'Stop'

$windowsTfm = 'net10.0-windows10.0.26100.0'
$portableTfm = 'net10.0'

$claimed = [ordered]@{
    'engine-windows'  = @(
        "UniGetUI.PackageEngine.Tests@$windowsTfm",
        'UniGetUI.Extensions.AgentSkills.Tests',
        'UniGetUI.Core.Tools.Tests'
    )
    'engine-portable' = @(
        "UniGetUI.PackageEngine.Tests@$portableTfm",
        'UniGetUI.Extensions.GitRepositories.Tests',
        'UniGetUI.Core.Classes.Tests',
        'UniGetUI.Core.Logging.Tests'
    )
}

$src = Join-Path (Split-Path $PSScriptRoot -Parent) 'src'
$solution = Join-Path $src 'UniGetUI.Windows.slnx'

$testProjects = @{}
foreach ($node in ([xml](Get-Content $solution -Raw)).SelectNodes('//Project')) {
    $path = $node.GetAttribute('Path')
    $name = [IO.Path]::GetFileNameWithoutExtension($path)
    if ($name -like '*.Tests') {
        $testProjects[$name] = Join-Path $src $path
    }
}

function Resolve-Run([string]$entry) {
    $name, $framework = $entry -split '@', 2
    if (-not $testProjects.ContainsKey($name)) {
        throw "Shard '$Shard' names $name, which is not a test project of $solution."
    }
    [pscustomobject]@{ Name = $name; Project = $testProjects[$name]; Framework = $framework }
}

if ($Shard -eq 'app') {
    $taken = $claimed.Values | ForEach-Object { $_ } | ForEach-Object { ($_ -split '@', 2)[0] } | Sort-Object -Unique
    $runs = $testProjects.Keys | Where-Object { $_ -notin $taken } | Sort-Object | ForEach-Object { Resolve-Run $_ }
}
else {
    $runs = $claimed[$Shard] | ForEach-Object { Resolve-Run $_ }
}

$runs | ForEach-Object { "{0} [{1}]" -f $_.Name, ($_.Framework ?? 'all frameworks') } | Write-Host
if ($ListOnly) { return }

function Invoke-Dotnet([string[]]$arguments) {
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($arguments[0]) failed with exit code $LASTEXITCODE." }
}

if ($Build) {
    if ($Shard -eq 'app') {
        Invoke-Dotnet @('build', $solution, '--no-restore', '--verbosity', 'minimal', "/p:Platform=$Platform", '/m:2')
    }
    else {
        foreach ($run in $runs) {
            $arguments = @('build', $run.Project, '--no-restore', '--verbosity', 'minimal', "/p:Platform=$Platform", '/m:2')
            if ($run.Framework) { $arguments += @('--framework', $run.Framework) }
            Invoke-Dotnet $arguments
        }
    }
}

$failed = @()
foreach ($run in $runs) {
    $arguments = @('test', $run.Project, '--no-build', '--no-restore', '--verbosity', 'q', '--nologo', "/p:Platform=$Platform", '/m:1', '--logger', 'console;verbosity=minimal')
    if ($run.Framework) { $arguments += @('--framework', $run.Framework) }
    if ($ResultsDirectory) { $arguments += @('--logger', 'trx', '--results-directory', $ResultsDirectory) }
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { $failed += $run.Name }
}

if ($failed) {
    throw "Failing test projects in shard '$Shard': $($failed -join ', ')"
}
