using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

namespace Ignis.Plugins.Protocol;

/// <summary>
/// JSON-RPC 2.0 over a pair of streams, one JSON message per line (stdin and stdout of a plugin process).
/// Both ends use the same class: each can send requests and notifications and register handlers.
/// </summary>
/// <remarks>
/// Request handlers run on the thread pool, so a slow handler does not stop the read loop; at most
/// <see cref="MaxRequestsInFlight"/> incoming requests are unanswered at once, and while that many are the read loop
/// waits. Notification handlers run one at a time in arrival order, because the order of <c>results/update</c>
/// matters; at most <see cref="NotificationQueueCapacity"/> wait for them, and while that many wait the read loop
/// waits too.
/// The connection does not own the streams: disposing it leaves them open.
/// </remarks>
public sealed class JsonRpcConnection : IAsyncDisposable
{
    /// <summary>
    /// The most notifications that wait for their handler. When that many wait, reading stops until the handler
    /// takes the next one, which holds back the other end once the pipe between them is full.
    /// </summary>
    public const int NotificationQueueCapacity = 256;

    /// <summary>
    /// The most incoming requests that are unanswered at once (their handler runs, or their answer waits to be
    /// written). When that many are, reading stops until one is answered, which holds back the other end once the
    /// pipe between them is full: a peer that sends requests and never reads the answers cannot make this end hold
    /// more and more of them.
    /// </summary>
    public const int MaxRequestsInFlight = 64;

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement;

    private readonly PipeReader _reader;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _requestSlots = new(MaxRequestsInFlight, MaxRequestsInFlight);

    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _incoming = new();
    private readonly ConcurrentDictionary<string, Func<JsonElement, CancellationToken, Task<byte[]>>> _requestHandlers = new();
    private readonly ConcurrentDictionary<string, Func<JsonElement, Task>> _notificationHandlers = new();
    private readonly Channel<(Func<JsonElement, Task> Handler, JsonElement Params)> _notifications =
        Channel.CreateBounded<(Func<JsonElement, Task>, JsonElement)>(new BoundedChannelOptions(NotificationQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });

    private long _nextId;
    private int _faulted;
    private int _readerCompleted;
    private int _runStarted;
    private volatile Exception? _closedBy;

    /// <summary>
    /// A connection that reads from <paramref name="input"/> and writes to <paramref name="output"/>. Nothing is read
    /// before <see cref="RunAsync"/>.
    /// </summary>
    /// <param name="input">What the other end writes: on the plugin's side its stdin, on the host's side the plugin's stdout.</param>
    /// <param name="output">Where this end writes: on the plugin's side its stdout, on the host's side the plugin's stdin.</param>
    public JsonRpcConnection(Stream input, Stream output)
    {
        _reader = PipeReader.Create(input, new StreamPipeReaderOptions(leaveOpen: true));
        _output = output;
    }

    /// <summary>
    /// Raised once when the other end breaks the protocol: a message over
    /// <see cref="ProtocolInfo.MaxMessageBytes"/> or a line that is not a JSON-RPC message. The read loop
    /// stops and outgoing requests still waiting fail. Not raised when the input simply ends.
    /// </summary>
    public event Action<Exception>? Faulted;

