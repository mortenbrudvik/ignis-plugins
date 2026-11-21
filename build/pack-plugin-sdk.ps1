#requires -Version 7
<#
.SYNOPSIS
    Packs the Ignis plugin SDK NuGet packages and checks what went into them.

.DESCRIPTION
    Packs each package listed in $Packages in Release to OutputDir, then opens every .nupkg and checks its nuspec
    and contents: id, the one shared SDK version (IgnisPluginSdkVersion in src/PluginPackaging/PluginPackages.props),
    authors, copyright, tags, project URL, license expression MIT, readme, icon, LICENSE.txt, a repository element
    (git, the public repository's URL, a 40-character commit), the package type (Template for the templates package,
    none for the others), the files a package must carry (the SDK's build/Ignis.Plugins.Sdk.targets, the template's
    content), that the template has its versions written in, and for the SDK a dependency on Ignis.Plugins.Protocol of
    at least the same version. In the two libraries' DLLs, the embedded PDB (its source files, its own path,
    SourceLink's map, the embedded sources) may hold no drive letter or the repository's folder, SourceLink must map
    /_/ to the public repository at the nuspec's commit, every /_/ source file's checksum must be the SHA-256 of git's
    blob at that commit (what GitHub serves, so line endings must match), and the files git does not track must be
    embedded: the packages must not show where they were built, and a debugger can step into their source. Exits 1
    with the list of problems, or 0 with the package paths.
    Nothing is pushed anywhere.

.PARAMETER OutputDir
    Where the .nupkg files go. Keep it outside the repository (or in the git-ignored artifacts folder).

.EXAMPLE
    pwsh build/pack-plugin-sdk.ps1 -OutputDir $env:TEMP\ignis-packs
