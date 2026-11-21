namespace Ignis.Plugins.Sdk;

/// <summary>
/// Implemented by a plugin that answers when nothing else found anything for what the user typed
/// (such as "search the web for ..."). Ignis asks it with <see cref="PluginQuery.Reason"/> <c>"fallback"</c>,
/// only for plain searches, and lists its results last.
/// </summary>
public interface IFallbackHandler
{
    /// <summary>
    /// Yields the results for <paramref name="query"/>, the way <see cref="IQueryHandler.QueryAsync"/> does.
    /// <paramref name="ct"/> is cancelled when the search is no longer wanted.
    /// </summary>
    IAsyncEnumerable<PluginResult> FallbackAsync(PluginQuery query, CancellationToken ct);
}