    /// <summary>
    /// The read loop. Completes when the input ends, on a fault, when <paramref name="ct"/> is cancelled
    /// or when the connection is disposed. Outgoing requests still waiting then fail, and handlers still
    /// running are cancelled.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _runStarted, 1) != 0)
            throw new InvalidOperationException("RunAsync can only be called once.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var notificationLoop = RunNotificationsAsync();
        try
        {
            await ReadLoopAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled or disposed: just stop reading.
        }
        catch (IOException)
        {
            // The input broke; to us that is the same as it ending.
        }
        catch (ChannelClosedException)
        {
            // Disposed while waiting for room in the notification queue: just stop reading.
        }
        finally
        {
            Close(new IOException("The connection to the other end was closed."));
            CompleteReader();
            _notifications.Writer.TryComplete();
            CancelLifetime(); // handlers still running have nobody to answer
            await notificationLoop.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends a request and waits for the answer. Cancelling <paramref name="ct"/> sends
    /// <c>$/cancelRequest</c> and throws <see cref="OperationCanceledException"/> at once; an answer that
    /// still arrives is dropped. An error answer throws <see cref="JsonRpcException"/>.
    /// </summary>
    public Task<TResult> RequestAsync<TParams, TResult>(
        string method,
        TParams p,
        JsonTypeInfo<TParams> pType,
        JsonTypeInfo<TResult> rType,
        CancellationToken ct) =>
        SendRequestAsync(method, p, pType, rType, ct, waitOutCancel: false);

    /// <summary>
    /// Sends a request and waits for the answer, even past a cancel: cancelling <paramref name="cancel"/> sends
    /// <c>$/cancelRequest</c> (once the request itself is out) but goes on waiting, so the task ends with whatever
    /// the other end answers (for a request it stopped, a <see cref="JsonRpcException"/> with
    /// <see cref="ProtocolInfo.RequestCancelled"/>) or fails when the connection closes. For a caller that must
    /// know whether the other end reacted to the cancel; it stops waiting simply by no longer awaiting the task.
    /// </summary>
    public Task<TResult> RequestUntilAnsweredAsync<TParams, TResult>(
        string method,
        TParams p,
        JsonTypeInfo<TParams> pType,
        JsonTypeInfo<TResult> rType,
        CancellationToken cancel) =>
        SendRequestAsync(method, p, pType, rType, cancel, waitOutCancel: true);

    private async Task<TResult> SendRequestAsync<TParams, TResult>(
        string method,
        TParams p,
        JsonTypeInfo<TParams> pType,
        JsonTypeInfo<TResult> rType,
        CancellationToken ct,
        bool waitOutCancel)
    {
        ct.ThrowIfCancellationRequested();

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        CancellationTokenRegistration registration = default;
        try
        {
            // The connection may have closed before the request was registered (and so missed the sweep).
            if (_closedBy is { } closed)
                throw closed;

            if (!waitOutCancel)
            {
                registration = ct.Register(() =>
                {
                    if (tcs.TrySetCanceled(ct))
                        _ = SendCancelAsync(id);
                });
            }

            // The write is not awaited ahead of the answer: if the other end stops draining its input the
            // write never finishes, and the caller must still be able to give up (cancel or time out).
            // Waiting out a cancel, the request is always written, so that the cancel has something to cancel.
            var write = WriteMessageAsync(writer =>
            {
                writer.WriteString("method", method);
                writer.WriteNumber("id", id);
                writer.WritePropertyName("params");
                writer.WriteRawValue(JsonSerializer.SerializeToUtf8Bytes(p, pType), skipInputValidation: true);
            }, waitOutCancel ? CancellationToken.None : ct);
            _ = write.ContinueWith(
                t => tcs.TrySetException(t.Exception!.InnerException!),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            if (waitOutCancel)
            {
                // The cancel follows the request out, never overtakes it.
                registration = ct.Register(() => _ = write.ContinueWith(
                    _ => tcs.Task.IsCompleted ? Task.CompletedTask : SendCancelAsync(id),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default));
            }

            var result = await tcs.Task.ConfigureAwait(false);
            if (result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                throw new JsonRpcException(ProtocolInfo.InternalError, $"The answer to '{method}' has no result.");
            try
            {
                return JsonSerializer.Deserialize(result, rType)
                    ?? throw new JsonRpcException(ProtocolInfo.InternalError, $"The answer to '{method}' was null.");
            }
            catch (JsonException ex)
            {
                throw new JsonRpcException(ProtocolInfo.InternalError, $"The answer to '{method}' could not be read: {ex.Message}");
            }
        }
        finally
        {
            registration.Dispose();
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Sends a notification: no id, no answer.</summary>
    /// <remarks>
    /// Cancelling <paramref name="ct"/> returns at once. A message already being written is not abandoned
    /// halfway (that would break the framing); it finishes in the background, and a failure there is not reported.
    /// </remarks>
    public Task NotifyAsync<TParams>(string method, TParams p, JsonTypeInfo<TParams> pType, CancellationToken ct = default)
    {
        var write = WriteMessageAsync(writer =>
        {
            writer.WriteString("method", method);
            writer.WritePropertyName("params");
            writer.WriteRawValue(JsonSerializer.SerializeToUtf8Bytes(p, pType), skipInputValidation: true);
        }, ct);
        return write.WaitAsync(ct);
    }

    /// <summary>
    /// Answers requests for <paramref name="method"/>. The handler's token is cancelled by an incoming
    /// <c>$/cancelRequest</c>; throwing <see cref="OperationCanceledException"/> answers
    /// <see cref="ProtocolInfo.RequestCancelled"/>, a <see cref="JsonRpcException"/> answers its own code
    /// and any other exception answers <see cref="ProtocolInfo.InternalError"/>.
    /// </summary>
    /// <remarks>
    /// Handlers run on the thread pool, several at once. At most <see cref="MaxRequestsInFlight"/> incoming requests
    /// (of all methods) are unanswered at a time: while that many are, the read loop waits until one of them is
    /// answered, so the other end's further messages (answers to this end's own requests too) wait in the pipe.
    /// </remarks>
    public void OnRequest<TParams, TResult>(
        string method,
        JsonTypeInfo<TParams> pType,
        JsonTypeInfo<TResult> rType,
        Func<TParams, CancellationToken, Task<TResult>> handler) =>
        _requestHandlers[method] = async (element, ct) =>
        {
            var p = ReadParams(element, pType);
            var result = await handler(p, ct).ConfigureAwait(false);
            return JsonSerializer.SerializeToUtf8Bytes(result, rType);
        };

    /// <summary>
    /// Takes notifications for <paramref name="method"/>, one at a time in the order they arrived.
    /// A handler that throws is ignored: a notification has nobody to tell.
    /// </summary>
    /// <remarks>
    /// A handler must never wait for an answer from the other side: while it runs, at most
    /// <see cref="NotificationQueueCapacity"/> further notifications are read, then reading stops. Answers are read by
    /// the same loop, so a handler waiting for one could wait for good.
    /// </remarks>
    public void OnNotification<TParams>(string method, JsonTypeInfo<TParams> pType, Func<TParams, Task> handler) =>
        _notificationHandlers[method] = element => handler(ReadParams(element, pType));

    /// <summary>
    /// Closes the connection: outgoing requests still waiting fail with <see cref="ObjectDisposedException"/>, handlers
    /// still running are cancelled and <see cref="RunAsync"/> ends. The streams are left open.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Close(new ObjectDisposedException(nameof(JsonRpcConnection)));
        CancelLifetime();
        _notifications.Writer.TryComplete();
        // RunAsync completes the reader itself; only when it never ran is it left to us.
        if (Volatile.Read(ref _runStarted) == 0)
            CompleteReader();
    }

    // ---- reading ---------------------------------------------------------------------------------

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        long scanned = 0; // bytes of the unfinished line already searched for a newline
        while (true)
        {
            var result = await _reader.ReadAsync(ct).ConfigureAwait(false);
            var buffer = result.Buffer;
            var position = buffer.Start;
            var keepGoing = true;

            while (keepGoing)
            {
                var remaining = buffer.Slice(position);
                var newline = (scanned > 0 ? remaining.Slice(scanned) : remaining).PositionOf((byte)'\n');
                if (newline is null)
                {
                    scanned = remaining.Length;
                    if (remaining.Length > ProtocolInfo.MaxMessageBytes)
                    {
                        Fault(new InvalidDataException(
                            $"A message is longer than the {ProtocolInfo.MaxMessageBytes} bytes allowed."));
                        keepGoing = false;
                    }
                    break;
                }

                var line = buffer.Slice(position, newline.Value);
                position = buffer.GetPosition(1, newline.Value);
                scanned = 0;
                keepGoing = await HandleLineAsync(line, ct).ConfigureAwait(false);
            }

            if (keepGoing && result.IsCompleted)
            {
                // The input ended without a final newline: still read what is there.
                var rest = buffer.Slice(position);
                if (rest.Length > 0 && rest.Length <= ProtocolInfo.MaxMessageBytes)
                    await HandleLineAsync(rest, ct).ConfigureAwait(false);
                position = buffer.End;
                keepGoing = false;
            }

            _reader.AdvanceTo(keepGoing ? position : buffer.End, buffer.End);
            if (!keepGoing)
                return;
        }
    }

    /// <returns>false when the line broke the protocol and the connection faulted.</returns>
    /// <remarks>
    /// Completes at once, unless the line is a notification and the queue for its handler is full: then it waits for
    /// room, and with it the read loop. Answers and <c>$/cancelRequest</c> are always handled here and now.
    /// </remarks>
    private async ValueTask<bool> HandleLineAsync(ReadOnlySequence<byte> line, CancellationToken ct)
    {
        if (line.Length > 0 && line.Slice(line.Length - 1).FirstSpan[0] == (byte)'\r')
            line = line.Slice(0, line.Length - 1);
        if (line.Length == 0)
            return true;
        if (line.Length > ProtocolInfo.MaxMessageBytes)
        {
            Fault(new InvalidDataException($"A message is longer than the {ProtocolInfo.MaxMessageBytes} bytes allowed."));
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            Fault(new InvalidDataException("A line is not JSON: " + ex.Message, ex));
            return false;
        }

        try
        {
            using (document)
                if (await DispatchAsync(document.RootElement, ct).ConfigureAwait(false))
                    return true;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ChannelClosedException))
        {
            // Valid JSON of a shape the code did not expect: the peer's mistake, not ours to throw from the read loop.
            Fault(new InvalidDataException("A line is not a valid JSON-RPC 2.0 message: " + ex.Message, ex));
            return false;
        }

        Fault(new InvalidDataException("A line is not a JSON-RPC 2.0 message."));
        return false;
    }

    /// <returns>false when the message is not a JSON-RPC 2.0 request, notification or response.</returns>
    private async ValueTask<bool> DispatchAsync(JsonElement root, CancellationToken ct)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("jsonrpc", out var version)
            || version.ValueKind != JsonValueKind.String
            || version.GetString() != "2.0")
            return false;

        var hasId = root.TryGetProperty("id", out var id);
        if (root.TryGetProperty("method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String)
        {
            var method = methodElement.GetString()!;
            var parameters = root.TryGetProperty("params", out var p) ? p.Clone() : EmptyObject;
            if (!hasId)
            {
                await DispatchNotificationAsync(method, parameters, ct).ConfigureAwait(false);
                return true;
            }

            if (id.ValueKind is JsonValueKind.Number or JsonValueKind.String)
            {
                await DispatchRequestAsync(method, id.Clone(), parameters, ct).ConfigureAwait(false);
                return true;
            }
        }
        else if (hasId)
        {
            var hasError = root.TryGetProperty("error", out var error);
            var hasResult = root.TryGetProperty("result", out var result);
            if (hasError || hasResult)
            {
                DispatchResponse(id, hasError ? error : default, hasResult ? result : default);
                return true;
            }
        }

        return false;
    }

    private void DispatchResponse(JsonElement id, JsonElement error, JsonElement result)
    {
        // An answer to a request that was cancelled (so it is no longer pending) lands here too, and is dropped.
        if (id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var key) || !_pending.TryRemove(key, out var tcs))
            return;

        // "error": null (as JSON-RPC 1.0 writes next to every result) is no error.
        if (error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            // Whatever the peer put in "error", the request fails; fields that are missing or the wrong type fall back.
            var code = ProtocolInfo.InternalError;
            var message = "";
            if (error.ValueKind == JsonValueKind.Object)
            {
                if (error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var parsed))
                    code = parsed;
                if (error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    message = m.GetString()!;
            }
            tcs.TrySetException(new JsonRpcException(code, message));
        }
        else
        {
            tcs.TrySetResult(result.ValueKind == JsonValueKind.Undefined ? default : result.Clone());
        }
    }

    /// <summary>Queues the notification for its handler; waits only while the queue is full.</summary>
    private ValueTask DispatchNotificationAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        if (method == ProtocolInfo.CancelRequest)
        {
            CancelIncoming(parameters);
            return default;
        }

        if (!_notificationHandlers.TryGetValue(method, out var handler) || _notifications.Writer.TryWrite((handler, parameters)))
            return default;
        return _notifications.Writer.WriteAsync((handler, parameters), ct);
    }

    /// <summary>Starts the request's handler; first waits while <see cref="MaxRequestsInFlight"/> are unanswered.</summary>
    private async ValueTask DispatchRequestAsync(string method, JsonElement id, JsonElement parameters, CancellationToken ct)
    {
        await _requestSlots.WaitAsync(ct).ConfigureAwait(false);

        if (!_requestHandlers.TryGetValue(method, out var handler))
        {
            _ = SendErrorAsync(id, ProtocolInfo.MethodNotFound, $"Method not found: {method}").ContinueWith(
                _ => _requestSlots.Release(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var incomingKey = IncomingKey(id);
        if (incomingKey is not null)
            _incoming[incomingKey] = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await handler(parameters, cts.Token).ConfigureAwait(false);
                await SendResultAsync(id, result).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await SendErrorAsync(id, ProtocolInfo.RequestCancelled, "The request was cancelled.").ConfigureAwait(false);
            }
            catch (JsonRpcException ex)
            {
                await SendErrorAsync(id, ex.Code, ex.Message).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await SendErrorAsync(id, ProtocolInfo.InternalError, ex.Message).ConfigureAwait(false);
            }
            finally
            {
                if (incomingKey is not null)
                    _incoming.TryRemove(incomingKey, out _);
                cts.Dispose();
                _requestSlots.Release();
            }
        });
    }

    /// <summary>The id a request came with, as a dictionary key: a number and a string of the same digits differ.</summary>
    private static string? IncomingKey(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.Number => "n" + id.GetRawText(),
        JsonValueKind.String => "s" + id.GetString(),
        _ => null,
    };

    private void CancelIncoming(JsonElement parameters)
    {
        // Not a cancel we can act on (no id, or one nobody is running): ignore it, like any unknown notification.
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("id", out var idElement))
            return;
        var key = IncomingKey(idElement);
        if (key is null || !_incoming.TryGetValue(key, out var cts))
            return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The handler finished a moment ago.
        }
        catch (AggregateException)
        {
            // A cancel callback of the handler threw (its own bug): the handler is cancelled all the same,
            // and a handler's bug must not be taken for the peer breaking the protocol.
        }
    }

    /// <summary>Cancels what is still running; a callback of a handler that throws does not stop the closing.</summary>
    private void CancelLifetime()
    {
        try
        {
            _lifetime.Cancel();
        }
        catch (AggregateException)
        {
            // See CancelIncoming.
        }
    }

    private async Task RunNotificationsAsync()
    {
        await foreach (var (handler, parameters) in _notifications.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await handler(parameters).ConfigureAwait(false);
            }
            catch
            {
                // See OnNotification: nobody to tell, and one bad notification must not stop the next.
            }
        }
    }

    private static T ReadParams<T>(JsonElement element, JsonTypeInfo<T> type)
    {
        try
        {
            return JsonSerializer.Deserialize(element, type)
                ?? throw new JsonRpcException(ProtocolInfo.InvalidParams, "The params are null.");
        }
        catch (JsonException ex)
        {
            throw new JsonRpcException(ProtocolInfo.InvalidParams, "The params could not be read: " + ex.Message);
        }
    }

    // ---- writing ---------------------------------------------------------------------------------

    /// <summary>Answers with the result, or, when that would be over the message limit, with an error saying so.</summary>
    private Task SendResultAsync(JsonElement id, byte[] result) =>
        TryWriteAsync(
            writer =>
            {
                writer.WritePropertyName("id");
                id.WriteTo(writer);
                writer.WritePropertyName("result");
                writer.WriteRawValue(result, skipInputValidation: true);
            },
            tooLarge => SendErrorAsync(
                id,
                ProtocolInfo.InternalError,
                $"The answer is too large to send ({tooLarge.Bytes} bytes; at most {ProtocolInfo.MaxMessageBytes})."));

    private Task SendErrorAsync(JsonElement id, int code, string message) =>
        TryWriteAsync(writer =>
        {
            writer.WritePropertyName("id");
            id.WriteTo(writer);
            writer.WriteStartObject("error");
            writer.WriteNumber("code", code);
            writer.WriteString("message", message);
            writer.WriteEndObject();
        });

    private Task SendCancelAsync(long id) =>
        TryWriteAsync(writer =>
        {
            writer.WriteString("method", ProtocolInfo.CancelRequest);
            writer.WritePropertyName("params");
            writer.WriteRawValue(JsonSerializer.SerializeToUtf8Bytes(new CancelParams(id), ProtocolJsonContext.Default.CancelParams), skipInputValidation: true);
        });

    /// <summary>A write nobody awaits (an answer, a cancel): if the output is gone there is nothing to do.</summary>
    /// <param name="body">The message's members.</param>
    /// <param name="whenTooLarge">What to send instead when the message is over the limit; without it, it is dropped.</param>
    private async Task TryWriteAsync(Action<Utf8JsonWriter> body, Func<MessageTooLargeException, Task>? whenTooLarge = null)
    {
        try
        {
            await WriteMessageAsync(body, _lifetime.Token).ConfigureAwait(false);
        }
        catch (MessageTooLargeException ex) when (whenTooLarge is not null)
        {
            await whenTooLarge(ex).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException
                                       or MessageTooLargeException)
        {
            // The output is gone, or (with no whenTooLarge) a message too large to send is dropped.
        }
    }

    /// <summary>Writes one message as a single line: <c>{"jsonrpc":"2.0", ...body... }</c> and a newline.</summary>
    /// <param name="body">The message's members after <c>"jsonrpc"</c>.</param>
    /// <param name="ct">Only gives up waiting for the write lock: a message being written is always finished.</param>
    /// <exception cref="MessageTooLargeException">The message is over <see cref="ProtocolInfo.MaxMessageBytes"/>; nothing was written.</exception>
    private async Task WriteMessageAsync(Action<Utf8JsonWriter> body, CancellationToken ct)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            body(writer);
            writer.WriteEndObject();
        }

        // The same rule as for a line read: the newline does not count.
        if (buffer.WrittenCount > ProtocolInfo.MaxMessageBytes)
            throw new MessageTooLargeException(buffer.WrittenCount);

        buffer.GetSpan(1)[0] = (byte)'\n';
        buffer.Advance(1);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _output.WriteAsync(buffer.WrittenMemory).ConfigureAwait(false);
            await _output.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- closing ---------------------------------------------------------------------------------

    private void Fault(Exception ex)
    {
        if (Interlocked.Exchange(ref _faulted, 1) != 0)
            return;

        Close(ex);
        try
        {
            Faulted?.Invoke(ex);
        }
        catch
        {
            // A subscriber's bug must not stop the connection from shutting down.
        }
    }

    /// <summary>Fails every request still waiting, and every one made from now on.</summary>
    private void Close(Exception reason)
    {
        _closedBy ??= reason;
        foreach (var (_, tcs) in _pending)
            tcs.TrySetException(_closedBy);
    }

    private void CompleteReader()
    {
        if (Interlocked.Exchange(ref _readerCompleted, 1) == 0)
            _reader.Complete();
    }
}
