#requires -Version 7
<#
.SYNOPSIS
    Checks that a release tag is "v" plus the version in plugin.json.

.DESCRIPTION
    The release workflow runs this before it builds, so a tag that doesn't match the plugin's version never
    becomes a release. Exits 0 when they match and 1 when they don't.

.PARAMETER Tag
    The tag to check, e.g. v1.0.0.

.EXAMPLE
    pwsh build/check-tag.ps1 -Tag v1.0.0
#>
param(
    [Parameter(Mandatory)][string]$Tag
)

$ErrorActionPreference = "Stop"
$manifestPath = Join-Path (Split-Path -Parent $PSScriptRoot) "plugin.json"
$version = (Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json).version

if ($Tag -cne "v$version") {
    Write-Host "Tag $Tag doesn't match plugin.json's version ${version}: tag v${version}."
    exit 1
}
Write-Host "Tag $Tag matches plugin.json's version $version."
exit 0