#>
param(
    [Parameter(Mandatory)][string]$OutputDir
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
$PropsPath = Join-Path $ProjectRoot "src/PluginPackaging/PluginPackages.props"

# One entry per package. PackageType is the nuspec's package type; without one the package is an ordinary
# (Dependency) package.
$Packages = @(
    @{
        Id           = "Ignis.Plugins.Protocol"
        Project      = "src/Ignis.Plugins.Protocol/Ignis.Plugins.Protocol.csproj"
        Dependencies = @()
        Files        = @("lib/net8.0/Ignis.Plugins.Protocol.dll")
        # Their embedded PDBs must hold no local paths.
        Dlls         = @("lib/net8.0/Ignis.Plugins.Protocol.dll")
    }
    @{
        Id           = "Ignis.Plugins.Sdk"
        Project      = "src/Ignis.Plugins.Sdk/Ignis.Plugins.Sdk.csproj"
        Dependencies = @("Ignis.Plugins.Protocol")
        Dlls         = @("lib/net8.0/Ignis.Plugins.Sdk.dll")
        # NuGet imports these targets into the plugin's project; they make dotnet publish write the plugin ZIP.
        Files        = @("lib/net8.0/Ignis.Plugins.Sdk.dll", "build/Ignis.Plugins.Sdk.targets")
    }
    @{
        Id           = "Ignis.Plugins.Templates"
        Project      = "src/Ignis.Plugins.Templates/Ignis.Plugins.Templates.csproj"
        PackageType  = "Template"
        Dependencies = @()
        Files        = @(
            "content/ignis-plugin/.template.config/template.json"
            "content/ignis-plugin/.template.config/dotnetcli.host.json"
            "content/ignis-plugin/IgnisPlugin.csproj"
            "content/ignis-plugin/plugin.json"
            "content/ignis-plugin/Program.cs"
            "content/ignis-plugin/IgnisPluginQueryHandler.cs"
            "content/ignis-plugin/README.md"
            "content/ignis-plugin/.gitignore"
        )
        # The versions are written into the template when it is packed, so none of these may be left in it.
        NoTokens     = @("IGNIS_SDK_VERSION", "IGNIS_MIN_VERSION")
    }
)

$ExpectedAuthors = "Morten Brudvik"
$ExpectedLicense = "MIT"
$ExpectedCopyright = "Copyright (c) 2026 Morten Brudvik"
$ExpectedTags = "ignis plugin launcher sdk"
$ExpectedProjectUrl = "https://brudvik.com/ignis/plugins"
$ExpectedRepositoryUrl = "https://github.com/mortenbrudvik/ignis-plugins"

$problems = [System.Collections.Generic.List[string]]::new()

# The shared version comes from the props file: that is the one place it is set.
$expectedVersion = $null
if (Test-Path -LiteralPath $PropsPath) {
    $props = [xml](Get-Content -LiteralPath $PropsPath -Raw)
    $expectedVersion = @($props.Project.PropertyGroup.IgnisPluginSdkVersion | Where-Object { $_ })[0]
    if (-not $expectedVersion) { $problems.Add("PluginPackages.props sets no IgnisPluginSdkVersion.") }
}
else {
    $problems.Add("src/PluginPackaging/PluginPackages.props does not exist.")
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$OutputDir = (Resolve-Path -LiteralPath $OutputDir).Path

# Old packs must not leak into the checks.
foreach ($package in $Packages) {
    Get-ChildItem -LiteralPath $OutputDir -Filter "$($package.Id).*.nupkg" -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match "^$([regex]::Escape($package.Id))\.\d" } | Remove-Item -Force
}

foreach ($package in $Packages) {
    $project = Join-Path $ProjectRoot $package.Project
    & dotnet pack $project -c Release -o $OutputDir --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { $problems.Add("$($package.Id): dotnet pack failed (exit code $LASTEXITCODE).") }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.Reflection.Metadata

# A file's bytes as git stores them at a commit (the blob, so LF line endings whatever core.autocrlf does to the
# working tree), or $null when the commit has no such file. These are the bytes raw.githubusercontent.com serves.
function Get-GitBlobBytes {
    param([Parameter(Mandatory)][string]$Commit, [Parameter(Mandatory)][string]$Path)
    $info = [System.Diagnostics.ProcessStartInfo]::new("git")
    foreach ($argument in @("-C", $ProjectRoot, "cat-file", "blob", "${Commit}:$Path")) { $info.ArgumentList.Add($argument) }
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.UseShellExecute = $false
    $process = [System.Diagnostics.Process]::Start($info)
    try {
        $errorTask = $process.StandardError.ReadToEndAsync()
        $bytes = [System.IO.MemoryStream]::new()
        $process.StandardOutput.BaseStream.CopyTo($bytes)
        $process.WaitForExit()
        $null = $errorTask.Result
        if ($process.ExitCode -ne 0) { return $null }
        , $bytes.ToArray()
    }
    finally { $process.Dispose() }
}

# What a DLL's embedded portable PDB holds: the PDB's own path (CodeView), every source document (with its checksum
# and whether its source is embedded), SourceLink's map (document path to URL) and the sources embedded for files git
# does not track.
function Get-PdbPaths {
    param([Parameter(Mandatory)][System.IO.Compression.ZipArchiveEntry]$Entry)
    $memory = [System.IO.MemoryStream]::new()
    $stream = $Entry.Open()
    try { $stream.CopyTo($memory) } finally { $stream.Dispose() }
    $memory.Position = 0
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($memory)
    try {
        $codeView = @()
        $documents = @()
        $embedded = $false
        $sourceLink = $null
        $embeddedSources = @()
        $checksums = @()
        $sourceLinkGuid = [guid]'CC110556-A091-4D38-9FEC-25AB9A351A6A'
        $embeddedSourceGuid = [guid]'0E8A571B-6926-466E-B4AD-8AB04611F5FE'
        foreach ($debug in $pe.ReadDebugDirectory()) {
            if ($debug.Type -eq 'CodeView') { $codeView += $pe.ReadCodeViewDebugDirectoryData($debug).Path }
            if ($debug.Type -eq 'EmbeddedPortablePdb') {
                $embedded = $true
                $provider = $pe.ReadEmbeddedPortablePdbDebugDirectoryData($debug)
                try {
                    $pdb = $provider.GetMetadataReader()
                    foreach ($handle in $pdb.Documents) { $documents += $pdb.GetString($pdb.GetDocument($handle).Name) }
                    foreach ($handle in $pdb.GetCustomDebugInformation([System.Reflection.Metadata.EntityHandle]::ModuleDefinition)) {
                        $info = $pdb.GetCustomDebugInformation($handle)
                        if ($pdb.GetGuid($info.Kind) -eq $sourceLinkGuid) { $sourceLink = [System.Text.Encoding]::UTF8.GetString($pdb.GetBlobBytes($info.Value)) }
                    }
                    foreach ($handle in $pdb.Documents) {
                        $document = $pdb.GetDocument($handle)
                        $embedsSource = $false
                        foreach ($infoHandle in $pdb.GetCustomDebugInformation($handle)) {
                            $info = $pdb.GetCustomDebugInformation($infoHandle)
                            if ($pdb.GetGuid($info.Kind) -ne $embeddedSourceGuid) { continue }
                            $embedsSource = $true
                            $bytes = $pdb.GetBlobBytes($info.Value)
                            $uncompressedSize = [System.BitConverter]::ToInt32($bytes, 0)
                            if ($uncompressedSize -eq 0) { $embeddedSources += [System.Text.Encoding]::UTF8.GetString($bytes, 4, $bytes.Length - 4) }
                            else {
                                $content = [System.IO.MemoryStream]::new($bytes, 4, $bytes.Length - 4)
                                $deflate = [System.IO.Compression.DeflateStream]::new($content, [System.IO.Compression.CompressionMode]::Decompress)
                                $sourceReader = [System.IO.StreamReader]::new($deflate, [System.Text.Encoding]::UTF8)
                                try { $embeddedSources += $sourceReader.ReadToEnd() } finally { $sourceReader.Dispose() }
                            }
                        }
                        $checksums += [pscustomobject]@{
                            Name = $pdb.GetString($document.Name); Algorithm = $pdb.GetGuid($document.HashAlgorithm)
                            Hash = [System.Convert]::ToHexString($pdb.GetBlobBytes($document.Hash)); EmbedsSource = $embedsSource
                        }
                    }
                }
                finally { $provider.Dispose() }
            }
        }
        [pscustomobject]@{
            Embedded = $embedded; Documents = $documents; Paths = $codeView + $documents
            SourceLink = $sourceLink; EmbeddedSources = $embeddedSources; Checksums = $checksums
        }
    }
    finally { $pe.Dispose(); $memory.Dispose() }
}

$packagePaths = [System.Collections.Generic.List[string]]::new()
foreach ($package in $Packages) {
    $id = $package.Id
    $found = @(Get-ChildItem -LiteralPath $OutputDir -Filter "$id.*.nupkg" -File |
        Where-Object { $_.Name -match "^$([regex]::Escape($id))\.\d" -and $_.Name -notlike "*.symbols.nupkg" })
    if ($found.Count -ne 1) {
        $problems.Add("${id}: expected one .nupkg in '$OutputDir', found $($found.Count).")
        continue
    }
    $packagePaths.Add($found[0].FullName)

    $zip = [System.IO.Compression.ZipFile]::OpenRead($found[0].FullName)
    try {
        $entries = @($zip.Entries | ForEach-Object { $_.FullName })
        $nuspecEntry = $zip.Entries | Where-Object { $_.FullName -like "*.nuspec" -and $_.FullName -notlike "*/*" } | Select-Object -First 1
        if (-not $nuspecEntry) { $problems.Add("${id}: the package has no nuspec."); continue }
        $reader = [System.IO.StreamReader]::new($nuspecEntry.Open())
        try { $nuspec = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }

        $commit = $nuspec.package.metadata.SelectSingleNode("*[local-name()='repository']")?.GetAttribute("commit")
        foreach ($dll in $package.Dlls) {
            $entry = $zip.Entries | Where-Object { $_.FullName -eq $dll } | Select-Object -First 1
            if (-not $entry) { continue } # reported with the other missing files below
            $pdb = Get-PdbPaths $entry
            if (-not $pdb.Embedded) { $problems.Add("${id}: $dll has no embedded PDB."); continue }
            if ($pdb.Documents.Count -eq 0) { $problems.Add("${id}: $dll's embedded PDB names no source files.") }
            # A drive letter (C:\ or C:/) anywhere, or the repository's folder.
            $leaks = @($pdb.Paths | Where-Object {
                    $_ -match '[A-Za-z]:[\\/]' -or $_.IndexOf($ProjectRoot, [StringComparison]::OrdinalIgnoreCase) -ge 0
                })
            if ($leaks.Count -gt 0) {
                $problems.Add("${id}: $dll's embedded PDB holds $($leaks.Count) local path(s), e.g. '$($leaks[0])'.")
            }
            # SourceLink maps the /_/ paths to the public repository at the nuspec's commit; the files git does not
            # track are embedded, and neither SourceLink's map nor those sources may hold a local path.
            $expectedSourceLink = '{"documents":{"/_/*":"' + $ExpectedRepositoryUrl.Replace("https://github.com/", "https://raw.githubusercontent.com/") + "/$commit/*" + '"}}'
            if (-not $pdb.SourceLink) { $problems.Add("${id}: $dll's embedded PDB has no SourceLink map.") }
            elseif ($pdb.SourceLink -ne $expectedSourceLink) {
                $problems.Add("${id}: $dll's SourceLink map is '$($pdb.SourceLink)', expected '$expectedSourceLink'.")
            }
            if ($pdb.EmbeddedSources.Count -eq 0) { $problems.Add("${id}: $dll's embedded PDB embeds no untracked sources.") }
            $sourceLeaks = @($pdb.EmbeddedSources | Where-Object {
                    # The lookbehind keeps https:// out; C:\\ (a path escaped in a C# string) is caught as well as C:\.
                    $_ -match '(?<![A-Za-z])[A-Za-z]:[\\/]' -or
                    $_.IndexOf($ProjectRoot, [StringComparison]::OrdinalIgnoreCase) -ge 0 -or
                    $_.IndexOf($ProjectRoot.Replace('\', '\\'), [StringComparison]::OrdinalIgnoreCase) -ge 0
                })
            if ($sourceLeaks.Count -gt 0) { $problems.Add("${id}: $dll's embedded PDB embeds $($sourceLeaks.Count) source file(s) holding a local path.") }
            # A debugger fetches a /_/ document from SourceLink's URL and, by default, uses it only if its checksum is
            # the one in the PDB. GitHub serves the blob at the commit, so the compiler must have hashed exactly those
            # bytes (a working tree checked out with CRLF line endings would not). A document git does not track at
            # that commit (generated during the build) cannot be fetched, so its source must be embedded instead.
            $sha256Guid = [guid]'8829D00F-11B8-4213-878B-770E8597AC16'
            foreach ($document in $pdb.Checksums | Where-Object { $_.Name -like '/_/*' }) {
                $path = $document.Name.Substring(3)
                $blob = if ($commit) { Get-GitBlobBytes -Commit $commit -Path $path } else { $null }
                if ($null -eq $blob) {
                    if (-not $document.EmbedsSource) { $problems.Add("${id}: $dll's $($document.Name) is not in git at $commit and its source is not embedded.") }
                    continue
                }
                if ($document.Algorithm -ne $sha256Guid) {
                    $problems.Add("${id}: $dll's $($document.Name) has checksum algorithm $($document.Algorithm), expected SHA-256.")
                    continue
                }
                $blobHash = [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([byte[]]$blob))
                if ($document.Hash -ne $blobHash) {
                    $problems.Add("${id}: $dll's checksum of $($document.Name) is not the SHA-256 of git's blob at $commit (compiled with other line endings?).")
                }
            }
        }

        foreach ($entry in $zip.Entries | Where-Object { $package.NoTokens -and $_.FullName -like "content/*" }) {
            $reader = [System.IO.StreamReader]::new($entry.Open())
            try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
            foreach ($token in $package.NoTokens) {
                if ($text.Contains($token)) { $problems.Add("${id}: $($entry.FullName) still holds $token.") }
            }
        }
    }
    finally { $zip.Dispose() }

    $meta = $nuspec.package.metadata

    if ($meta.id -ne $id) { $problems.Add("${id}: nuspec id is '$($meta.id)'.") }
    if (-not $expectedVersion) { $problems.Add("${id}: no shared version to compare '$($meta.version)' with.") }
    elseif ($meta.version -ne $expectedVersion) { $problems.Add("${id}: version is '$($meta.version)', expected '$expectedVersion'.") }
    if ($meta.authors -ne $ExpectedAuthors) { $problems.Add("${id}: authors is '$($meta.authors)', expected '$ExpectedAuthors'.") }
    if ($meta.copyright -ne $ExpectedCopyright) { $problems.Add("${id}: copyright is '$($meta.copyright)', expected '$ExpectedCopyright'.") }
    if ($meta.tags -ne $ExpectedTags) { $problems.Add("${id}: tags are '$($meta.tags)', expected '$ExpectedTags'.") }
    if ($meta.projectUrl -ne $ExpectedProjectUrl) { $problems.Add("${id}: projectUrl is '$($meta.projectUrl)', expected '$ExpectedProjectUrl'.") }

    if ($meta.license.type -ne "expression" -or $meta.license.InnerText -ne $ExpectedLicense) {
        $problems.Add("${id}: license expression is not '$ExpectedLicense'.")
    }
    if ($entries -notcontains "LICENSE.txt") { $problems.Add("${id}: LICENSE.txt is not at the package root.") }

    if (-not $meta.readme) { $problems.Add("${id}: no readme in the nuspec.") }
    elseif ($entries -notcontains $meta.readme) { $problems.Add("${id}: readme '$($meta.readme)' is not in the package.") }

    if (-not $meta.icon) { $problems.Add("${id}: no icon in the nuspec.") }
    elseif ($entries -notcontains $meta.icon) { $problems.Add("${id}: icon '$($meta.icon)' is not in the package.") }

    $packageTypes = @($meta.SelectNodes("*[local-name()='packageTypes']/*[local-name()='packageType']") | ForEach-Object { $_.name })
    $expectedTypes = @($package.PackageType | Where-Object { $_ })
    if (($packageTypes -join ',') -ne ($expectedTypes -join ',')) {
        $problems.Add("${id}: package type is '$($packageTypes -join ',')', expected '$($expectedTypes -join ',')'.")
    }

    $repository = $meta.SelectSingleNode("*[local-name()='repository']")
    if (-not $repository) { $problems.Add("${id}: the nuspec has no repository element.") }
    else {
        if ($repository.GetAttribute("type") -ne "git") { $problems.Add("${id}: repository type is '$($repository.GetAttribute('type'))', expected 'git'.") }
        if ($repository.GetAttribute("url") -ne $ExpectedRepositoryUrl) { $problems.Add("${id}: repository url is '$($repository.GetAttribute('url'))', expected '$ExpectedRepositoryUrl'.") }
        if ($repository.GetAttribute("commit") -notmatch '^[0-9a-f]{40}$') { $problems.Add("${id}: repository commit is '$($repository.GetAttribute('commit'))', expected 40 hex characters.") }
    }

    foreach ($file in $package.Files) {
        if ($entries -notcontains $file) { $problems.Add("${id}: $file is not in the package.") }
    }

    # The dependency must be on at least the shared version: "1.0.0" (NuGet's ">= 1.0.0") and "[1.0.0]" both start
    # there, so only the range's lower bound is compared.
    $dependencies = @($meta.SelectNodes(".//*[local-name()='dependencies']//*[local-name()='dependency']"))
    foreach ($dependencyId in $package.Dependencies) {
        $matching = @($dependencies | Where-Object { $_.id -eq $dependencyId })
        if ($matching.Count -eq 0) { $problems.Add("${id}: no dependency on $dependencyId."); continue }
        foreach ($dependency in $matching) {
            $minimum = ($dependency.version -replace '[\[\]()]', '').Split(',')[0].Trim()
            if ($expectedVersion -and $minimum -ne $expectedVersion) {
                $problems.Add("${id}: depends on $dependencyId $($dependency.version), expected at least $expectedVersion.")
            }
        }
    }
}

if ($problems.Count -gt 0) {
    Write-Host "Problems with the SDK packages:" -ForegroundColor Red
    foreach ($problem in $problems) { Write-Host "  - $problem" -ForegroundColor Red }
    exit 1
}

Write-Host "Packed and checked:" -ForegroundColor Green
foreach ($path in $packagePaths) { Write-Host "  $path" }
foreach ($package in $Packages) {
    foreach ($file in $package.Files) { Write-Host "  $($package.Id) carries $file" }
}
exit 0
