# Ignis plugins

The SDK for writing plugins for [Ignis](https://apps.microsoft.com/detail/9PKBMN42WRW2), a launcher for Windows 11
(like Spotlight or Alfred) with fuzzy search for apps and documents, opened with a global hotkey.

An Ignis plugin is a program of its own: Ignis starts it as a separate process and talks to it over standard input
and output (newline-delimited JSON-RPC, "protocol 1"). A plugin answers the searches that start with its keyword,
supplies items that Ignis searches itself, or acts as a fallback when nothing else matches, and can offer actions,
previews, settings and secrets. The plugin is installed from a ZIP in Ignis's settings. The SDK in this repository
(C#, Native AOT compatible) does the protocol for you.

Ignis is on the Microsoft Store: https://apps.microsoft.com/detail/9PKBMN42WRW2

## Get started

```powershell
dotnet new install Ignis.Plugins.Templates
dotnet new ignis-plugin -n MyPlugin
```

The new project builds the installable ZIP with `dotnet publish -c Release`. The
[developer guide](docs/developer-guide.md) goes through everything a plugin can do; the same guide is on the web at
https://brudvik.com/ignis/plugins.

## Packages

| Package | What it is |
|---------|------------|
| [Ignis.Plugins.Sdk](https://www.nuget.org/packages/Ignis.Plugins.Sdk) | The SDK: `PluginHost.RunAsync`, the handler interfaces and the plugin context |
| [Ignis.Plugins.Protocol](https://www.nuget.org/packages/Ignis.Plugins.Protocol) | Protocol 1: the messages and the JSON-RPC connection (used by the SDK) |
| [Ignis.Plugins.Templates](https://www.nuget.org/packages/Ignis.Plugins.Templates) | The `dotnet new ignis-plugin` template |

## This repository

| Folder | Contents |
|--------|----------|
| `src/` | The three packages' projects, and `src/PluginPackaging/` with what they share (version, license, icon, READMEs) |
| `tests/Ignis.Plugins.Tests/` | The SDK's tests |
| `tools/PluginGuidePage/` | Renders `docs/developer-guide.md` into the guide page on brudvik.com |
| `build/` | Pack and check scripts, also run by CI |

Build and test with `dotnet build Ignis.Plugins.sln` and `dotnet test tests/Ignis.Plugins.Tests`. Releasing is in
[docs/RELEASING.md](docs/RELEASING.md).

## Problems and questions

Report a problem with the SDK, the packages or the guide in this repository's
[GitHub Issues](https://github.com/mortenbrudvik/ignis-plugins/issues).

## License

[MIT](LICENSE)
