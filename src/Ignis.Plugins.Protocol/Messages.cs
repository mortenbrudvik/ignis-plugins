using System.Text.Json;

namespace Ignis.Plugins.Protocol;

// The parameter and result shapes of protocol 1. On the wire every property name is camelCase and a
// null property is left out (see ProtocolJsonContext).

/// <summary>Host to plugin, the first request: what the host speaks and where the plugin lives.</summary>
public sealed record InitializeParams(
    IReadOnlyList<int> ProtocolVersions,
    string IgnisVersion,
    string PluginId,
    string DataDirectory,
    string Theme,
    string Culture);

/// <summary>The plugin's answer to <see cref="InitializeParams"/>: the version it picked and what it offers.</summary>
public sealed record InitializeResult(int ProtocolVersion, PluginCapabilities Capabilities);

/// <summary>What a plugin takes part in: keyword/global queries, a browsable item list, fallback results.</summary>
public sealed record PluginCapabilities(bool Query, bool Items, bool Fallback);

/// <summary>A search. <paramref name="Reason"/> is <c>"keyword"</c>, <c>"global"</c> or <c>"fallback"</c>.</summary>
public sealed record QueryParams(string QueryId, string Text, string? Keyword, string Reason);

/// <summary>The answer to a query; more results can follow as <c>results/update</c> until one is <c>done</c>.</summary>
public sealed record QueryResult(IReadOnlyList<ResultDto> Results, bool Done);

/// <summary>
/// Results arriving after the query's answer. A result whose id was sent before replaces it;
/// <paramref name="Remove"/> drops earlier ones.
/// </summary>
public sealed record ResultsUpdateParams(
    string QueryId,
    IReadOnlyList<ResultDto> Results,
    IReadOnlyList<string>? Remove,
    bool Done);

/// <summary>The user picked an action, on a result or (when <paramref name="ResultId"/> is null) in general.</summary>
public sealed record InvokeActionParams(string? ResultId, string ActionId, string? QueryId);

/// <summary>What to do with the launcher afterwards: <c>"hide"</c> or <c>"keepOpen"</c>, optionally filling the search box.</summary>
public sealed record InvokeActionResult(string Outcome, string? SetQuery);

/// <summary>
/// Host to plugin: send the plugin's items. <paramref name="SyncToken"/> is the token of the last complete load
/// (null for the first), so the plugin can answer with only what changed since.
/// </summary>
public sealed record ItemsLoadParams(string? SyncToken);

/// <summary>
/// The answer to <c>items/load</c>. <paramref name="Mode"/> is <c>"reset"</c> (these items are all there is) or
/// <c>"delta"</c> (these changed, on top of what the host has). A big load comes in pages: this is the first,
/// <paramref name="Complete"/> is false, and the rest follow as <c>items/changed</c> until one completes the load.
/// <paramref name="SyncToken"/> comes with the last page.
/// </summary>
public sealed record ItemsLoadResult(
    string Mode,
    IReadOnlyList<ItemDto> Items,
    bool Complete,
    string? SyncToken);

/// <summary>
/// Plugin to host, a notification: items changed outside a load. <paramref name="Upsert"/> adds items or
/// replaces those with the same id, <paramref name="Remove"/> drops items. <paramref name="Complete"/> true ends
/// a paged load and brings its <paramref name="SyncToken"/>. With every field null it only says the plugin's data
/// changed: the host re-runs the search it shows (at most once a second per plugin) and does not start a load.
/// </summary>
public sealed record ItemsChangedParams(
    IReadOnlyList<ItemDto>? Upsert,
    IReadOnlyList<string>? Remove,
    bool? Complete,
    string? SyncToken);

/// <summary>A line for the plugin's log in the host.</summary>
public sealed record LogParams(string Level, string Message, string? Exception);

/// <summary>
/// Host to plugin, a notification: stop the query <paramref name="QueryId"/> that was answered with
/// <c>done: false</c> and is still streaming (<c>$/cancelRequest</c> only reaches a query not yet answered).
/// </summary>
public sealed record QueryCancelParams(string QueryId);

/// <summary>The id of an earlier request to stop working on.</summary>
public sealed record CancelParams(long Id);

/// <summary>For methods that take nothing.</summary>
public sealed record EmptyParams();

/// <summary>For methods that answer nothing.</summary>
public sealed record EmptyResult();

/// <summary>One search result as it crosses the wire.</summary>
public sealed record ResultDto(
    string Id,
    string Title,
    string? Subtitle,
    IconDto? Icon,
    int? Score,
    string? Autocomplete,
    PreviewDto? Preview,
    IReadOnlyList<ActionDto>? Actions);

/// <summary>One item of a plugin's item list as it crosses the wire: found by typing, like an app.</summary>
public sealed record ItemDto(
    string Id,
    string Title,
    string? Subtitle,
    IconDto? Icon,
    int? Score,
    IReadOnlyList<string>? Keywords,
    IReadOnlyList<ActionDto>? Actions);

/// <summary>An icon: an image file, a glyph with a colour, or an inline data URL.</summary>
public sealed record IconDto(string? Path, string? Glyph, string? Color, string? DataUrl);

/// <summary>The detail pane of a result: markdown, plain text or an image.</summary>
public sealed record PreviewDto(string? Markdown, string? Text, string? Image);

/// <summary>A question the host asks before running an action.</summary>
public sealed record ConfirmDto(string Title, string Message, string? Button);

/// <summary>
/// One thing a result can do. Either the host does it from <paramref name="Kind"/> and its fields
/// (copy text, open a target, run a command), or the plugin is asked to via <c>invokeAction</c>.
/// </summary>
public sealed record ActionDto(
    string Id,
    string Title,
    bool Default,
    string? Shortcut,
    string? Outcome,
    ConfirmDto? Confirm,
    string? Kind,
    string? Text,
    string? Target,
    string? Command,
    IReadOnlyList<string>? Args,
    string? WorkingDirectory);

// Host services: requests a plugin sends to Ignis.

/// <summary>A piece of text for <c>host/clipboard/set</c>, <c>host/paste</c> and <c>host/setQuery</c>.</summary>
public sealed record TextParams(string Text);

/// <summary>The answer to <c>host/clipboard/get</c>: the clipboard's text, or null when it holds none.</summary>
public sealed record ClipboardTextResult(string? Text);

/// <summary><c>host/open</c>: a URL, file or folder, opened under the same rules as an <c>open</c> action.</summary>
public sealed record OpenParams(string Target);

/// <summary><c>host/launch</c>: a program to start.</summary>
public sealed record LaunchParams(string Command, IReadOnlyList<string>? Args, string? WorkingDirectory);

/// <summary><c>host/notify</c>: a notification shown by Ignis.</summary>
public sealed record NotifyParams(string Title, string Message);

/// <summary>
/// The answer to <c>host/settings/get</c>: the plugin's settings (stored or default) and its stored secrets.
/// </summary>
public sealed record PluginSettingsValues(
    IReadOnlyDictionary<string, JsonElement> Values,
    IReadOnlyDictionary<string, string> Secrets);

/// <summary><c>host/secrets/set</c>: stores a secret, or deletes it when <paramref name="Value"/> is null.</summary>
public sealed record SecretSetParams(string Key, string? Value);

/// <summary>Host to plugin, a notification: the plugin's settings changed. It never carries secrets.</summary>
public sealed record SettingsChangedParams(IReadOnlyDictionary<string, JsonElement> Values);
