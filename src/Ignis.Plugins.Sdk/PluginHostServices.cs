using System.Text.Json.Serialization.Metadata;
using Ignis.Plugins.Protocol;

namespace Ignis.Plugins.Sdk;

/// <summary>
/// What a plugin can ask Ignis to do for it: use the clipboard, open or start something, show a notification, paste
/// into the window the user came from, set the search text. Most need a permission in the plugin's manifest. Reached
/// through <see cref="PluginContext.Host"/>.
/// </summary>
/// <remarks>
/// Each request waits at most 10 seconds for Ignis's answer, then throws <see cref="TimeoutException"/>. A refusal
/// (no permission, too many requests, not possible right now, or an Ignis that doesn't offer it) throws
/// <see cref="PluginHostException"/> with the reason's code. So does a request too large to send (over 4 MB once
/// written as JSON), with <see cref="ProtocolInfo.InvalidParams"/>; nothing of it is sent.
/// </remarks>
public sealed class PluginHostServices
{
    /// <summary>How long a request waits for Ignis's answer.</summary>
    internal static readonly TimeSpan RequestTimeLimit = TimeSpan.FromSeconds(10);

    private static ProtocolJsonContext Json => ProtocolJsonContext.Default;

    private readonly JsonRpcConnection _connection;
    private readonly TimeProvider _time;

    internal PluginHostServices(JsonRpcConnection connection, TimeProvider time)
    {
        _connection = connection;
        _time = time;
    }

    /// <summary>Puts <paramref name="text"/> on the clipboard. Needs the <c>clipboard</c> permission.</summary>
    public Task SetClipboardTextAsync(string text, CancellationToken ct = default) =>
        RequestAsync(ProtocolInfo.HostClipboardSet, new TextParams(text), Json.TextParams, Json.EmptyResult, ct);

    /// <summary>The clipboard's text, or null when it holds none. Needs the <c>clipboard</c> permission.</summary>
    public async Task<string?> GetClipboardTextAsync(CancellationToken ct = default) =>
        (await RequestAsync(ProtocolInfo.HostClipboardGet, new EmptyParams(), Json.EmptyParams, Json.ClipboardTextResult, ct)
            .ConfigureAwait(false)).Text;

    /// <summary>Opens a URL, file or folder, under the same rules as an open action.</summary>
    public Task OpenAsync(string target, CancellationToken ct = default) =>
        RequestAsync(ProtocolInfo.HostOpen, new OpenParams(target), Json.OpenParams, Json.EmptyResult, ct);

    /// <summary>Starts a program. Needs the <c>launch</c> permission.</summary>
    public Task LaunchAsync(string command, IReadOnlyList<string>? args = null, string? workingDirectory = null, CancellationToken ct = default) =>
        RequestAsync(ProtocolInfo.HostLaunch, new LaunchParams(command, args, workingDirectory), Json.LaunchParams, Json.EmptyResult, ct);

    /// <summary>Shows a notification from Ignis. Needs the <c>notifications</c> permission.</summary>
    public Task NotifyAsync(string title, string message, CancellationToken ct = default) =>
        RequestAsync(ProtocolInfo.HostNotify, new NotifyParams(title, message), Json.NotifyParams, Json.EmptyResult, ct);

    /// <summary>Hides Ignis and pastes <paramref name="text"/> into the window the user came from. Needs the <c>paste</c> permission.</summary>
    public Task PasteAsync(string text, CancellationToken ct = default) =>
        RequestAsync(ProtocolInfo.HostPaste, new TextParams(text), Json.TextParams, Json.EmptyResult, ct);

    /// <summary>Replaces the search text, while the launcher is shown.</summary>
    public Task SetQueryAsync(string text, CancellationToken ct = default) =>
        RequestAsync(ProtocolInfo.HostSetQuery, new TextParams(text), Json.TextParams, Json.EmptyResult, ct);

    /// <summary>Lets the plugin's process bring a window of its own to the front. Needs the <c>windows</c> permission.</summary>
    public Task AllowForegroundAsync(CancellationToken ct = default) =>
        RequestAsync(ProtocolInfo.HostAllowForeground, new EmptyParams(), Json.EmptyParams, Json.EmptyResult, ct);

    /// <summary>Sends a request to Ignis, waiting at most <see cref="RequestTimeLimit"/> for the answer.</summary>
    internal async Task<TResult> RequestAsync<TParams, TResult>(
        string method,
        TParams p,
        JsonTypeInfo<TParams> pType,
        JsonTypeInfo<TResult> rType,
        CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(RequestTimeLimit, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            return await _connection.RequestAsync(method, p, pType, rType, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Ignis did not answer '{method}' within {RequestTimeLimit.TotalSeconds:0} seconds.");
        }
        catch (JsonRpcException ex)
        {
            throw new PluginHostException(ex.Code, ex.Message);
        }
        catch (MessageTooLargeException)
        {
            throw new PluginHostException(ProtocolInfo.InvalidParams, "The request is too large to send to Ignis.");
        }
    }
}

/// <summary>Ignis refused a request: <see cref="Code"/> says why (see <see cref="ProtocolInfo"/>, e.g. <c>PermissionDenied</c>).</summary>
public sealed class PluginHostException(int code, string message) : Exception(message)
{
    /// <summary>The protocol's error code, e.g. <see cref="ProtocolInfo.PermissionDenied"/>.</summary>
    public int Code { get; } = code;
}
