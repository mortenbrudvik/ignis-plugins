namespace IgnisPlugin;

// Inside the namespace, so that the SDK's types win over a namespace of the same name (a project named PluginResult).
using System.Runtime.CompilerServices;
using Ignis.Plugins.Sdk;

/// <summary>
/// Answers the searches that start with the plugin's keyword (set in plugin.json). This is a sample that shows the
/// search text in upper case, ready to copy: replace it with what your plugin does.
/// </summary>
sealed class IgnisPluginQueryHandler : IQueryHandler
{
    public async IAsyncEnumerable<PluginResult> QueryAsync(
        PluginQuery query, [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query.Text))
        {
            yield return new PluginResult("help", "Type some text to shout it")
            {
                Subtitle = "Shows what you type in upper case, ready to copy",
            };
            yield break;
        }

        var shouted = query.Text.ToUpperInvariant();

        yield return new PluginResult("shout", shouted)
        {
            Subtitle = "Enter to copy",
            Actions = [PluginAction.Copy(shouted)],
        };
    }
}
