# Ignis.Plugins.Sdk

The C# SDK for plugins for Ignis, a launcher for Windows 11. Ignis is on the Microsoft Store.

A plugin is a small program that Ignis starts and talks to. It answers what the user types after its keyword,
or hands Ignis a list of items to search, or both. With this package you implement `IQueryHandler` (or
`IItemSource`), call `PluginHost.RunAsync`, and the SDK does the talking. It also makes `dotnet publish` write
the plugin's installable ZIP.

## Quick start

```powershell
dotnet new install Ignis.Plugins.Templates
dotnet new ignis-plugin -n Shout
cd Shout
dotnet publish -c Release
```

Then install `bin\Release\shout-1.0.0.zip` in Ignis (Settings, Plugins, Install plugin) and type `shout hello`.
Publishing needs the .NET 10 SDK and the C++ build tools ("Desktop development with C++"), which Native AOT uses.

## Documentation

The plugin guide, and where to get Ignis: https://brudvik.com/ignis/plugins
