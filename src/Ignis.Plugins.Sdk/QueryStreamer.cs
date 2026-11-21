using System.Collections.Concurrent;
using System.Threading.Channels;
using Ignis.Plugins.Protocol;

namespace Ignis.Plugins.Sdk;

/// <summary>
/// Runs one plugin query the way the SDK promises: the answer to <c>query</c> waits up to
/// <see cref="FirstAnswerWindow"/> for the enumeration to finish. If it does, that answer carries every
/// result with <c>done: true</c>. If not, it carries the results so far with <c>done: false</c>, and the
/// rest follows as <c>results/update</c> at most every <see cref="UpdateInterval"/>, the last one with
/// <c>done: true</c>. The answer, like each update, holds at most one page (<see cref="MessagePager.PageBytes"/>):
/// results that do not fit in it are sent as updates, so the answer then has <c>done: false</c> even when the
/// enumeration has finished.
/// </summary>
internal sealed class QueryStreamer(JsonRpcConnection connection, IPluginLogger logger, TimeProvider time)
{
    public static readonly TimeSpan FirstAnswerWindow = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(50);

    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _streaming = new();

    /// <summary>Cancels every query still running (the plugin is shutting down).</summary>
    public void CancelAll() => SafeCancel(_lifetime);

    /// <summary>
    /// Runs <paramref name="source"/> (the plugin's query or fallback method) for <paramref name="query"/>.
    /// <paramref name="requestCt"/> is the request's token: it ends the query only while the answer is still
    /// being waited for. Once the answer is out, the connection no longer delivers a cancel for the request,
    /// so a streaming query is ended by <see cref="Cancel"/> (the host's <c>query/cancel</c>).
    /// </summary>
    public async Task<QueryResult> RunAsync(
        Func<PluginQuery, CancellationToken, IAsyncEnumerable<PluginResult>> source,
        QueryParams query, CancellationToken requestCt)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var run = new Run();
        var pluginQuery = new PluginQuery(query.Text, query.Keyword, query.Reason);
        var pump = Task.Run(() => PumpAsync(run, source, pluginQuery, cts.Token));

