# PLUGIN_NAME

A plugin for Ignis, the launcher for Windows 11. Type `PLUGIN_KEYWORD` and some text in Ignis, and the plugin
shows the text in upper case; Enter copies it. Make it do what you want in `IgnisPluginQueryHandler.cs`, and set
its name, description and author in `plugin.json`.

## Build the plugin

```powershell
dotnet publish -c Release
```

This compiles the plugin with Native AOT, as one exe that needs no .NET runtime, and writes the installable
package `bin\Release\PLUGIN_ID-1.0.0.zip` (named after `id` and `version` in `plugin.json`). Use
`dotnet publish`; Visual Studio's Publish command isn't supported.

You need:

- the .NET 10 SDK;
- the C++ build tools, which Native AOT uses: the "Desktop development with C++" workload, in Visual Studio or
  in the Build Tools for Visual Studio.

If the publish fails with an error about `vswhere`, put Visual Studio's installer folder on `PATH` and publish
again:

```powershell
$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;$env:PATH"
dotnet publish -c Release
```

## Install it in Ignis

Open Ignis's Settings (right-click the Ignis icon in the notification area and choose **Settings...**). Under
**Plugins**, choose **Install plugin**, pick the ZIP and answer Yes. Then open Ignis and type
`PLUGIN_KEYWORD hello`.

To update the plugin, raise `version` in `plugin.json`, publish again and install the new ZIP.

The plugin's log is `Logs\Plugins\PLUGIN_ID.log` in Ignis's data folder; the plugin's card in Settings opens it
with **View log**. The data folder is `%LOCALAPPDATA%\Ignis` with the installer build of Ignis, and
`%LOCALAPPDATA%\Packages\MortenBrudvik.Ignis_x7deb10xce5bj\LocalCache\Local\Ignis` with the Microsoft Store build
(unless the installer build made `%LOCALAPPDATA%\Ignis` on that Windows account first).

## Publishing your plugin

This folder (the one with `plugin.json`) must be the root of the repository: GitHub runs only the workflows in
`.github/workflows` at the root. Push the repository to GitHub. To make a release:

1. Set `version` in `plugin.json` to the version you release (three numbers, such as `0.1.0`) and commit.
2. Tag the commit `v<version>` (for example `git tag v0.1.0`) and push the tag (`git push origin v0.1.0`).

The workflow in `.github/workflows/release.yml` then checks that the tag matches `version` (`build/check-tag.ps1`),
builds the ZIP with `dotnet publish -c Release`, attests it and creates a GitHub release with the ZIP attached.
The attestation proves that this ZIP was built from this commit by this repository's workflow. Check a downloaded
ZIP with `gh attestation verify <zip> --repo <owner>/<repository>`.

## Getting your plugin listed

The Ignis plugin list takes plugins with a public repository, a license and releases made by this workflow, which
runs on GitHub's own runners as the list requires. What else it requires, how to send yours, and what the review
looks at: https://github.com/mortenbrudvik/ignis-plugin-registry/blob/main/CONTRIBUTING.md

Before the first release, make sure the plugin's id (`PLUGIN_ID`, the `id` in `plugin.json`) is one that is
yours, such as `yourname.weather`: the list keeps an id for good, and a plain name is easily taken. Change `id` in
`plugin.json` before you tag; a new project takes it as an option, `dotnet new ignis-plugin -n Weather --id
yourname.weather`.

## More

The plugin guide covers results and actions, item sources, settings, secrets, host services and everything in
`plugin.json`: https://brudvik.com/ignis/plugins
