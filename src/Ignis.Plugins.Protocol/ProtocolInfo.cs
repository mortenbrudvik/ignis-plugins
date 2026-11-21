namespace Ignis.Plugins.Protocol;

/// <summary>Constants of the plugin wire protocol: versions, limits, error codes and method names.</summary>
public static class ProtocolInfo
{
    /// <summary>The protocol versions this build of the library speaks.</summary>
    public static IReadOnlyList<int> SupportedVersions { get; } = [1];

    /// <summary>The longest single message (one line, without its newline) either side accepts.</summary>
    public const int MaxMessageBytes = 4 * 1024 * 1024;

    // JSON-RPC 2.0 error codes

    /// <summary>The other end has no handler for the method: it does not offer it.</summary>
    public const int MethodNotFound = -32601;

    /// <summary>
    /// The params could not be read, or the request was refused as it was made: a value that is not valid (such as a
    /// target Ignis will not open), or a request out of turn (such as a query before <c>initialize</c>).
    /// </summary>
    public const int InvalidParams = -32602;

    /// <summary>The handler failed, or its answer could not be read.</summary>
    public const int InternalError = -32603;

    // LSP-style and Ignis-specific error codes

    /// <summary>The handler stopped because it was cancelled (usually by a <c>$/cancelRequest</c>) before it answered.</summary>
    public const int RequestCancelled = -32800;

    /// <summary>The answer to <c>initialize</c> when the two ends have no protocol version in common.</summary>
    public const int UnsupportedProtocol = -32001;

    /// <summary>A host service the plugin's manifest does not ask permission for.</summary>
    public const int PermissionDenied = -32002;

    /// <summary>The plugin asked for a host service too often; it can try again a moment later.</summary>
    public const int RateLimited = -32003;

    /// <summary>The host service can't be done now (e.g. <c>setQuery</c> while the launcher is hidden).</summary>
    public const int NotAvailable = -32004;

    // Method names

    /// <summary>Host to plugin, the first request: <see cref="InitializeParams"/>, answered with <see cref="InitializeResult"/>.</summary>
    public const string Initialize = "initialize";

    /// <summary>Host to plugin: a search, <see cref="QueryParams"/>, answered with <see cref="QueryResult"/>.</summary>
    public const string Query = "query";

    /// <summary>Host to plugin: the user picked an action, <see cref="InvokeActionParams"/>, answered with <see cref="InvokeActionResult"/>.</summary>
    public const string InvokeAction = "invokeAction";

    /// <summary>Host to plugin: stop, <see cref="EmptyParams"/>, answered with <see cref="EmptyResult"/>; the plugin then exits.</summary>
    public const string Shutdown = "shutdown";

    /// <summary>Host to plugin, a notification: stop a query that is still streaming, <see cref="QueryCancelParams"/>.</summary>
    public const string QueryCancel = "query/cancel";

    /// <summary>Plugin to host, a notification: more results for a query, <see cref="ResultsUpdateParams"/>.</summary>
    public const string ResultsUpdate = "results/update";

    /// <summary>Host to plugin: send the items, <see cref="ItemsLoadParams"/>, answered with <see cref="ItemsLoadResult"/>.</summary>
    public const string ItemsLoad = "items/load";

    /// <summary>Plugin to host, a notification: items changed, <see cref="ItemsChangedParams"/>.</summary>
    public const string ItemsChanged = "items/changed";

    /// <summary>Plugin to host, a notification: a line for the plugin's log, <see cref="LogParams"/>.</summary>
    public const string Log = "log";

    /// <summary>Either side, a notification: stop working on an earlier request, <see cref="CancelParams"/>.</summary>
    public const string CancelRequest = "$/cancelRequest";

    // Host services: plugin to host requests

    /// <summary>Puts text on the clipboard: <see cref="TextParams"/>, answered with <see cref="EmptyResult"/>.</summary>
    public const string HostClipboardSet = "host/clipboard/set";

    /// <summary>Reads the clipboard's text: <see cref="EmptyParams"/>, answered with <see cref="ClipboardTextResult"/>.</summary>
    public const string HostClipboardGet = "host/clipboard/get";

    /// <summary>Opens a URL, file or folder: <see cref="OpenParams"/>, answered with <see cref="EmptyResult"/>.</summary>
    public const string HostOpen = "host/open";

    /// <summary>Starts a program: <see cref="LaunchParams"/>, answered with <see cref="EmptyResult"/>.</summary>
    public const string HostLaunch = "host/launch";

    /// <summary>Shows a notification from Ignis: <see cref="NotifyParams"/>, answered with <see cref="EmptyResult"/>.</summary>
    public const string HostNotify = "host/notify";

    /// <summary>
    /// Hides Ignis and pastes text into the window the user came from: <see cref="TextParams"/>, answered with
    /// <see cref="EmptyResult"/>.
    /// </summary>
    public const string HostPaste = "host/paste";

    /// <summary>Replaces the search text: <see cref="TextParams"/>, answered with <see cref="EmptyResult"/>.</summary>
    public const string HostSetQuery = "host/setQuery";

    /// <summary>
    /// Reads the plugin's settings and secrets: <see cref="EmptyParams"/>, answered with
    /// <see cref="PluginSettingsValues"/>.
    /// </summary>
    public const string HostSettingsGet = "host/settings/get";

    /// <summary>Stores or deletes a secret: <see cref="SecretSetParams"/>, answered with <see cref="EmptyResult"/>.</summary>
    public const string HostSecretsSet = "host/secrets/set";

    /// <summary>
    /// Lets the plugin's process bring a window of its own to the front: <see cref="EmptyParams"/>, answered with
    /// <see cref="EmptyResult"/>.
    /// </summary>
    public const string HostAllowForeground = "host/allowForeground";

    /// <summary>Host to plugin, a notification: the user changed the plugin's settings.</summary>
    public const string SettingsChanged = "settings/changed";
}
