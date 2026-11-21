namespace Ignis.Plugins.Sdk;

/// <summary>Implemented by a plugin that needs to set something up before its first query.</summary>
public interface IPluginStartup
{
    /// <summary>Runs while the launcher waits for the plugin's answer to <c>initialize</c>, so keep it short.</summary>
    Task StartAsync(PluginContext context, CancellationToken ct);
}
