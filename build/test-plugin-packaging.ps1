#requires -Version 7
<#
.SYNOPSIS
    Checks that `dotnet publish` turns a plugin project into an installable ZIP, and refuses a broken one.

.DESCRIPTION
    Each case is a fresh plugin project in the temp folder that imports src/Ignis.Plugins.Sdk/build/Ignis.Plugins.Sdk.targets
    and references the SDK project, as a plugin made from the template gets them through the package. The good cases
    run the real Native AOT publish (a minute or so each); the broken ones must fail with their IGNISPLUGIN error, leave
    no ZIP and (apart from "PublishAot false") fail before the AOT compiler runs; a project with a plugin.json that
    is not an exe must warn and write no ZIP. Prints one line per case and exits 1 if any case fails. The temp folder is
    removed afterwards.

.PARAMETER Case
    Run only these cases (by name, e.g. -Case "good,bad json"). All of them by default.

.EXAMPLE
    pwsh build/test-plugin-packaging.ps1
#>
param(
    [string[]]$Case
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
$TargetsPath = Join-Path $ProjectRoot "src\Ignis.Plugins.Sdk\build\Ignis.Plugins.Sdk.targets"
$SdkProject = Join-Path $ProjectRoot "src\Ignis.Plugins.Sdk\Ignis.Plugins.Sdk.csproj"

# Native AOT calls vswhere.exe by name to find the C++ build tools, and Visual Studio's installer
# folder (where it lives) is not on PATH by default.
$VsInstallerDir = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer"
if (Test-Path $VsInstallerDir) {
    $env:PATH = "$VsInstallerDir;$env:PATH"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem

$TempRoot = Join-Path ([System.IO.Path]::GetTempPath()) "ignis-plugin-packaging-$([guid]::NewGuid().ToString('N'))"

function New-Manifest {
    param([string]$Name, [hashtable]$Change = @{}, [string[]]$Remove = @())
    $manifest = [ordered]@{
        id              = "test.$($Name.ToLowerInvariant())"
        name            = $Name
        version         = "1.2.3"
        protocolVersion = 1
        run             = @{ command = "$Name.exe" }
        keyword         = "t"
    }
    foreach ($key in $Change.Keys) { $manifest[$key] = $Change[$key] }
    foreach ($key in $Remove) { $manifest.Remove($key) }
    $manifest | ConvertTo-Json -Depth 5
}

# A plugin project: the csproj, a Program.cs that runs a query handler through the SDK, and plugin.json.
function New-PluginProject {
    param(
        [Parameter(Mandatory)][string]$Folder,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Manifest,
        [bool]$PublishAot = $true,
        [string]$OutputType = "Exe",
        [string[]]$ExtraFiles = @()
    )
    $dir = Join-Path $TempRoot $Folder
    New-Item -ItemType Directory -Force $dir | Out-Null
    $aot = if ($PublishAot) { "true" } else { "false" }
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>$OutputType</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>$aot</PublishAot>
    <InvariantGlobalization>true</InvariantGlobalization>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$SdkProject" />
  </ItemGroup>
  <Import Project="$TargetsPath" />
</Project>
"@ | Set-Content -LiteralPath (Join-Path $dir "$Name.csproj")
    @'
using System.Runtime.CompilerServices;
using Ignis.Plugins.Sdk;

await PluginHost.RunAsync(new EchoPlugin());

sealed class EchoPlugin : IQueryHandler
{
    public async IAsyncEnumerable<PluginResult> QueryAsync(PluginQuery query, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        yield return new PluginResult("echo", query.Text);
    }
}
'@ | Set-Content -LiteralPath (Join-Path $dir "Program.cs")
    $Manifest | Set-Content -LiteralPath (Join-Path $dir "plugin.json")
    foreach ($file in $ExtraFiles) {
        # A tiny PNG is enough: nothing here looks inside the icon.
        [System.IO.File]::WriteAllBytes((Join-Path $dir $file), [byte[]](0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A))
    }
    $dir
}

# Runs dotnet publish -c Release on the project and returns its exit code and full output.
function Invoke-Publish {
    param([Parameter(Mandatory)][string]$Dir)
    $csproj = Get-ChildItem -LiteralPath $Dir -Filter *.csproj -File | Select-Object -First 1
    $output = & dotnet publish $csproj.FullName -c Release -tl:off -v:n --nologo 2>&1 | Out-String
    $script:LastOutput = $output
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
}

function Get-ZipEntries {
    param([Parameter(Mandatory)][string]$Path)
    $zip = [System.IO.Compression.ZipFile]::OpenRead($Path)
    try { @($zip.Entries | ForEach-Object { $_.FullName } | Sort-Object) }
    finally { $zip.Dispose() }
}

function Get-Zips {
    param([Parameter(Mandatory)][string]$Dir)
    @(Get-ChildItem -LiteralPath $Dir -Filter *.zip -File -Recurse -ErrorAction SilentlyContinue)
}

# A good publish: exit code 0, the AOT compiler ran, and bin\Release\<id>-<version>.zip is the only ZIP, holding
# exactly $Expected. Returns the problems found.
function Test-GoodPublish {
    param($Result, [string]$Dir, [string]$ZipName, [string[]]$Expected)
    $problems = @()
    if ($Result.ExitCode -ne 0) { return @("publish failed (exit code $($Result.ExitCode))") }
    if ($Result.Output -notmatch 'ILCompiler') { $problems += "the log shows no ILCompiler line, so the AOT check below proves nothing" }
    # The targets, and the inline tasks compiled from them (in MSBuildTemp), must build without warnings.
    $warnings = @($Result.Output -split "`r?`n" | Where-Object { $_ -match '(Ignis\.Plugins\.Sdk\.targets|MSBuildTemp\\[^\\]+\.tmp)\(.*: warning ' })
    if ($warnings.Count -gt 0) { $problems += "the targets gave warnings: $(($warnings[0] -replace '^\s*\d+>', '').Trim())" }
    $zipPath = Join-Path $Dir "bin\Release\$ZipName"
    if (-not (Test-Path -LiteralPath $zipPath)) { return $problems + "no $ZipName in bin\Release" }
    $zips = Get-Zips $Dir
    if ($zips.Count -ne 1) { $problems += "expected one ZIP, found $($zips.Count): $($zips.Name -join ', ')" }
    $entries = Get-ZipEntries $zipPath
    $want = @($Expected | Sort-Object)
    if (($entries -join '|') -ne ($want -join '|')) {
        $problems += "ZIP holds [$($entries -join ', ')], expected [$($want -join ', ')]"
    }
    $problems
}

# A refused publish: a non-zero exit code, the error code in the log, no ZIP, and (when $BeforeAot) no AOT compile.
function Test-RefusedPublish {
    param($Result, [string]$Dir, [string]$Code, [bool]$BeforeAot = $true)
    $problems = @()
    if ($Result.ExitCode -eq 0) { $problems += "publish succeeded" }
    if ($Result.Output -notmatch "error $Code") { $problems += "no error $Code in the log" }
    $zips = Get-Zips $Dir
    if ($zips.Count -gt 0) { $problems += "a ZIP was written: $($zips.Name -join ', ')" }
    if ($BeforeAot -and $Result.Output -match 'ILCompiler') { $problems += "the AOT compiler ran before the failure" }
    $problems
}

$Cases = [ordered]@{
    "good"              = {
        $dir = New-PluginProject -Folder "good" -Name "GoodPlugin" -Manifest (New-Manifest "GoodPlugin")
        Test-GoodPublish (Invoke-Publish $dir) $dir "test.goodplugin-1.2.3.zip" @("GoodPlugin.exe", "plugin.json")
    }
    "icon"              = {
        $dir = New-PluginProject -Folder "icon" -Name "IconPlugin" -Manifest (New-Manifest "IconPlugin" @{ icon = "icon.png" }) -ExtraFiles "icon.png"
        Test-GoodPublish (Invoke-Publish $dir) $dir "test.iconplugin-1.2.3.zip" @("IconPlugin.exe", "plugin.json", "icon.png")
    }
    "missing icon"      = {
        $dir = New-PluginProject -Folder "missing-icon" -Name "MissingIcon" -Manifest (New-Manifest "MissingIcon" @{ icon = "icon.png" })
        Test-RefusedPublish (Invoke-Publish $dir) $dir "IGNISPLUGIN005"
    }
    "bad json"          = {
        $dir = New-PluginProject -Folder "bad-json" -Name "BadJson" -Manifest '{ "id": "test.badjson", "version": '
        Test-RefusedPublish (Invoke-Publish $dir) $dir "IGNISPLUGIN001"
    }
    "no id"             = {
        $dir = New-PluginProject -Folder "no-id" -Name "NoId" -Manifest (New-Manifest "NoId" -Remove "id")
        Test-RefusedPublish (Invoke-Publish $dir) $dir "IGNISPLUGIN002"
    }
    "wrong run.command" = {
        $dir = New-PluginProject -Folder "wrong-command" -Name "WrongCommand" -Manifest (New-Manifest "WrongCommand" @{ run = @{ command = "Other.exe" } })
        Test-RefusedPublish (Invoke-Publish $dir) $dir "IGNISPLUGIN003"
    }
    "PublishAot false"  = {
        $dir = New-PluginProject -Folder "no-aot" -Name "NoAot" -Manifest (New-Manifest "NoAot") -PublishAot $false
        Test-RefusedPublish (Invoke-Publish $dir) $dir "IGNISPLUGIN004" -BeforeAot $false
    }
    "twice"             = {
        $dir = New-PluginProject -Folder "twice" -Name "TwicePlugin" -Manifest (New-Manifest "TwicePlugin")
        $expected = @("TwicePlugin.exe", "plugin.json")
        $problems = @(Test-GoodPublish (Invoke-Publish $dir) $dir "test.twiceplugin-1.2.3.zip" $expected)
        if ($problems.Count -gt 0) { return $problems | ForEach-Object { "first publish: $_" } }
        $zipPath = Join-Path $dir "bin\Release\test.twiceplugin-1.2.3.zip"
        $firstWrite = (Get-Item -LiteralPath $zipPath).LastWriteTimeUtc
        $second = Invoke-Publish $dir
        if ($second.ExitCode -ne 0) { return "second publish failed (exit code $($second.ExitCode))" }
        $zips = Get-Zips $dir
        if ($zips.Count -ne 1) { $problems += "expected one ZIP after the second publish, found $($zips.Count)" }
        $entries = Get-ZipEntries $zipPath
        if (($entries -join '|') -ne (($expected | Sort-Object) -join '|')) { $problems += "second ZIP holds [$($entries -join ', ')]" }
        if ((Get-Item -LiteralPath $zipPath).LastWriteTimeUtc -le $firstWrite) { $problems += "the second publish did not replace the ZIP" }
        $problems
    }
    "bad id"            = {
        $dir = New-PluginProject -Folder "bad-id" -Name "BadId" -Manifest (New-Manifest "BadId" @{ id = "../x" })
        Test-RefusedPublish (Invoke-Publish $dir) $dir "IGNISPLUGIN006"
    }
    "bad version"       = {
        $dir = New-PluginProject -Folder "bad-version" -Name "BadVersion" -Manifest (New-Manifest "BadVersion" @{ version = "1.0/0" })
        Test-RefusedPublish (Invoke-Publish $dir) $dir "IGNISPLUGIN007"
    }
    "not an exe"        = {
        # Not AOT, to keep the case quick: with OutputType WinExe nothing else of the targets runs.
        $dir = New-PluginProject -Folder "not-exe" -Name "NotExe" -Manifest (New-Manifest "NotExe") -OutputType "WinExe" -PublishAot $false
        $result = Invoke-Publish $dir
        $problems = @()
        if ($result.ExitCode -ne 0) { $problems += "publish failed (exit code $($result.ExitCode))" }
        $expected = 'warning IGNISPLUGIN100: plugin.json is here, but this project''s OutputType is "WinExe", so no plugin ZIP is made; an Ignis plugin is a console exe (OutputType Exe).'
        if (-not $result.Output.Contains($expected)) { $problems += "no warning IGNISPLUGIN100 with the expected text in the log" }
        $zips = Get-Zips $dir
        if ($zips.Count -gt 0) { $problems += "a ZIP was written: $($zips.Name -join ', ')" }
        $problems
    }
    "spaces"            = {
        $dir = New-PluginProject -Folder "a folder with spaces\Space Plugin" -Name "SpacePlugin" -Manifest (New-Manifest "SpacePlugin")
        Test-GoodPublish (Invoke-Publish $dir) $dir "test.spaceplugin-1.2.3.zip" @("SpacePlugin.exe", "plugin.json")
    }
}

if ($Case) {
    # pwsh -File hands a comma-separated list over as one string.
    $Case = @($Case | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $unknown = @($Case | Where-Object { -not $Cases.Contains($_) })
    if ($unknown.Count -gt 0) { throw "Unknown case(s): $($unknown -join ', '). Cases: $($Cases.Keys -join ', ')." }
}

$failed = 0
New-Item -ItemType Directory -Force $TempRoot | Out-Null
try {
    foreach ($name in $Cases.Keys) {
        if ($Case -and $Case -notcontains $name) { continue }
        $script:LastOutput = ""
        $problems = @(& $Cases[$name] | Where-Object { $_ })
        if ($problems.Count -eq 0) {
            Write-Host "PASS  $name" -ForegroundColor Green
        }
        else {
            $failed++
            Write-Host "FAIL  $name - $($problems -join '; ')" -ForegroundColor Red
            # The publish's errors (once each), to show why without the whole log.
            $script:LastOutput -split "`r?`n" | Where-Object { $_ -match ': error ' } | ForEach-Object { ($_ -replace '^\s*\d+>', '').Trim() } |
                Select-Object -Unique -First 5 | ForEach-Object { Write-Host "        $_" -ForegroundColor DarkGray }
        }
    }
}
finally {
    Remove-Item -LiteralPath $TempRoot -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failed -gt 0) {
    Write-Host "$failed case(s) failed." -ForegroundColor Red
    exit 1
}
Write-Host "All cases passed." -ForegroundColor Green
exit 0
