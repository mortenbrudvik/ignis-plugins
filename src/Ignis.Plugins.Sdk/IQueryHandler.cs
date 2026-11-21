namespace Ignis.Plugins.Sdk;

/// <summary>A search as the plugin sees it. <paramref name="Reason"/> is <c>"keyword"</c>, <c>"global"</c> or <c>"fallback"</c>.</summary>
public sealed record PluginQuery(string Text, string? Keyword, string Reason);

/// <summary>Implemented by a plugin that answers searches.</summary>
public interface IQueryHandler
{
    /// <summary>
    /// Yields the results for <paramref name="query"/>. Results that are ready quickly are answered together;
    /// slower ones are streamed to the launcher as they are yielded. Yielding a result with an
    /// <see cref="PluginResult.Id"/> already yielded replaces it. <paramref name="ct"/> is cancelled when the
    /// search is no longer wanted (the user typed more, or the plugin is shutting down).
    /// </summary>
    IAsyncEnumerable<PluginResult> QueryAsync(PluginQuery query, CancellationToken ct);
}
