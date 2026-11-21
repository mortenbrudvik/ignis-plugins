using IgnisPlugin;

// The SDK type by its full name, so that a project named like it (PluginHost) still builds.
await global::Ignis.Plugins.Sdk.PluginHost.RunAsync(new IgnisPluginQueryHandler());
