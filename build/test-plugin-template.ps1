#requires -Version 7
<#
.SYNOPSIS
    Checks that `dotnet new ignis-plugin` makes a plugin that `dotnet publish` turns into an installable ZIP.

.DESCRIPTION
    Packs the three SDK packages with build/pack-plugin-sdk.ps1 into a temp feed and installs the template package
    from it into a temp template hive (the user's own `dotnet new` template list is left alone). Each case then makes
    a project from the template in the temp folder, outside the repository, with a nuget.config whose only sources are
    the temp feed and nuget.org, runs the real Native AOT `dotnet publish -c Release` (a minute or so each) and checks
    what the template wrote and what the publish made.

    Every restore uses a fresh, empty NuGet package folder (NUGET_PACKAGES), so the Ignis.Plugins.Sdk just packed is
    the one used, never an older copy of the same version from the user's global package folder. The nuget.config maps
    the Ignis.Plugins.* packages to the temp feed alone (nuget.org gets everything else), so a version already published
    on nuget.org is never taken instead, and each case checks that the restored packages came from the temp feed.

    Prints one line per case and exits 1 if any case fails. The temp folder is removed afterwards.

.PARAMETER Case
    Run only these cases (by name, e.g. -Case "Shout,2fa"). All of them by default.

.EXAMPLE
    pwsh build/test-plugin-template.ps1
#>
param(
    [string[]]$Case
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
$PackScript = Join-Path $PSScriptRoot "pack-plugin-sdk.ps1"
$PropsPath = Join-Path $ProjectRoot "src\PluginPackaging\PluginPackages.props"

# The template writes these two versions in; the props file is the one place they are set.
$props = [xml](Get-Content -LiteralPath $PropsPath -Raw)
$SdkVersion = @($props.Project.PropertyGroup.IgnisPluginSdkVersion | Where-Object { $_ })[0]
$MinIgnisVersion = @($props.Project.PropertyGroup.IgnisPluginMinIgnisVersion | Where-Object { $_ })[0]

# Native AOT calls vswhere.exe by name to find the C++ build tools, and Visual Studio's installer
# folder (where it lives) is not on PATH by default.
$VsInstallerDir = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer"
if (Test-Path $VsInstallerDir) {
    $env:PATH = "$VsInstallerDir;$env:PATH"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem

$TempRoot = Join-Path ([System.IO.Path]::GetTempPath()) "ignis-plugin-template-$([guid]::NewGuid().ToString('N'))"
$Feed = Join-Path $TempRoot "feed"
$Hive = Join-Path $TempRoot "hive"
$Packages = Join-Path $TempRoot "packages"
$Projects = Join-Path $TempRoot "projects"

# Makes a project from the template in its own folder, with a nuget.config that sees only the temp feed and
# nuget.org, and takes the Ignis.Plugins.* packages from the temp feed only. Returns the folder.
function New-TemplateProject {
    param([Parameter(Mandatory)][string]$Name, [string[]]$Arguments = @())
    $dir = Join-Path $Projects $Name
    $output = & dotnet new ignis-plugin -n $Name -o $dir @Arguments --debug:custom-hive $Hive 2>&1 | Out-String
    $script:LastOutput = $output
    if ($LASTEXITCODE -ne 0) { throw "dotnet new failed (exit code $LASTEXITCODE): $($output.Trim())" }
    @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="ignis-temp-feed" value="$Feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="ignis-temp-feed">
      <package pattern="Ignis.Plugins.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath (Join-Path $dir "nuget.config")
    $dir
}

# Runs dotnet publish -c Release on the project and returns its exit code and full output.
function Invoke-Publish {
    param([Parameter(Mandatory)][string]$Dir)
    $csproj = Get-ChildItem -LiteralPath $Dir -Filter *.csproj -File | Select-Object -First 1
    $output = & dotnet publish $csproj.FullName -c Release -tl:off -v:n --nologo --disable-build-servers 2>&1 | Out-String
    $script:LastOutput = $output
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
}

function Get-ZipEntries {
    param([Parameter(Mandatory)][string]$Path)
    $zip = [System.IO.Compression.ZipFile]::OpenRead($Path)
    try { @($zip.Entries | ForEach-Object { $_.FullName } | Sort-Object) }
    finally { $zip.Dispose() }
}

# The SDK packages in the fresh package folder must have come from the temp feed (their .nupkg.metadata says from
# where), not from nuget.org. Returns the problems found.
function Test-PackagesFromFeed {
    $problems = @()
    $feed = [System.IO.Path]::GetFullPath($Feed).TrimEnd([IO.Path]::DirectorySeparatorChar)
    foreach ($package in "ignis.plugins.sdk", "ignis.plugins.protocol") {
        $metadata = Join-Path $Packages "$package\$SdkVersion\.nupkg.metadata"
        if (-not (Test-Path -LiteralPath $metadata)) { $problems += "$package $SdkVersion was not restored into the fresh package folder"; continue }
        $source = (Get-Content -LiteralPath $metadata -Raw | ConvertFrom-Json).source
        $sourcePath = if ($source) { [System.IO.Path]::GetFullPath($source).TrimEnd([IO.Path]::DirectorySeparatorChar) } else { "" }
        if ($sourcePath -ne $feed) { $problems += "$package $SdkVersion was restored from '$source', not from the temp feed" }
    }
    $problems
}

function Read-Manifest {
    param([Parameter(Mandatory)][string]$Dir)
    Get-Content -LiteralPath (Join-Path $Dir "plugin.json") -Raw | ConvertFrom-Json
}

# What every generated plugin must get right: plugin.json's id, keyword and run.command, a publish without
# warnings that ran the AOT compiler, and bin\Release\<id>-1.0.0.zip holding exactly the exe and plugin.json.
function Test-Plugin {
    param([string]$Dir, [string]$Name, [string]$Id, [string]$Keyword)
    $problems = @()
    $manifest = Read-Manifest $Dir
    if ($manifest.id -cne $Id) { $problems += "plugin.json id is '$($manifest.id)', expected '$Id'" }
    if ($manifest.keyword -cne $Keyword) { $problems += "plugin.json keyword is '$($manifest.keyword)', expected '$Keyword'" }
    if ($manifest.run.command -cne "$Name.exe") { $problems += "plugin.json run.command is '$($manifest.run.command)', expected '$Name.exe'" }

    # The project must not lean on anything in the repository: it is built from the package alone.
    $repoMentions = @(Get-ChildItem -LiteralPath $Dir -File -Recurse -Exclude nuget.config |
        Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
        Where-Object { (Get-Content -LiteralPath $_.FullName -Raw) -match [regex]::Escape($ProjectRoot) })
    if ($repoMentions.Count -gt 0) { $problems += "mentions the repository: $($repoMentions.Name -join ', ')" }

    $result = Invoke-Publish $Dir
    if ($result.ExitCode -ne 0) { return $problems + "publish failed (exit code $($result.ExitCode))" }
    if ($result.Output -notmatch 'ILCompiler') { $problems += "the log shows no ILCompiler line, so the plugin was not compiled with AOT" }
    $warnings = @($result.Output -split "`r?`n" | Where-Object { $_ -match ': warning ' })
    if ($warnings.Count -gt 0) { $problems += "the publish gave warnings: $(($warnings[0] -replace '^\s*\d+>', '').Trim())" }

    $zipName = "$Id-1.0.0.zip"
    $zipPath = Join-Path $Dir "bin\Release\$zipName"
    if (-not (Test-Path -LiteralPath $zipPath)) { return $problems + "no $zipName in bin\Release" }
    $entries = Get-ZipEntries $zipPath
    $want = @("$Name.exe", "plugin.json" | Sort-Object)
    if (($entries -join '|') -ne ($want -join '|')) {
        $problems += "ZIP holds [$($entries -join ', ')], expected [$($want -join ', ')]"
    }
    $problems + @(Test-PackagesFromFeed)
}

$Cases = [ordered]@{
    "Shout"          = {
        $dir = New-TemplateProject "Shout"
        $problems = @()

        $expectedFiles = @(".gitignore", ".github", "build", "plugin.json", "Program.cs", "README.md", "Shout.csproj", "ShoutQueryHandler.cs")
        foreach ($file in $expectedFiles) {
            if (-not (Test-Path -LiteralPath (Join-Path $dir $file))) { $problems += "no $file" }
        }
        $extra = @(Get-ChildItem -LiteralPath $dir -Force -Name | Where-Object { $_ -notin $expectedFiles -and $_ -ne "nuget.config" })
        if ($extra.Count -gt 0) { $problems += "unexpected files: $($extra -join ', ')" }
        if (-not (Test-Path -LiteralPath (Join-Path $dir ".github\workflows\release.yml"))) { $problems += "no .github\workflows\release.yml" }
        if ($problems.Count -gt 0) { return $problems }

        # The release workflow's write permissions belong to its one job, not to the whole workflow, and its checkout
        # keeps no token: the release is created with GH_TOKEN, never with git's stored credentials.
        $workflow = (Get-Content -LiteralPath (Join-Path $dir ".github\workflows\release.yml") -Raw) -replace "`r`n", "`n"
        if ($workflow -match '(?m)^permissions:') { $problems += "release.yml sets permissions for the whole workflow" }
        if ($workflow -notmatch "(?m)^    permissions:\n      contents: write\n      id-token: write\n      attestations: write\n    steps:") {
            $problems += "release.yml's job does not ask for exactly contents, id-token and attestations: write"
        }
        if ($workflow -notmatch "(?m)^      - uses: actions/checkout@v7\n        with:\n          persist-credentials: false\n") {
            $problems += "release.yml's checkout keeps its credentials"
        }
        if ($workflow -notmatch 'GH_TOKEN: \$\{\{ github\.token \}\}') { $problems += "release.yml's release step has no GH_TOKEN" }
        if ($problems.Count -gt 0) { return $problems }

        # The release workflow refuses a tag that isn't "v" plus plugin.json's version (1.0.0).
        foreach ($check in @{ "v1.0.0" = 0; "v1.0.1" = 1; "1.0.0" = 1 }.GetEnumerator()) {
            & pwsh -NoProfile -File (Join-Path $dir "build\check-tag.ps1") -Tag $check.Key | Out-Null
            if ($LASTEXITCODE -ne $check.Value) { $problems += "check-tag.ps1 -Tag $($check.Key) exited with $LASTEXITCODE, expected $($check.Value)" }
        }

        $manifest = Read-Manifest $dir
        $expected = [ordered]@{
            name            = "Shout"
            description     = "Answers searches that start with 'shout'."
            version         = "1.0.0"
            author          = ""
            protocolVersion = 1
            minIgnisVersion = $MinIgnisVersion
            logLevel        = "Info"
        }
        foreach ($key in $expected.Keys) {
            if ($manifest.$key -cne $expected[$key]) { $problems += "plugin.json $key is '$($manifest.$key)', expected '$($expected[$key])'" }
        }
        if ($null -eq $manifest.permissions -or @($manifest.permissions).Count -ne 0) { $problems += "plugin.json permissions is not []" }

        $csproj = [xml](Get-Content -LiteralPath (Join-Path $dir "Shout.csproj") -Raw)
        $properties = [ordered]@{
            TargetFramework       = "net10.0"
            OutputType            = "Exe"
            PublishAot            = "true"
            RuntimeIdentifier     = "win-x64"
            SelfContained         = "true"
            InvariantGlobalization = "true"
            Nullable              = "enable"
            ImplicitUsings        = "enable"
        }
        foreach ($property in $properties.Keys) {
            $value = @($csproj.Project.PropertyGroup.$property | Where-Object { $_ })[0]
            if ($value -cne $properties[$property]) { $problems += "csproj $property is '$value', expected '$($properties[$property])'" }
        }
        $sdk = @($csproj.Project.ItemGroup.PackageReference | Where-Object { $_.Include -eq "Ignis.Plugins.Sdk" })
        if ($sdk.Count -ne 1 -or $sdk[0].Version -ne $SdkVersion) { $problems += "csproj does not reference Ignis.Plugins.Sdk $SdkVersion" }
        $manifestItem = @($csproj.Project.ItemGroup.None | Where-Object { $_.Update -eq "plugin.json" })
        if ($manifestItem.Count -ne 1 -or $manifestItem[0].CopyToOutputDirectory -ne "PreserveNewest") { $problems += "csproj does not copy plugin.json to the output" }

        $problems += Test-Plugin $dir "Shout" "shout" "shout"
        $problems
    }
    "My.Cool_Plugin" = {
        $dir = New-TemplateProject "My.Cool_Plugin"
        Test-Plugin $dir "My.Cool_Plugin" "my.cool_plugin" "mycoolplugin"
    }
    "2fa"            = {
        $dir = New-TemplateProject "2fa"
        Test-Plugin $dir "2fa" "2fa" "2fa"
    }
    # Ignis ids are ASCII and start with a letter or digit, so the leading "-" left by the "æ" is dropped. A keyword
    # can be any text, so it keeps the "æ".
    "Æble Pie"       = {
        $dir = New-TemplateProject "Æble Pie"
        Test-Plugin $dir "Æble Pie" "ble-pie" "æblepie"
    }
    # A project named like an SDK type: its namespace has that name, which must not hide the type. A build is enough
    # to show it compiles (the AOT publish is the same as for the cases above).
    "SDK type names" = {
        $problems = @()
        foreach ($name in "PluginHost", "PluginResult") {
            $dir = New-TemplateProject $name
            $csproj = Join-Path $dir "$name.csproj"
            $output = & dotnet build $csproj -c Release -tl:off -v:n --nologo --disable-build-servers 2>&1 | Out-String
            $script:LastOutput = $output
            if ($LASTEXITCODE -ne 0) { $problems += "$name does not build (exit code $LASTEXITCODE)"; continue }
            $warnings = @($output -split "`r?`n" | Where-Object { $_ -match ': warning ' })
            if ($warnings.Count -gt 0) { $problems += "$name built with warnings: $(($warnings[0] -replace '^\s*\d+>', '').Trim())" }
        }
        $problems + @(Test-PackagesFromFeed)
    }
    "--id and --keyword" = {
        $dir = New-TemplateProject "Notes" -Arguments @("--id", "acme.notes", "--keyword", "n")
        $problems = @(Test-Plugin $dir "Notes" "acme.notes" "n")
        $manifest = Read-Manifest $dir
        if ($manifest.description -cne "Answers searches that start with 'n'.") { $problems += "plugin.json description is '$($manifest.description)'" }
        $problems
    }
}

if ($Case) {
    # pwsh -File hands a comma-separated list over as one string.
    $Case = @($Case | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $unknown = @($Case | Where-Object { -not $Cases.Contains($_) })
    if ($unknown.Count -gt 0) { throw "Unknown case(s): $($unknown -join ', '). Cases: $($Cases.Keys -join ', ')." }
}

$failed = 0
$savedNuGetPackages = $env:NUGET_PACKAGES
New-Item -ItemType Directory -Force $TempRoot, $Projects, $Packages | Out-Null
try {
    # Packing restores the repository's own projects, so it runs with the user's package folder as usual.
    & $PackScript -OutputDir $Feed
    if ($LASTEXITCODE -ne 0) { throw "pack-plugin-sdk.ps1 failed (exit code $LASTEXITCODE)." }
    $templatePackage = @(Get-ChildItem -LiteralPath $Feed -Filter "Ignis.Plugins.Templates.*.nupkg" -File)
    if ($templatePackage.Count -ne 1) { throw "Expected one Ignis.Plugins.Templates package in the feed, found $($templatePackage.Count)." }

    $output = & dotnet new install $templatePackage[0].FullName --debug:custom-hive $Hive 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "dotnet new install failed (exit code $LASTEXITCODE): $($output.Trim())" }

    $env:NUGET_PACKAGES = $Packages
    foreach ($name in $Cases.Keys) {
        if ($Case -and $Case -notcontains $name) { continue }
        $script:LastOutput = ""
        try { $problems = @(& $Cases[$name] | Where-Object { $_ }) }
        catch { $problems = @($_.Exception.Message) }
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
catch {
    $failed++
    Write-Host "FAIL  $($_.Exception.Message)" -ForegroundColor Red
}
finally {
    $env:NUGET_PACKAGES = $savedNuGetPackages
    # The compiler server and MSBuild nodes may still hold files in the package folder for a moment.
    Remove-Item -LiteralPath $TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $TempRoot) { Write-Host "Could not remove all of $TempRoot" -ForegroundColor Yellow }
}

if ($failed -gt 0) {
    Write-Host "$failed case(s) failed." -ForegroundColor Red
    exit 1
}
Write-Host "All cases passed." -ForegroundColor Green
exit 0
