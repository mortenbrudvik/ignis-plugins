using Ignis.Plugins.Protocol;

namespace Ignis.Plugins.Sdk;

/// <summary>
/// Tells Ignis about changes to the plugin's items outside a load: a new or changed item, a removed one, or only
/// that the data changed, so that the search shown is run again. Reached through <see cref="PluginContext.Items"/>.
/// </summary>
public sealed class PluginItems
{
    private readonly JsonRpcConnection _connection;
    private readonly IPluginLogger _logger;

    internal PluginItems(JsonRpcConnection connection, IPluginLogger logger)
    {
        _connection = connection;
        _logger = logger;
    }

    /// <summary>Adds <paramref name="items"/>, replacing those Ignis already has with the same id. A long list is sent in several messages.</summary>
    public async Task UpsertAsync(IReadOnlyList<PluginItem> items, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        foreach (var page in ToPages(items))
            await SendAsync(new ItemsChangedParams(page, null, null, null), ct).ConfigureAwait(false);
    }

    /// <summary>Drops the items with these ids.</summary>
    public Task RemoveAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return ids.Count == 0 ? Task.CompletedTask : SendAsync(new ItemsChangedParams(null, ids, null, null), ct);
    }

    /// <summary>
    /// Says the plugin's data changed, so Ignis runs the search it shows again (at most once a second per plugin). It
    /// does not start a load (<see cref="IItemSource.LoadAsync"/>): an item source sends what changed with
    /// <see cref="UpsertAsync"/> and <see cref="RemoveAsync"/>, or waits for its <c>refresh</c>.
    /// </summary>
    public Task NotifyDataChangedAsync(CancellationToken ct = default) =>
        SendAsync(new ItemsChangedParams(null, null, null, null), ct);

    /// <summary>The items as wire items in pages of at most <see cref="MessagePager.PageBytes"/>; an item too big for that is logged and left out.</summary>
    internal List<IReadOnlyList<ItemDto>> ToPages(IReadOnlyList<PluginItem> items) =>
        MessagePager.Pages(
            items.Select(i => i.ToDto()),
            ProtocolJsonContext.Default.ItemDto,
            item => _logger.Error($"Item '{item.Id}' is too large to send (over {MessagePager.PageBytes} bytes) and was left out.")).ToList();

    internal Task SendAsync(ItemsChangedParams message, CancellationToken ct) =>
        _connection.NotifyAsync(ProtocolInfo.ItemsChanged, message, ProtocolJsonContext.Default.ItemsChangedParams, ct);
}
