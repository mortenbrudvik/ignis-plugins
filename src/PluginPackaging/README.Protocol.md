# Ignis.Plugins.Protocol

The wire format between Ignis, a launcher for Windows 11, and its plugins: the protocol's message types and the
JSON-RPC connection (one JSON message per line over stdin and stdout) that the Ignis plugin SDK is built on.

To write a plugin, you want `Ignis.Plugins.Sdk`, which uses this package and does the talking for you, or the
template: `dotnet new install Ignis.Plugins.Templates`.

## Documentation

The plugin guide: https://brudvik.com/ignis/plugins
