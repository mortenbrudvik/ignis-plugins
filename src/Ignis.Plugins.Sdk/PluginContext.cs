namespace Ignis.Plugins.Sdk;

/// <summary>
/// What the launcher tells a plugin about itself and where the plugin lives. The SDK makes it when Ignis starts the
/// plugin; a plugin is handed one and never makes its own.
/// </summary>
public sealed class PluginContext
{
    internal PluginContext(IPluginLogger logger, string dataDirectory, string ignisVersion, string culture, string theme,
        PluginItems items, PluginHostServices host, PluginSettings settings, PluginSecrets secrets)
    {
        Logger = logger;
        DataDirectory = dataDirectory;
        IgnisVersion = ignisVersion;
        Culture = culture;
        Theme = theme;
        Items = items;
        Host = host;
        Settings = settings;
        Secrets = secrets;
    }

    /// <summary>Writes to the plugin's log in the launcher.</summary>
    public IPluginLogger Logger { get; }

    /// <summary>A folder the plugin can keep its own files in.</summary>
    public string DataDirectory { get; }

    /// <summary>The version of Ignis that started the plugin, in three parts such as <c>"2.1.0"</c>.</summary>
    public string IgnisVersion { get; }

    /// <summary>The launcher's UI culture, e.g. <c>"en-US"</c>.</summary>
    public string Culture { get; }

    /// <summary>The launcher's theme, <c>"light"</c> or <c>"dark"</c>.</summary>
    public string Theme { get; }

    /// <summary>Tells Ignis when the plugin's items change; only an <see cref="IItemSource"/> has any.</summary>
    public PluginItems Items { get; }

    /// <summary>What the plugin can ask Ignis to do for it: the clipboard, opening and starting things, notifications.</summary>
    public PluginHostServices Host { get; }

    /// <summary>The plugin's settings, already read when <see cref="IPluginStartup.StartAsync"/> runs.</summary>
    public PluginSettings Settings { get; }

    /// <summary>The plugin's secrets, already read when <see cref="IPluginStartup.StartAsync"/> runs.</summary>
    public PluginSecrets Secrets { get; }
}
