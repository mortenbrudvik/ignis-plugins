using Ignis.Plugins.Protocol;

namespace Ignis.Plugins.Sdk;

/// <summary>
/// Runs a plugin: speaks the protocol with Ignis over stdin and stdout and hands the plugin its queries.
/// A plugin is any object implementing <see cref="IQueryHandler"/>, <see cref="IFallbackHandler"/>, <see cref="IItemSource"/>, <see cref="IActionHandler"/> and/or
/// <see cref="IPluginStartup"/>; if it is <see cref="IAsyncDisposable"/> or <see cref="IDisposable"/> it is
/// disposed when Ignis shuts it down or the connection ends.
/// </summary>
public static class PluginHost
{
    // After the answer to initialize/shutdown is handed to the connection, the loop is stopped a moment
    // later so the answer is written first.
    private static readonly TimeSpan StopDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Runs <paramref name="plugin"/> on the process's stdin and stdout and returns after answering
    /// <c>shutdown</c>, or when stdin ends. Stdout belongs to the protocol, so <see cref="Console.Out"/> is
    /// redirected to stderr: a stray <c>Console.WriteLine</c> then cannot corrupt a message.
    /// </summary>
    public static Task RunAsync(object plugin, CancellationToken ct = default)
    {
        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);
        return RunOverStreamsAsync(plugin, input, output, ct);
    }

    /// <summary>
    /// Runs <paramref name="plugin"/> over the given streams instead of standard input and output, for tests or a
    /// host of one's own. <paramref name="input"/> is what Ignis writes and <paramref name="output"/> what the plugin
    /// answers with; the streams belong to the caller. The task ends when the input ends, when <c>shutdown</c> is
    /// answered, or when <paramref name="ct"/> is cancelled.
    /// </summary>
    public static Task RunOverStreamsAsync(object plugin, Stream input, Stream output, CancellationToken ct = default) =>
        RunAsync(plugin, input, output, TimeProvider.System, ct);

    internal static async Task RunAsync(object plugin, Stream input, Stream output, TimeProvider time, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        await using var connection = new JsonRpcConnection(input, output);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var session = new Session(plugin, connection, time, stop);
        try
        {
            session.Register();
            // A read on the process's stdin does not stop when cancelled, so once stopped we do not wait for
            // the read loop either: the read still pending ends with the process.
            await connection.RunAsync(stop.Token).WaitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stopped (shutdown, no common protocol, or the caller's token).
        }
        finally
        {
            await session.EndAsync().ConfigureAwait(false);
        }
    }

    private sealed class Session(object plugin, JsonRpcConnection connection, TimeProvider time, CancellationTokenSource stop)
    {
        private readonly IPluginLogger _logger = new ConnectionLogger(connection);
        private readonly QueryStreamer _streamer = new(connection, new ConnectionLogger(connection), time);
        private readonly PluginItems _items = new(connection, new ConnectionLogger(connection));
        private readonly PluginHostServices _host = new(connection, time);
        private readonly PluginSettings _settings = new();
        // One settings read at a time, the first one (during initialize) under the same gate. Each settings/changed is
        // handled on its own task, so the refreshes do not run in the order the changes arrived; each one reads the
        // latest settings from Ignis, though, so the last read to run has the newest.
        private readonly SemaphoreSlim _settingsRefresh = new(1, 1);
        private volatile PluginSecrets? _secrets;
        private int _initializing;
        private volatile bool _initialized;
        private int _disposed;

        public void Register()
        {
            connection.OnRequest(
                ProtocolInfo.Initialize,
                ProtocolJsonContext.Default.InitializeParams,
                ProtocolJsonContext.Default.InitializeResult,
                InitializeAsync);

            connection.OnRequest(
                ProtocolInfo.Shutdown,
                ProtocolJsonContext.Default.EmptyParams,
                ProtocolJsonContext.Default.EmptyResult,
                ShutdownAsync);

            connection.OnNotification(
                ProtocolInfo.QueryCancel,
                ProtocolJsonContext.Default.QueryCancelParams,
                p =>
                {
                    _streamer.Cancel(p.QueryId);
                    return Task.CompletedTask;
                });

            // Only a plugin with a startup is given its settings (through its context).
            if (plugin is IPluginStartup)
            {
                connection.OnNotification(
                    ProtocolInfo.SettingsChanged,
                    ProtocolJsonContext.Default.SettingsChangedParams,
                    p =>
                    {
                        // A notification handler must not wait for an answer from Ignis, so the settings are asked
                        // for again in the background.
                        _ = Task.Run(() => RefreshSettingsAsync(p));
                        return Task.CompletedTask;
                    });
            }

            // Left unregistered without a handler, so the connection answers MethodNotFound by itself.
            if (plugin is IQueryHandler or IFallbackHandler)
            {
                connection.OnRequest(
                    ProtocolInfo.Query,
                    ProtocolJsonContext.Default.QueryParams,
                    ProtocolJsonContext.Default.QueryResult,
                    (p, ct) =>
                    {
                        EnsureInitialized();
                        return AnswerQueryAsync(p, ct);
                    });
            }

            if (plugin is IItemSource items)
            {
                connection.OnRequest(
                    ProtocolInfo.ItemsLoad,
                    ProtocolJsonContext.Default.ItemsLoadParams,
                    ProtocolJsonContext.Default.ItemsLoadResult,
                    (p, ct) =>
                    {
                        EnsureInitialized();
                        return LoadItemsAsync(items, p, ct);
                    });
            }

            if (plugin is IActionHandler actions)
            {
                connection.OnRequest(
                    ProtocolInfo.InvokeAction,
                    ProtocolJsonContext.Default.InvokeActionParams,
                    ProtocolJsonContext.Default.InvokeActionResult,
                    async (p, ct) =>
                    {
                        EnsureInitialized();
                        var outcome = await actions.InvokeAsync(new PluginActionRequest(p.ResultId, p.ActionId), ct).ConfigureAwait(false);
                        return new InvokeActionResult(outcome.KeepOpen ? "keepOpen" : "hide", outcome.SetQuery);
                    });
            }
        }

        /// <summary>
        /// A fallback query goes to the plugin's <see cref="IFallbackHandler"/> when it has one, and to its
        /// <see cref="IQueryHandler"/> otherwise. A plugin with only a fallback handler has nothing to say to other queries.
        /// </summary>
        private Task<QueryResult> AnswerQueryAsync(QueryParams p, CancellationToken ct)
        {
            if (p.Reason == "fallback" && plugin is IFallbackHandler fallback)
                return _streamer.RunAsync(fallback.FallbackAsync, p, ct);
            if (plugin is IQueryHandler queries)
                return _streamer.RunAsync(queries.QueryAsync, p, ct);
            return Task.FromResult(new QueryResult([], true));
        }

        public async Task EndAsync()
        {
            _streamer.CancelAll();
            await DisposePluginAsync().ConfigureAwait(false);
        }

        private void EnsureInitialized()
        {
            if (!_initialized)
                throw new JsonRpcException(ProtocolInfo.InvalidParams, "not initialized");
        }

        /// <summary>
        /// Answers a load with its first page. A load of several pages is completed with <c>items/changed</c>
        /// after the answer (as <see cref="QueryStreamer"/> does for results), the last page carrying the sync token.
        /// </summary>
        private async Task<ItemsLoadResult> LoadItemsAsync(IItemSource source, ItemsLoadParams p, CancellationToken ct)
        {
            var load = await source.LoadAsync(new ItemLoadRequest(p.SyncToken), ct).ConfigureAwait(false);
            var pages = _items.ToPages(load.Items);
            var mode = load.Mode == ItemLoadMode.Delta ? "delta" : "reset";
            if (pages.Count <= 1)
                return new ItemsLoadResult(mode, pages.Count == 0 ? [] : pages[0], true, load.SyncToken);

            _ = SendLaterPagesAsync(pages, load.SyncToken, stop.Token);
            return new ItemsLoadResult(mode, pages[0], false, null);
        }

        private async Task SendLaterPagesAsync(List<IReadOnlyList<ItemDto>> pages, string? syncToken, CancellationToken ct)
        {
            try
            {
                // The answer to the load is written first.
                await Task.Delay(QueryStreamer.UpdateInterval, time, ct).ConfigureAwait(false);
                for (var i = 1; i < pages.Count; i++)
                {
                    var last = i == pages.Count - 1;
                    await _items.SendAsync(
                        new ItemsChangedParams(pages[i], null, last ? true : null, last ? syncToken : null),
                        ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Stopped, or the launcher is gone: nobody is waiting for more.
            }
            catch (Exception ex)
            {
                _logger.Error("Sending the rest of the items failed.", ex);
            }
        }

        private async Task<InitializeResult> InitializeAsync(InitializeParams p, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _initializing, 1) != 0)
                throw new JsonRpcException(ProtocolInfo.InvalidParams, "already initialized");

            var common = p.ProtocolVersions.Where(ProtocolInfo.SupportedVersions.Contains).ToList();
            if (common.Count == 0)
            {
                StopSoon();
                throw new JsonRpcException(
                    ProtocolInfo.UnsupportedProtocol,
                    $"Ignis speaks protocol version(s) [{string.Join(", ", p.ProtocolVersions)}]; " +
                    $"this plugin speaks [{string.Join(", ", ProtocolInfo.SupportedVersions)}].");
            }

            if (plugin is IPluginStartup startup)
            {
                _secrets = new PluginSecrets(_host);
                await LoadSettingsAsync(ct).ConfigureAwait(false);
                var context = new PluginContext(
                    _logger, p.DataDirectory, p.IgnisVersion, p.Culture, p.Theme, _items, _host, _settings, _secrets);
                await startup.StartAsync(context, ct).ConfigureAwait(false);
            }

            _initialized = true;
            return new InitializeResult(common.Max(), new PluginCapabilities(plugin is IQueryHandler, plugin is IItemSource, plugin is IFallbackHandler));
        }

        /// <summary>
        /// Reads the plugin's settings and secrets from Ignis. One that can't (an older Ignis answers MethodNotFound)
        /// leaves them empty. Under the same lock as <see cref="RefreshSettingsAsync"/>: a <c>settings/changed</c> that
        /// arrives meanwhile asks again after this read, so this older answer never overwrites the newer one.
        /// </summary>
        private async Task LoadSettingsAsync(CancellationToken ct)
        {
            await _settingsRefresh.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await FetchSettingsAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.Warn("Could not read the plugin's settings from Ignis; they are empty.", ex);
            }
            finally
            {
                _settingsRefresh.Release();
            }
        }

        private async Task FetchSettingsAsync(CancellationToken ct)
        {
            // A secret the plugin sets while this is under way may be missing from the answer: Replace puts it back.
            var secrets = _secrets!;
            var readSince = secrets.Version;
            var answer = await _host.RequestAsync(
                ProtocolInfo.HostSettingsGet,
                new EmptyParams(),
                ProtocolJsonContext.Default.EmptyParams,
                ProtocolJsonContext.Default.PluginSettingsValues,
                ct).ConfigureAwait(false);
            _settings.Replace(answer.Values);
            secrets.Replace(answer.Secrets, readSince);
        }

        /// <summary>
        /// Takes in changed settings: asks Ignis for them (and the secrets) again, or, failing that, takes the
        /// notification's values. Then raises <see cref="PluginSettings.Changed"/>.
        /// </summary>
        private async Task RefreshSettingsAsync(SettingsChangedParams p)
        {
            try
            {
                await _settingsRefresh.WaitAsync(stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return; // stopped
            }

            try
            {
                // Before initialize there is nobody to tell.
                if (_secrets is null)
                    return;

                try
                {
                    await FetchSettingsAsync(stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    _logger.Warn("Could not read the changed settings from Ignis; using the values it sent.", ex);
                    _settings.Replace(p.Values);
                }

                if (!stop.IsCancellationRequested)
                    _settings.RaiseChanged(_logger);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // Stopped while asking.
            }
            finally
            {
                _settingsRefresh.Release();
            }
        }

        private async Task<EmptyResult> ShutdownAsync(EmptyParams p, CancellationToken ct)
        {
            await EndAsync().ConfigureAwait(false);
            StopSoon();
            return new EmptyResult();
        }

        /// <summary>Stops the connection a moment from now, once the answer being returned has been written.</summary>
        private void StopSoon() =>
            _ = Task.Delay(StopDelay, time).ContinueWith(
                _ =>
                {
                    try
                    {
                        stop.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The connection already ended (the input closed first).
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

        private async Task DisposePluginAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                if (plugin is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else if (plugin is IDisposable disposable)
                    disposable.Dispose();
            }
            catch (Exception ex)
            {
                _logger.Error("Disposing the plugin failed.", ex);
            }
        }
    }
}