        var streaming = false;
        try
        {
            using (requestCt.Register(() => SafeCancel(cts)))
            using (var window = CancellationTokenSource.CreateLinkedTokenSource(requestCt))
            {
                await Task.WhenAny(pump, Task.Delay(FirstAnswerWindow, time, window.Token)).ConfigureAwait(false);
                await window.CancelAsync().ConfigureAwait(false); // the timer is not needed any more
            }

            requestCt.ThrowIfCancellationRequested();

            var finished = run.IsDone; // read first: everything yielded before it is then in the channel
            if (finished)
            {
                if (run.Error is { } error)
                    throw new JsonRpcException(ProtocolInfo.InternalError, "The query failed: " + error.Message);
                cts.Token.ThrowIfCancellationRequested(); // the plugin is shutting down
            }

            // The answer is one page at most, like every update: what does not fit follows as updates.
            var (answer, rest) = FirstPage(Drain(run.Reader));
            if (finished && rest.Count == 0)
                return new QueryResult(answer, true);

            streaming = true;
            _streaming[query.QueryId] = cts;
            _ = UpdateLoopAsync(run, query.QueryId, cts, rest);
            return new QueryResult(answer, false);
        }
        finally
        {
            if (!streaming)
            {
                // Done, failed or cancelled: nothing keeps running except, at most, a plugin that ignores the cancel.
                SafeCancel(cts);
                cts.Dispose();
            }
        }
    }

    /// <summary>
    /// Stops the query <paramref name="queryId"/> that was answered with <c>done: false</c> and sends nothing
    /// more for it. A query that is unknown or already finished is ignored.
    /// </summary>
    public void Cancel(string queryId)
    {
        if (!_streaming.TryRemove(queryId, out var cts))
            return;

        SafeCancel(cts);
    }

    /// <summary>
    /// Cancels, running the plugin's own cancel callbacks. One that throws (a common bug, such as
    /// <c>ct.Register(() => tcs.SetCanceled())</c> on a task already completed) is logged and goes no further:
    /// it must not break the connection or a shutdown.
    /// </summary>
    private void SafeCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It finished just now.
        }
        catch (AggregateException ex)
        {
            logger.Warn("A cancellation callback of the plugin threw.", ex);
        }
    }

    private async Task PumpAsync(Run run, Func<PluginQuery, CancellationToken, IAsyncEnumerable<PluginResult>> source, PluginQuery query, CancellationToken ct)
    {
        try
        {
            await foreach (var result in source(query, ct).WithCancellation(ct).ConfigureAwait(false))
                run.Writer.TryWrite(result.ToDto());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Superseded, cancelled or shut down: the results are not wanted any more.
        }
        catch (Exception ex)
        {
            run.Error = ex;
            logger.Error("A query failed.", ex);
        }
        finally
        {
            run.IsDone = true; // before the channel completes, so a reader woken by that sees it
            run.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Sends what is yielded after the answer. <paramref name="carried"/> is what the answer had no room for:
    /// it goes out first, in the first batch.
    /// </summary>
    private async Task UpdateLoopAsync(Run run, string queryId, CancellationTokenSource cts, List<ResultDto> carried)
    {
        var ct = cts.Token;
        try
        {
            // The first update also waits: the answer to the query is written first.
            await Task.Delay(UpdateInterval, time, ct).ConfigureAwait(false);
            while (true)
            {
                var finished = run.IsDone; // read first: everything yielded before it is then in the channel
                var batch = Drain(run.Reader, carried);
                carried = [];
                if (batch.Count == 0 && !finished)
                {
                    await run.Reader.WaitToReadAsync(ct).ConfigureAwait(false);
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                await SendBatchAsync(queryId, batch, finished, ct).ConfigureAwait(false);
                if (finished)
                    return;

                await Task.Delay(UpdateInterval, time, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Cancelled, or the launcher is gone: nobody is waiting for more.
        }
        catch (Exception ex)
        {
            logger.Error("Sending the rest of a query's results failed.", ex);
        }
        finally
        {
            _streaming.TryRemove(new KeyValuePair<string, CancellationTokenSource>(queryId, cts));
            cts.Dispose();
        }
    }

    /// <summary>
    /// Sends a batch as one <c>results/update</c>, or as several when it is over <see cref="MessagePager.PageBytes"/>;
    /// <paramref name="done"/> goes with the last. A result too large to send alone is logged and left out.
    /// </summary>
    private async Task SendBatchAsync(string queryId, List<ResultDto> batch, bool done, CancellationToken ct)
    {
        var pages = Paginate(batch);

        if (pages.Count == 0)
        {
            // Nothing (left) to send, but the query still has to be told it is over.
            if (done)
                await SendUpdateAsync(queryId, [], true, ct).ConfigureAwait(false);
            return;
        }

        for (var i = 0; i < pages.Count; i++)
            await SendUpdateAsync(queryId, pages[i], done && i == pages.Count - 1, ct).ConfigureAwait(false);
    }

    private Task SendUpdateAsync(string queryId, IReadOnlyList<ResultDto> results, bool done, CancellationToken ct) =>
        connection.NotifyAsync(
            ProtocolInfo.ResultsUpdate,
            new ResultsUpdateParams(queryId, results, null, done),
            ProtocolJsonContext.Default.ResultsUpdateParams,
            ct);

    /// <summary>
    /// Splits the results ready for the answer into its one page and the rest. A result too large to send alone
    /// is logged and left out.
    /// </summary>
    private (List<ResultDto> Answer, List<ResultDto> Overflow) FirstPage(List<ResultDto> results)
    {
        var pages = Paginate(results);
        if (pages.Count == 0)
            return ([], []);

        return ([.. pages[0]], pages.Skip(1).SelectMany(page => page).ToList());
    }

    /// <summary>Pages of at most <see cref="MessagePager.PageBytes"/>; a result too large to send alone is logged and left out.</summary>
    private List<IReadOnlyList<ResultDto>> Paginate(List<ResultDto> results) =>
        MessagePager.Pages(
            results,
            ProtocolJsonContext.Default.ResultDto,
            result => logger.Error($"Result '{result.Id}' is too large to send (over {MessagePager.PageBytes} bytes) and was left out.")).ToList();

    /// <summary>
    /// Takes what has been yielded so far, after <paramref name="carried"/> (results taken earlier and not sent yet).
    /// A result yielded again with the same id replaces the earlier one.
    /// </summary>
    private static List<ResultDto> Drain(ChannelReader<ResultDto> reader, List<ResultDto>? carried = null)
    {
        var batch = new List<ResultDto>();
        var positions = new Dictionary<string, int>();
        foreach (var result in carried ?? [])
            Add(result);
        while (reader.TryRead(out var result))
            Add(result);

        return batch;

        void Add(ResultDto result)
        {
            if (positions.TryGetValue(result.Id, out var index))
            {
                batch[index] = result;
            }
            else
            {
                positions[result.Id] = batch.Count;
                batch.Add(result);
            }
        }
    }

    private sealed class Run
    {
        private readonly Channel<ResultDto> _results = Channel.CreateUnbounded<ResultDto>(
            new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });

        public ChannelReader<ResultDto> Reader => _results.Reader;
        public ChannelWriter<ResultDto> Writer => _results.Writer;

        /// <summary>The enumeration has ended (finished, failed or been cancelled).</summary>
        public volatile bool IsDone;

        public Exception? Error;
    }
}
