#requires -Version 7
<#
.SYNOPSIS
    Checks that the plugin SDK may be released: the tag, the template's Ignis version and the public API baseline.

.DESCRIPTION
    Reads IgnisPluginSdkVersion and IgnisPluginMinIgnisVersion from src/PluginPackaging/PluginPackages.props and exits 1
    with a plain message when:
      - a tag is given and it is not sdk-v<IgnisPluginSdkVersion>;
      - -LatestIgnisTag is given and IgnisPluginMinIgnisVersion is later than it, because the template would ask for
        an Ignis that does not exist yet (without -LatestIgnisTag this is not checked, with a note);
      - the version has no prerelease suffix and PublicAPI.Unshipped.txt of Ignis.Plugins.Protocol or
        Ignis.Plugins.Sdk still holds entries (they belong in PublicAPI.Shipped.txt once a version is released).
    Exits 0 when all checks pass. Nothing is pushed or changed.

.PARAMETER Tag
    The tag being released (for example sdk-v1.0.0), or empty on a manual (dry) run, where the tag check is skipped.

.PARAMETER LatestIgnisTag
    The latest Ignis release (for example v2.1.1). Ignis is not in this repository, so the script cannot look it up:
    when it is empty the Ignis version is not checked (a note says so) and the script does not fail on that.

.EXAMPLE
    pwsh build/check-sdk-release.ps1 -Tag sdk-v1.0.0 -LatestIgnisTag v2.1.1
#>
param(
    [string]$Tag = "",
    [string]$LatestIgnisTag = ""
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
$PropsPath = Join-Path $ProjectRoot "src/PluginPackaging/PluginPackages.props"
$ApiProjects = @("src/Ignis.Plugins.Protocol", "src/Ignis.Plugins.Sdk")

# "2.10.0" or "v2.10.0" -> [version] 2.10.0; a prerelease suffix ("-beta.1") or build metadata is ignored.
# Returns $null for anything that is not major.minor.patch.
function ConvertTo-ReleaseVersion([string]$Text) {
    $m = [regex]::Match($Text, '^v?(\d+)\.(\d+)\.(\d+)(?:[-+].*)?$')
    if (-not $m.Success) { return $null }
    [version]::new([int]$m.Groups[1].Value, [int]$m.Groups[2].Value, [int]$m.Groups[3].Value)
}

# True when the file holds an API entry: anything but blank lines, comments and the "#nullable enable" marker.
function Test-HasPublicApiEntries([string]$Path) {
    if (-not (Test-Path $Path)) { return $false }
    $entries = Get-Content $Path | Where-Object {
        $line = $_.Trim()
        $line -and -not $line.StartsWith("#") -and -not $line.StartsWith("//")
    }
    [bool]$entries
}

# Only run the checks when the script is run, so the functions above can be loaded on their own in a test.
if ($MyInvocation.InvocationName -eq ".") { return }

$props = [xml](Get-Content $PropsPath -Raw)
$sdkVersion = $props.SelectSingleNode("//IgnisPluginSdkVersion").InnerText.Trim()
$minIgnisVersion = $props.SelectSingleNode("//IgnisPluginMinIgnisVersion").InnerText.Trim()

$problems = @()

# 1. The tag is the version file's version.
if ($Tag) {
    $expectedTag = "sdk-v$sdkVersion"
    if ($Tag -ne $expectedTag) {
        $problems += "The tag $($Tag -replace '^refs/tags/', '') doesn't match the SDK version $sdkVersion in PluginPackages.props."
    }
}

# 2. The template doesn't ask for an Ignis that isn't released.
$latestIgnis = if ($LatestIgnisTag) { ConvertTo-ReleaseVersion $LatestIgnisTag }
$minIgnis = ConvertTo-ReleaseVersion $minIgnisVersion
if (-not $minIgnis) {
    $problems += "IgnisPluginMinIgnisVersion '$minIgnisVersion' in PluginPackages.props is not a version like 2.1.0."
}
elseif (-not $LatestIgnisTag) {
    Write-Host "Ignis version not checked: pass -LatestIgnisTag v<latest Ignis release>"
}
elseif (-not $latestIgnis) {
    $problems += "-LatestIgnisTag '$LatestIgnisTag' is not a version like v2.1.1."
}
elseif ($minIgnis -gt $latestIgnis) {
    $problems += "The template asks for Ignis $minIgnisVersion, but the latest Ignis release is $latestIgnis. Release Ignis first."
}

# 3. A release version has its API in PublicAPI.Shipped.txt.
if ($sdkVersion -notmatch '-') {
    foreach ($project in $ApiProjects) {
        if (Test-HasPublicApiEntries (Join-Path $ProjectRoot "$project/PublicAPI.Unshipped.txt")) {
            $problems += "Move the public API to PublicAPI.Shipped.txt before releasing $sdkVersion. ($project/PublicAPI.Unshipped.txt is not empty.)"
        }
    }
}

if ($problems) {
    $problems | ForEach-Object { Write-Host $_ }
    exit 1
}

$latestText = if ($latestIgnis) { "latest release $latestIgnis" } else { "latest release not given" }
Write-Host "SDK release check passed: version $sdkVersion, template asks for Ignis $minIgnisVersion ($latestText)."
exit 0
