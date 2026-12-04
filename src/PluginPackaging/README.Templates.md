# Ignis.Plugins.Templates

The `dotnet new` template for plugins for Ignis, a launcher for Windows 11. Ignis is on the Microsoft Store.

`dotnet new ignis-plugin` makes a working plugin project: a class that answers what the user types after the
plugin's keyword, its `plugin.json`, and a project that references `Ignis.Plugins.Sdk` and is published with
Native AOT. Options: `--id` (the plugin's id) and `--keyword`; by default both are made from the project name.

## Quick start

```powershell
dotnet new install Ignis.Plugins.Templates
dotnet new ignis-plugin -n Shout
cd Shout
dotnet publish -c Release
```

Then install `bin\Release\shout-1.0.0.zip` in Ignis (Settings, Plugins, Install plugin) and type `shout hello`.
Publishing needs the .NET 10 SDK and the C++ build tools ("Desktop development with C++"), which Native AOT uses.

The project also has a GitHub workflow: push a tag `v<version>` and it builds the ZIP, attests it and makes a release.
The project's folder must be the root of its GitHub repository, where GitHub looks for workflows. If you mean to get
the plugin listed, give it an id that is yours from the start (`--id yourname.shout`). Publishing and getting listed
are in the guide.

## Documentation

The plugin guide, and where to get Ignis: https://brudvik.com/ignis/plugins
