using Ignis.Plugins.Protocol;

namespace Ignis.Plugins.Sdk;

/// <summary>
/// Something the user can do with a result. The first four kinds are done by the launcher itself;
/// <see cref="Custom"/> asks the plugin (its <see cref="IActionHandler"/>).
/// </summary>
public sealed record PluginAction
{
    private PluginAction()
    {
    }

    /// <summary>Run this one on Enter. When no action of a result is marked, the first is the default.</summary>
    public bool IsDefault { get; init; }

    /// <summary>Leave the launcher open afterwards instead of hiding it.</summary>
    public bool KeepOpen { get; init; }

    /// <summary>
    /// For a <see cref="Custom"/> action: hide the launcher as soon as the action is sent, without waiting for
    /// the plugin's answer. Without it (and without <see cref="KeepOpen"/>) the launcher waits for the answer.
    /// </summary>
    public bool HideAtOnce { get; init; }

    /// <summary>
    /// A key combination that runs this action, such as <c>Ctrl+D</c>. It needs Ctrl or Alt unless it is F1 to F24;
    /// keys are A-Z, 0-9, F1-F24, Delete, Insert and Space. One Ignis uses itself is refused.
    /// </summary>
    public string? Shortcut { get; init; }

    /// <summary>Ask the user first. The launcher shows the question with <b>No</b> as the default answer.</summary>
    public ActionConfirmation? Confirm { get; init; }

    internal string? Kind { get; private init; }
    internal string Id { get; private init; } = "";
    internal string Title { get; private init; } = "";
    internal string? Text { get; private init; }
    internal string? Target { get; private init; }
    internal string? Command { get; private init; }
    internal IReadOnlyList<string>? Args { get; private init; }
    internal string? WorkingDirectory { get; private init; }

    /// <summary>Puts <paramref name="text"/> on the clipboard.</summary>
    public static PluginAction Copy(string text, string title = "Copy") =>
        new() { Kind = "copy", Id = "$copy", Title = title, Text = text };

    /// <summary>Opens a file, folder or URL.</summary>
    public static PluginAction Open(string target, string title = "Open") =>
        new() { Kind = "open", Id = "$open", Title = title, Target = target };

    /// <summary>Starts a program with <paramref name="args"/>, in <paramref name="workingDirectory"/> when given.</summary>
    /// <remarks>The title comes third, as in <see cref="Copy"/> and <see cref="Open"/>: <c>Launch(cmd, args, "Start")</c>.</remarks>
    public static PluginAction Launch(string command, IReadOnlyList<string>? args = null, string title = "Launch", string? workingDirectory = null) =>
        new() { Kind = "launch", Id = "$launch", Title = title, Command = command, Args = args, WorkingDirectory = workingDirectory };

    /// <summary>Puts <paramref name="text"/> in the search box.</summary>
    public static PluginAction SetQuery(string text, string title) =>
        new() { Kind = "setQuery", Id = "$setQuery", Title = title, Text = text };

    /// <summary>
    /// An action the plugin handles itself: <see cref="IActionHandler"/> gets <paramref name="id"/> as it is.
    /// Ids starting with <c>$</c> are reserved for the built-in kinds.
    /// </summary>
    public static PluginAction Custom(string id, string title)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (id.StartsWith('$'))
            throw new ArgumentException("Ids starting with '$' are reserved for the built-in actions.", nameof(id));
        return new() { Id = id, Title = title };
    }

    // A built-in kind is done by Ignis, which always has an answer for the window. A custom action's outcome is
    // left open (null) unless the author chose one: Ignis then waits for the plugin's answer.
    private static string? OutcomeOf(PluginAction action) =>
        action.Kind is null
            ? action.HideAtOnce ? "hide" : action.KeepOpen ? "keepOpen" : null
            : action.KeepOpen ? "keepOpen" : "hide";

    internal static IReadOnlyList<ActionDto>? ToDtos(string resultId, IReadOnlyList<PluginAction> actions)
    {
        if (actions.Count == 0)
            return null;

        var firstIsDefault = !actions.Any(a => a.IsDefault);
        var builtInCounts = new Dictionary<string, int>();
        var customIds = new HashSet<string>();
        var dtos = new List<ActionDto>(actions.Count);
        for (var i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            string id;
            if (action.Kind is null)
            {
                // The plugin's own contract with its IActionHandler: never changed.
                id = action.Id;
                if (!customIds.Add(id))
                    throw new ArgumentException($"Two actions of result '{resultId}' have the id '{id}'.", nameof(actions));
            }
            else
            {
                // Two actions of one built-in kind (two copies) need ids of their own: "$copy", "$copy.1".
                builtInCounts.TryGetValue(action.Id, out var count);
                builtInCounts[action.Id] = count + 1;
                id = count == 0 ? action.Id : $"{action.Id}.{count}";
            }

            dtos.Add(new ActionDto(
                id,
                action.Title,
                action.IsDefault || (firstIsDefault && i == 0),
                action.Shortcut,
                OutcomeOf(action),
                action.Confirm is { } confirm ? new ConfirmDto(confirm.Title, confirm.Message, confirm.Button) : null,
                action.Kind,
                action.Text,
                action.Target,
                action.Command,
                action.Args,
                action.WorkingDirectory));
        }

        return dtos;
    }
}

/// <summary>The question asked before an action runs. <paramref name="Button"/> is the text of the yes button ("Yes" when left out).</summary>
public sealed record ActionConfirmation(string Title, string Message, string? Button = null);
