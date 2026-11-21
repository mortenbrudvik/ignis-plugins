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

## More

The plugin guide covers results and actions, item sources, settings, secrets, host services and everything in
`plugin.json`: https://brudvik.com/ignis/plugins
