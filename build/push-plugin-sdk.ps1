#requires -Version 7
<#
.SYNOPSIS
    Pushes the three plugin SDK packages in a folder to a NuGet source.

.DESCRIPTION
    Finds the .nupkg files in -PackageDir itself and pushes them one at a time, so it does not depend on
    `dotnet nuget push` expanding a wildcard: on Windows it does not expand one written with forward slashes
    (`artifacts/packages/*.nupkg` failed the first 1.0.0 push with "File does not exist" and pushed nothing).
    Exits 1 unless the folder holds exactly the three packages (Ignis.Plugins.Protocol, Ignis.Plugins.Sdk,
    Ignis.Plugins.Templates), and stops at the first push that fails. A version already on the source is skipped.

    The release workflow runs it twice: against a local folder in the release job (every run, so a dry run tests
    the push too) and against nuget.org in the push job.

.PARAMETER PackageDir
    The folder that holds the packages.

.PARAMETER Source
    The NuGet source: https://api.nuget.org/v3/index.json, or a local folder.

.PARAMETER ApiKey
    The API key for the source; not needed for a local folder.

.EXAMPLE
    pwsh build/push-plugin-sdk.ps1 -PackageDir artifacts/packages -Source artifacts/feed
#>
param(
    [Parameter(Mandatory)][string]$PackageDir,
    [Parameter(Mandatory)][string]$Source,
    [string]$ApiKey = ""
)

$ErrorActionPreference = 'Stop'

$expected = 'Ignis.Plugins.Protocol', 'Ignis.Plugins.Sdk', 'Ignis.Plugins.Templates'
$packages = @(Get-ChildItem -Path $PackageDir -Filter *.nupkg -File | Sort-Object Name)
$ids = @($packages | ForEach-Object { $_.Name -replace '\.\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?\.nupkg$', '' })

if ($packages.Count -ne $expected.Count -or (Compare-Object $expected $ids)) {
    $found = if ($packages.Count) { $packages.Name -join ', ' } else { 'none' }
    Write-Error "Expected the packages $($expected -join ', ') in $PackageDir, found: $found"
    exit 1
}

# dotnet nuget push takes a local folder only by a path to one that exists.
if ($Source -notmatch '^https?://') {
    $Source = (New-Item -ItemType Directory -Path $Source -Force).FullName
}

foreach ($package in $packages) {
    $arguments = @('nuget', 'push', $package.FullName, '--source', $Source, '--skip-duplicate')
    if ($ApiKey) { $arguments += @('--api-key', $ApiKey) }

    dotnet @arguments
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Pushing $($package.Name) to $Source failed (exit code $LASTEXITCODE)"
        exit 1
    }
}

Write-Host "Pushed $($packages.Count) packages to $Source."
