using Ignis.Plugins.Protocol;

namespace Ignis.Plugins.Sdk;

/// <summary>One search result.</summary>
/// <param name="Id">Identifies the result for the plugin's own use and for replacing it later in the same query.</param>
/// <param name="Title">The main line.</param>
public sealed record PluginResult(string Id, string Title)
{
    /// <summary>The line under the title.</summary>
    public string? Subtitle { get; init; }

    /// <summary>An image file for the icon.</summary>
    public string? IconPath { get; init; }

    /// <summary>Ranks the result among others; the launcher picks a default when left out.</summary>
    public int? Score { get; init; }

    /// <summary>What Right arrow puts in the search box (Tab opens the actions menu).</summary>
    public string? Autocomplete { get; init; }

    /// <summary>Markdown for the detail pane.</summary>
    public string? PreviewMarkdown { get; init; }

    /// <summary>Plain text for the detail pane. Markdown is shown in preference to it.</summary>
    public string? PreviewText { get; init; }

    /// <summary>An image file (png, jpg, gif or bmp) for the detail pane. Markdown and text are shown in preference to it.</summary>
    public string? PreviewImagePath { get; init; }

    /// <summary>What can be done with the result. The first one is the default unless another is marked.</summary>
    public IReadOnlyList<PluginAction> Actions { get; init; } = [];

    internal ResultDto ToDto() => new(
        Id,
        Title,
        Subtitle,
        IconPath is null ? null : new IconDto(IconPath, null, null, null),
        Score,
        Autocomplete,
        PreviewMarkdown is null && PreviewText is null && PreviewImagePath is null
            ? null
            : new PreviewDto(PreviewMarkdown, PreviewText, PreviewImagePath),
        PluginAction.ToDtos(Id, Actions));
}
