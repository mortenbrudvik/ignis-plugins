namespace Ignis.Plugins.Sdk;

/// <summary>
/// Implemented by a plugin that hands Ignis a list of items (bookmarks, boards, snippets) which Ignis keeps
/// and searches by itself, so the plugin is not asked on every keystroke.
/// </summary>
public interface IItemSource
{
    /// <summary>
    /// Ignis asks for the items: soon after it starts (or the plugin is installed or turned on), again whenever the
    /// manifest's <c>refresh</c> has passed, and when a source that watches is started again. Saying the data changed (<see cref="PluginItems.NotifyDataChangedAsync"/>) does not
    /// start a load; send changes with <see cref="PluginItems.UpsertAsync"/> and <see cref="PluginItems.RemoveAsync"/>.
    /// </summary>
    Task<ItemLoad> LoadAsync(ItemLoadRequest request, CancellationToken ct);
}

/// <summary>What Ignis asks of <see cref="IItemSource.LoadAsync"/>.</summary>
/// <param name="SyncToken">
/// The token of the last load Ignis has in full, or null if it has none. Answer with
/// <see cref="ItemLoadMode.Delta"/> to send only what changed since it.
/// </param>
public sealed record ItemLoadRequest(string? SyncToken);

/// <summary>Whether a load replaces all the items Ignis has or changes them.</summary>
public enum ItemLoadMode
{
    /// <summary>The items are all there is: Ignis forgets the ones not in the load.</summary>
    Reset,

    /// <summary>The items are new or changed: Ignis adds them to, or replaces them among, those it has.</summary>
    Delta,
}

/// <summary>The answer to a load.</summary>
/// <param name="Mode">Whether <paramref name="Items"/> are everything or only what changed.</param>
/// <param name="Items">The items. A load too big for one message is sent in several by the SDK.</param>
/// <param name="SyncToken">Handed back in the next <see cref="ItemLoadRequest"/>; anything that tells the plugin where it was.</param>
public sealed record ItemLoad(ItemLoadMode Mode, IReadOnlyList<PluginItem> Items, string? SyncToken = null);
