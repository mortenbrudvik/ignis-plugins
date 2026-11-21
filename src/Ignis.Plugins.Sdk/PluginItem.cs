using Ignis.Plugins.Protocol;

namespace Ignis.Plugins.Sdk;

/// <summary>One item of a plugin's item list.</summary>
/// <param name="Id">Identifies the item: loading an item again with the same id replaces it.</param>
/// <param name="Title">The main line, and what the search matches.</param>
public sealed record PluginItem(string Id, string Title)
{
    /// <summary>The line under the title.</summary>
    public string? Subtitle { get; init; }

    /// <summary>An image file for the icon.</summary>
    public string? IconPath { get; init; }

    /// <summary>Ranks the item among others; the launcher picks a default when left out.</summary>
    public int? Score { get; init; }

    /// <summary>More words the search matches besides the title.</summary>
    public IReadOnlyList<string> Keywords { get; init; } = [];

    /// <summary>What can be done with the item. The first one is the default unless another is marked.</summary>
    public IReadOnlyList<PluginAction> Actions { get; init; } = [];

    internal ItemDto ToDto() => new(
        Id,
        Title,
        Subtitle,
        IconPath is null ? null : new IconDto(IconPath, null, null, null),
        Score,
        Keywords.Count == 0 ? null : Keywords,
        PluginAction.ToDtos(Id, Actions));
}
