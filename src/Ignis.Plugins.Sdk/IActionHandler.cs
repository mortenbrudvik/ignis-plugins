namespace Ignis.Plugins.Sdk;

/// <summary>The user picked an action (a <see cref="PluginAction.Custom"/> one) on a result, or in general when <paramref name="ResultId"/> is null.</summary>
public sealed record PluginActionRequest(string? ResultId, string ActionId);

/// <summary>What the launcher does afterwards: hides, or stays open, optionally filling the search box.</summary>
public sealed record ActionOutcome(bool KeepOpen, string? SetQuery = null)
{
    /// <summary>Hide the launcher.</summary>
    public static ActionOutcome Hide { get; } = new(false);

    /// <summary>Leave the launcher open.</summary>
    public static ActionOutcome KeepWindowOpen { get; } = new(true);
}

/// <summary>Implemented by a plugin whose results have <see cref="PluginAction.Custom"/> actions.</summary>
public interface IActionHandler
{
    /// <summary>
    /// Does the action <paramref name="request"/> names and says what the launcher does afterwards.
    /// <paramref name="ct"/> is cancelled when Ignis stops waiting for the answer (after Ignis's time limit for actions,
    /// 10 seconds today) or the plugin is shutting down. At shutdown the plugin is disposed shortly before
    /// <paramref name="ct"/> is cancelled, so an action still running then may see its plugin already disposed.
    /// </summary>
    Task<ActionOutcome> InvokeAsync(PluginActionRequest request, CancellationToken ct);
}
