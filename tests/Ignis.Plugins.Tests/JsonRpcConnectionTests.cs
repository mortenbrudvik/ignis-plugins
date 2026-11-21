using System.IO;
using System.Text;
using Ignis.Plugins.Protocol;
using Shouldly;

namespace Ignis.Plugins.Tests;

public sealed class JsonRpcConnectionTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _cts = new();
    private readonly JsonRpcConnection _client;
    private readonly JsonRpcConnection _server;

    public JsonRpcConnectionTests()
    {
        var (a, b) = StreamPair.Create();
        _client = new JsonRpcConnection(a.Input, a.Output);
        _server = new JsonRpcConnection(b.Input, b.Output);
        _ = Task.Run(() => _client.RunAsync(_cts.Token));
        _ = Task.Run(() => _server.RunAsync(_cts.Token));
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        await _client.DisposeAsync();
        await _server.DisposeAsync();
        _cts.Dispose();
    }

    private static QueryResult Answer(string title) =>
        new([new ResultDto("r1", title, null, null, null, null, null, null)], true);

    private void RegisterEcho() =>
        _server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            (p, _) => Task.FromResult(Answer(p.Text)));

    private Task<QueryResult> Echo(string text, CancellationToken ct = default) =>
        _client.RequestAsync("echo", new QueryParams("q1", text, null, "keyword"),
            ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult, ct);

    private static async Task WriteRawAsync(Stream output, string line, CancellationToken ct)
    {
        await output.WriteAsync(Encoding.UTF8.GetBytes(line), ct);
        await output.FlushAsync(ct);
    }

    [Fact]
    public async Task ARequest_GetsTheHandlersAnswer()
    {
        RegisterEcho();

        var result = await Echo("hello", TestContext.Current.CancellationToken)
            .WaitAsync(Wait, TestContext.Current.CancellationToken);

        result.Results[0].Title.ShouldBe("hello");
        result.Done.ShouldBeTrue();
    }

    [Fact]
    public async Task ANotification_ReachesItsHandler()
    {
        var received = new TaskCompletionSource<LogParams>();
        _server.OnNotification("log", ProtocolJsonContext.Default.LogParams, p =>
        {
            received.TrySetResult(p);
            return Task.CompletedTask;
        });

        await _client.NotifyAsync("log", new LogParams("info", "hi", null), ProtocolJsonContext.Default.LogParams, TestContext.Current.CancellationToken);

        var p = await received.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        p.Level.ShouldBe("info");
        p.Message.ShouldBe("hi");
    }

    [Fact]
    public async Task Notifications_AreHandledInTheOrderTheyWereSent()
    {
        var seen = new List<string>();
        var all = new TaskCompletionSource();
        _server.OnNotification("log", ProtocolJsonContext.Default.LogParams, async p =>
        {
            if (p.Message.Length % 3 == 0)
                await Task.Yield();
            seen.Add(p.Message);
            if (seen.Count == 100)
                all.TrySetResult();
        });

        for (var i = 0; i < 100; i++)
            await _client.NotifyAsync("log", new LogParams("info", new string('x', i), null), ProtocolJsonContext.Default.LogParams, TestContext.Current.CancellationToken);

        await all.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        seen.Select(m => m.Length).ShouldBe(Enumerable.Range(0, 100));
    }

    [Fact]
    public async Task AFloodOfNotifications_WithAHandlerThatWaits_IsReadOnlyAsFastAsItIsHandled()
    {
        const int count = 10_000;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<string>();
        _server.OnNotification("n", ProtocolJsonContext.Default.LogParams, async p =>
        {
            if (seen.Count == 0)
                await release.Task;
            seen.Add(p.Message);
            if (seen.Count == count)
                all.TrySetResult();
        });

        var sendTask = Task.Run(async () =>
        {
            for (var i = 0; i < count; i++)
            {
                await _client.NotifyAsync("n", new LogParams("info", i.ToString(System.Globalization.CultureInfo.InvariantCulture), null),
                    ProtocolJsonContext.Default.LogParams, TestContext.Current.CancellationToken);
            }
        }, TestContext.Current.CancellationToken);
        await Task.Delay(500, TestContext.Current.CancellationToken);

        sendTask.IsCompleted.ShouldBeFalse("the queue filled up, reading stopped, and the sender is held back by the full pipe");

        release.SetResult();
        await all.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        seen.ShouldBe(Enumerable.Range(0, count).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        await sendTask.WaitAsync(Wait, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AnAnswer_StillArrives_WhileNotificationsAreBeingHandled()
    {
        RegisterEcho();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.OnNotification("n", ProtocolJsonContext.Default.LogParams, async _ =>
        {
            blocked.TrySetResult();
            await release.Task;
        });

        // One in the handler, the rest waiting behind it: fewer than the queue holds.
        for (var i = 0; i < JsonRpcConnection.NotificationQueueCapacity; i++)
            await _client.NotifyAsync("n", new LogParams("info", "x", null), ProtocolJsonContext.Default.LogParams, TestContext.Current.CancellationToken);
        await blocked.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        var result = await Echo("hello", TestContext.Current.CancellationToken)
            .WaitAsync(Wait, TestContext.Current.CancellationToken);

        result.Results[0].Title.ShouldBe("hello");
        release.SetResult();
    }

    [Fact]
    public async Task AnAnswerThatArrivesAfterCancelling_IsDropped_AndTheConnectionKeepsWorking()
    {
        var release = new TaskCompletionSource();
        var calls = 0;
        _server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            async (p, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    await release.Task; // ignores the cancel and answers late
                return Answer(p.Text);
            });
        using var cts = new CancellationTokenSource();

        var first = Echo("late", cts.Token);
        await cts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(first.WaitAsync(Wait, TestContext.Current.CancellationToken));
        release.SetResult();
        var second = await Echo("next", TestContext.Current.CancellationToken)
            .WaitAsync(Wait, TestContext.Current.CancellationToken);

        second.Results[0].Title.ShouldBe("next");
    }

    [Fact]
    public async Task ARequestUntilAnswered_SendsTheCancel_AndStillGetsTheLateAnswer()
    {
        var handlerToken = new TaskCompletionSource<CancellationToken>();
        var release = new TaskCompletionSource();
        _server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            async (p, ct) =>
            {
                handlerToken.TrySetResult(ct);
                await release.Task; // notices the cancel but answers anyway
                return Answer(p.Text);
            });
        using var cancel = new CancellationTokenSource();

        var request = _client.RequestUntilAnsweredAsync("echo", new QueryParams("q1", "late", null, "keyword"),
            ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult, cancel.Token);
        var token = await handlerToken.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await cancel.CancelAsync();
        var deadline = DateTime.UtcNow + Wait;
        while (!token.IsCancellationRequested && DateTime.UtcNow < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);

        token.IsCancellationRequested.ShouldBeTrue("the cancel was sent");
        request.IsCompleted.ShouldBeFalse("it waits for the answer");
        release.SetResult();
        var result = await request.WaitAsync(Wait, TestContext.Current.CancellationToken);
        result.Results[0].Title.ShouldBe("late");
    }

    [Fact]
    public async Task ARequestUntilAnswered_ThatTheOtherEndCancels_EndsWithRequestCancelled()
    {
        _server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return Answer("never");
            });
        using var cancel = new CancellationTokenSource();

        var request = _client.RequestUntilAnsweredAsync("echo", new QueryParams("q1", "x", null, "keyword"),
            ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult, cancel.Token);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await cancel.CancelAsync();

        var ex = await Should.ThrowAsync<JsonRpcException>(request.WaitAsync(Wait, TestContext.Current.CancellationToken));
        ex.Code.ShouldBe(ProtocolInfo.RequestCancelled);
    }

    [Fact]
    public async Task AnUnknownMethod_AnswersMethodNotFound()
    {
        var ex = await Should.ThrowAsync<JsonRpcException>(
            Echo("x", TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken));

        ex.Code.ShouldBe(ProtocolInfo.MethodNotFound);
    }

    [Fact]
    public async Task AFloodOfRequests_ThatAreNeverAnswered_HoldsAtMostTheCapInFlight_AndAllCompleteOnceReleased()
    {
        const int count = 200;
        var (peer, receiverEnd) = StreamPair.Create();
        await using var receiver = new JsonRpcConnection(receiverEnd.Input, receiverEnd.Output);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        var mostAtOnce = 0;
        var completed = 0;
        var allDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.OnRequest("slow", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            async (p, _) =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref mostAtOnce, now);
                await gate.Task;
                Interlocked.Decrement(ref running);
                if (Interlocked.Increment(ref completed) == count)
                    allDone.TrySetResult();
                return Answer(p.Text);
            });
        _ = Task.Run(() => receiver.RunAsync(_cts.Token), TestContext.Current.CancellationToken);

        // The peer sends every request and never reads an answer.
        var send = Task.Run(async () =>
        {
            for (var i = 0; i < count; i++)
            {
                await WriteRawAsync(peer.Output,
                    $"{{\"jsonrpc\":\"2.0\",\"id\":{i},\"method\":\"slow\",\"params\":{{\"queryId\":\"q\",\"text\":\"{i}\",\"reason\":\"keyword\"}}}}\n",
                    TestContext.Current.CancellationToken);
            }
        }, TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow + Wait;
        while (Volatile.Read(ref running) < JsonRpcConnection.MaxRequestsInFlight && DateTime.UtcNow < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        Volatile.Read(ref mostAtOnce).ShouldBe(JsonRpcConnection.MaxRequestsInFlight);

        gate.SetResult();
        await allDone.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await send.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Volatile.Read(ref mostAtOnce).ShouldBe(JsonRpcConnection.MaxRequestsInFlight);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    [Fact]
    public async Task CancellingARequest_CancelsTheHandlersToken()
    {
        var handlerToken = new TaskCompletionSource<CancellationToken>();
        _server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            async (_, ct) =>
            {
                handlerToken.TrySetResult(ct);
                await Task.Delay(Timeout.Infinite, ct);
                return Answer("never");
            });
        using var cts = new CancellationTokenSource();

        var request = Echo("x", cts.Token);
        var token = await handlerToken.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(
            request.WaitAsync(Wait, TestContext.Current.CancellationToken));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(1);
        while (!token.IsCancellationRequested && DateTime.UtcNow < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        token.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task ACancelCallbackThatThrows_DoesNotFaultTheConnection()
    {
        var faults = new List<Exception>();
        _server.Faulted += faults.Add;
        var registered = new TaskCompletionSource();
        var calls = 0;
        _server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            async (p, ct) =>
            {
                if (Interlocked.Increment(ref calls) > 1)
                    return Answer(p.Text);
                ct.Register(() => throw new InvalidOperationException("bad callback"));
                registered.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return Answer("never");
            });
        using var cts = new CancellationTokenSource();

        var first = Echo("x", cts.Token);
        await registered.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await cts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(first.WaitAsync(Wait, TestContext.Current.CancellationToken));
        var second = await Echo("next", TestContext.Current.CancellationToken)
            .WaitAsync(Wait, TestContext.Current.CancellationToken);

        second.Results[0].Title.ShouldBe("next");
        faults.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACancelCallbackThatThrows_DoesNotStopRunAsyncFromCompleting_WhenTheInputEnds()
    {
        var (a, b) = StreamPair.Create();
        var client = new JsonRpcConnection(a.Input, a.Output);
        var server = new JsonRpcConnection(b.Input, b.Output);
        var registered = new TaskCompletionSource();
        server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            async (_, ct) =>
            {
                ct.Register(() => throw new InvalidOperationException("bad callback"));
                registered.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return Answer("never");
            });
        var serverRun = Task.Run(() => server.RunAsync(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        _ = Task.Run(() => client.RunAsync(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);

        _ = EchoFrom(client, "x");
        await registered.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await a.Output.DisposeAsync(); // the server's input ends

        await serverRun.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await server.DisposeAsync();
        await client.DisposeAsync();
    }

    private static Task<QueryResult> EchoFrom(JsonRpcConnection from, string text) =>
        from.RequestAsync("echo", new QueryParams("q1", text, null, "keyword"),
            ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult, CancellationToken.None);

    [Fact]
    public async Task AHandlerThatThrows_AnswersInternalError_AndTheConnectionKeepsWorking()
    {
        var calls = 0;
        _server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            (p, _) => Interlocked.Increment(ref calls) == 1
                ? throw new InvalidOperationException("boom")
                : Task.FromResult(Answer(p.Text)));

        var ex = await Should.ThrowAsync<JsonRpcException>(
            Echo("first", TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken));
        var second = await Echo("second", TestContext.Current.CancellationToken)
            .WaitAsync(Wait, TestContext.Current.CancellationToken);

        ex.Code.ShouldBe(ProtocolInfo.InternalError);
        second.Results[0].Title.ShouldBe("second");
    }

    [Fact]
    public async Task AHandlerThatCancelsItself_AnswersRequestCancelled()
    {
        _server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            (_, _) => throw new OperationCanceledException());

        var ex = await Should.ThrowAsync<JsonRpcException>(
            Echo("x", TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken));

        ex.Code.ShouldBe(ProtocolInfo.RequestCancelled);
    }

    [Fact]
    public async Task UnknownFields_AreIgnored()
    {
        var (a, b) = StreamPair.Create();
        await using var server = new JsonRpcConnection(b.Input, b.Output);
        server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            (p, _) => Task.FromResult(Answer(p.Text)));
        var run = Task.Run(() => server.RunAsync(_cts.Token), TestContext.Current.CancellationToken);

        await WriteRawAsync(a.Output,
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"echo\",\"params\":{\"queryId\":\"q\",\"text\":\"t\",\"reason\":\"global\",\"future\":42}}\n",
            TestContext.Current.CancellationToken);

        var line = await ReadLineAsync(a.Input);
        line.ShouldContain("\"id\":1");
        line.ShouldContain("\"title\":\"t\"");
        run.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task AStringId_IsEchoedBackAsReceived()
    {
        var (a, b) = StreamPair.Create();
        await using var server = new JsonRpcConnection(b.Input, b.Output);
        server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            (p, _) => Task.FromResult(Answer(p.Text)));
        _ = Task.Run(() => server.RunAsync(_cts.Token), TestContext.Current.CancellationToken);

        await WriteRawAsync(a.Output,
            "{\"jsonrpc\":\"2.0\",\"id\":\"abc\",\"method\":\"echo\",\"params\":{\"queryId\":\"q\",\"text\":\"t\",\"reason\":\"global\"}}\n",
            TestContext.Current.CancellationToken);

        (await ReadLineAsync(a.Input)).ShouldContain("\"id\":\"abc\"");
    }

    [Fact]
    public async Task ALineOverTheLimit_FaultsTheConnection()
    {
        var (a, b) = StreamPair.Create();
        await using var server = new JsonRpcConnection(b.Input, b.Output);
        var faults = new List<Exception>();
        server.Faulted += faults.Add;
        var run = Task.Run(() => server.RunAsync(_cts.Token), TestContext.Current.CancellationToken);

        var line = new byte[ProtocolInfo.MaxMessageBytes + 2];
        Array.Fill(line, (byte)'a');
        line[^1] = (byte)'\n';
        await a.Output.WriteAsync(line, TestContext.Current.CancellationToken);
        await a.Output.FlushAsync(TestContext.Current.CancellationToken);

        await run.WaitAsync(Wait, TestContext.Current.CancellationToken);
        faults.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ALineThatIsNotJsonRpc_FaultsTheConnection()
    {
        var (a, b) = StreamPair.Create();
        await using var server = new JsonRpcConnection(b.Input, b.Output);
        var faults = new List<Exception>();
        server.Faulted += faults.Add;
        var run = Task.Run(() => server.RunAsync(_cts.Token), TestContext.Current.CancellationToken);

        await WriteRawAsync(a.Output, "hello\n", TestContext.Current.CancellationToken);

        await run.WaitAsync(Wait, TestContext.Current.CancellationToken);
        faults.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AFault_FailsPendingRequests()
    {
        var (a, b) = StreamPair.Create();
        await using var client = new JsonRpcConnection(a.Input, a.Output);
        var run = Task.Run(() => client.RunAsync(_cts.Token), TestContext.Current.CancellationToken);
        var request = client.RequestAsync("echo", new QueryParams("q", "t", null, "global"),
            ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            TestContext.Current.CancellationToken);

        await WriteRawAsync(b.Output, "hello\n", TestContext.Current.CancellationToken);

        await run.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await Should.ThrowAsync<InvalidDataException>(request.WaitAsync(Wait, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WhenTheInputEnds_RunCompletes_AndPendingRequestsFail()
    {
        var (a, b) = StreamPair.Create();
        await using var client = new JsonRpcConnection(a.Input, a.Output);
        var run = Task.Run(() => client.RunAsync(_cts.Token), TestContext.Current.CancellationToken);
        var request = client.RequestAsync("echo", new QueryParams("q", "t", null, "global"),
            ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            TestContext.Current.CancellationToken);

        await b.Output.DisposeAsync();

        await run.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await Should.ThrowAsync<IOException>(request.WaitAsync(Wait, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StringsWithNewlinesAndUnicode_RoundTripOnOneLine()
    {
        const string title = "line1\nline2 \"q\" æøå 🔥";
        RegisterEcho();

        var result = await Echo(title, TestContext.Current.CancellationToken)
            .WaitAsync(Wait, TestContext.Current.CancellationToken);
        result.Results[0].Title.ShouldBe(title);

        var output = new MemoryStream();
        await using var writer = new JsonRpcConnection(Stream.Null, output);
        await writer.NotifyAsync("log", new LogParams("info", title, null), ProtocolJsonContext.Default.LogParams, TestContext.Current.CancellationToken);

        var bytes = output.ToArray();
        bytes.Count(c => c == (byte)'\n').ShouldBe(1);
        bytes[^1].ShouldBe((byte)'\n');
    }

    // ---- messages that are valid JSON but not what the protocol allows ----------------------------------

    [Theory]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"$/cancelRequest\",\"params\":null}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"$/cancelRequest\",\"params\":5}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"$/cancelRequest\",\"params\":{\"id\":{}}}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"$/cancelRequest\",\"params\":{\"id\":\"nobody\"}}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":99,\"error\":5}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":99,\"error\":{\"code\":\"x\",\"message\":7}}")]
    public async Task AMalformedCancelOrResponse_IsIgnored_AndTheConnectionKeepsWorking(string line)
    {
        var (a, b) = StreamPair.Create();
        await using var server = new JsonRpcConnection(b.Input, b.Output);
        var faults = new List<Exception>();
        server.Faulted += faults.Add;
        server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            (p, _) => Task.FromResult(Answer(p.Text)));
        var run = Task.Run(() => server.RunAsync(_cts.Token), TestContext.Current.CancellationToken);

        await WriteRawAsync(a.Output, line + "\n", TestContext.Current.CancellationToken);
        await WriteRawAsync(a.Output,
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"echo\",\"params\":{\"queryId\":\"q\",\"text\":\"ok\",\"reason\":\"global\"}}\n",
            TestContext.Current.CancellationToken);

        (await ReadLineAsync(a.Input)).ShouldContain("\"title\":\"ok\"");
        faults.ShouldBeEmpty();
        run.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task AnErrorWithANonNumericCode_FailsTheRequestAsInternalError()
    {
        var (a, b) = StreamPair.Create();
        await using var client = new JsonRpcConnection(a.Input, a.Output);
        var faults = new List<Exception>();
        client.Faulted += faults.Add;
        _ = Task.Run(() => client.RunAsync(_cts.Token), TestContext.Current.CancellationToken);

        var request = Echo(client, "x", TestContext.Current.CancellationToken);
        await ReadLineAsync(b.Input);
        await WriteRawAsync(b.Output, "{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":\"x\",\"message\":\"m\"}}\n",
            TestContext.Current.CancellationToken);

        var ex = await Should.ThrowAsync<JsonRpcException>(request.WaitAsync(Wait, TestContext.Current.CancellationToken));
        ex.Code.ShouldBe(ProtocolInfo.InternalError);
        ex.Message.ShouldBe("m");
        faults.ShouldBeEmpty();
    }

    [Fact]
    public async Task AResponseWithANullError_IsASuccess()
    {
        // JSON-RPC 1.0 style: "error": null next to the result.
        var (a, b) = StreamPair.Create();
        await using var client = new JsonRpcConnection(a.Input, a.Output);
        _ = Task.Run(() => client.RunAsync(_cts.Token), TestContext.Current.CancellationToken);

        var request = Echo(client, "x", TestContext.Current.CancellationToken);
        await ReadLineAsync(b.Input);
        await WriteRawAsync(b.Output,
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":null,\"result\":{\"results\":[{\"id\":\"r1\",\"title\":\"fine\"}],\"done\":true}}\n",
            TestContext.Current.CancellationToken);

        var result = await request.WaitAsync(Wait, TestContext.Current.CancellationToken);
        result.Results.Single().Title.ShouldBe("fine");
        result.Done.ShouldBeTrue();
    }

    [Fact]
    public async Task ACancelWithAStringId_CancelsTheRequestThatHadThatId()
    {
        var (a, b) = StreamPair.Create();
        await using var server = new JsonRpcConnection(b.Input, b.Output);
        var started = new TaskCompletionSource();
        server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            async (_, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return Answer("never");
            });
        _ = Task.Run(() => server.RunAsync(_cts.Token), TestContext.Current.CancellationToken);

        await WriteRawAsync(a.Output,
            "{\"jsonrpc\":\"2.0\",\"id\":\"abc\",\"method\":\"echo\",\"params\":{\"queryId\":\"q\",\"text\":\"t\",\"reason\":\"global\"}}\n",
            TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await WriteRawAsync(a.Output,
            "{\"jsonrpc\":\"2.0\",\"method\":\"$/cancelRequest\",\"params\":{\"id\":\"abc\"}}\n",
            TestContext.Current.CancellationToken);

        var line = await ReadLineAsync(a.Input);
        line.ShouldContain("\"id\":\"abc\"");
        line.ShouldContain(ProtocolInfo.RequestCancelled.ToString());
    }

    // ---- a message over the limit -----------------------------------------------------------------------

    private static readonly System.Text.Json.Serialization.Metadata.JsonTypeInfo<LogParams> LogType =
        ProtocolJsonContext.Default.LogParams;

    /// <summary>The log params whose message, written as a notification, is exactly <paramref name="size"/> bytes long (the newline not counted).</summary>
    private static async Task<LogParams> LogOfSizeAsync(int size)
    {
        using var captured = new MemoryStream();
        await using var probe = new JsonRpcConnection(Stream.Null, captured);
        await probe.NotifyAsync("log", new LogParams("info", "", null), LogType);
        var overhead = (int)captured.Length - 1;
        return new LogParams("info", new string('x', size - overhead), null);
    }

    [Fact]
    public async Task NotifyAsync_OverTheLimit_ThrowsAndWritesNothing()
    {
        var (a, b) = StreamPair.Create();
        await using var sender = new JsonRpcConnection(b.Input, b.Output);
        var tooLarge = await LogOfSizeAsync(ProtocolInfo.MaxMessageBytes + 1);

        var ex = await Should.ThrowAsync<MessageTooLargeException>(
            sender.NotifyAsync("log", tooLarge, LogType, TestContext.Current.CancellationToken));
        await sender.NotifyAsync("log", new LogParams("info", "small", null), LogType, TestContext.Current.CancellationToken);

        ex.Bytes.ShouldBe(ProtocolInfo.MaxMessageBytes + 1);
        ex.Message.ShouldBe($"A message of {ProtocolInfo.MaxMessageBytes + 1} bytes is over the {ProtocolInfo.MaxMessageBytes} bytes allowed.");
        // The first line the peer gets is the small one: none of the large one reached it.
        (await ReadLineAsync(a.Input)).ShouldContain("\"message\":\"small\"");
    }

    [Fact]
    public void MessageTooLargeException_IsNotAnInvalidOperationException()
    {
        // Code that treats InvalidOperationException as "the connection is gone" must not swallow it.
        typeof(MessageTooLargeException).BaseType.ShouldBe(typeof(Exception));
        new MessageTooLargeException(1).ShouldNotBeAssignableTo<InvalidOperationException>();
    }

    [Fact]
    public async Task NotifyAsync_ExactlyAtTheLimit_IsSent()
    {
        var atLimit = await LogOfSizeAsync(ProtocolInfo.MaxMessageBytes);
        var received = new TaskCompletionSource<LogParams>();
        _server.OnNotification("log", LogType, p =>
        {
            received.TrySetResult(p);
            return Task.CompletedTask;
        });

        await _client.NotifyAsync("log", atLimit, LogType, TestContext.Current.CancellationToken);

        (await received.Task.WaitAsync(Wait, TestContext.Current.CancellationToken)).Message.ShouldBe(atLimit.Message);
    }

    [Fact]
    public async Task RequestAsync_OverTheLimit_ThrowsAndLeavesNoPendingRequest()
    {
        RegisterEcho();
        var tooLarge = new string('x', ProtocolInfo.MaxMessageBytes);

        var ex = await Should.ThrowAsync<MessageTooLargeException>(
            Echo(tooLarge, TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken));
        var next = await Echo("next", TestContext.Current.CancellationToken)
            .WaitAsync(Wait, TestContext.Current.CancellationToken);

        ex.Bytes.ShouldBeGreaterThan(ProtocolInfo.MaxMessageBytes);
        next.Results[0].Title.ShouldBe("next");
    }

    [Fact]
    public async Task AHandlerAnswerOverTheLimit_IsAnsweredWithInternalError()
    {
        var calls = 0;
        _server.OnRequest("echo", ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult,
            (p, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
                ? Answer(new string('x', 5_000_000))
                : Answer(p.Text)));

        var ex = await Should.ThrowAsync<JsonRpcException>(
            Echo("first", TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken));
        var second = await Echo("second", TestContext.Current.CancellationToken)
            .WaitAsync(Wait, TestContext.Current.CancellationToken);

        ex.Code.ShouldBe(ProtocolInfo.InternalError);
        ex.Message.ShouldContain("too large");
        second.Results[0].Title.ShouldBe("second");
    }

    // ---- an output that stops draining ------------------------------------------------------------------

    private static Task<QueryResult> Echo(JsonRpcConnection connection, string text, CancellationToken ct) =>
        connection.RequestAsync("echo", new QueryParams("q1", text, null, "keyword"),
            ProtocolJsonContext.Default.QueryParams, ProtocolJsonContext.Default.QueryResult, ct);

    [Fact]
    public async Task CancellingARequest_ReturnsAtOnce_EvenWhenTheOutputStoppedDraining()
    {
        await using var connection = new JsonRpcConnection(Stream.Null, new HangingStream());
        using var cts = new CancellationTokenSource();

        var request = Echo(connection, "x", cts.Token);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(request.WaitAsync(Wait, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ARequestQueuedBehindABlockedWrite_CanStillBeCancelled()
    {
        await using var connection = new JsonRpcConnection(Stream.Null, new HangingStream());
        _ = Echo(connection, "first", CancellationToken.None); // takes the write lock and never finishes
        await Task.Delay(50, TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var second = Echo(connection, "second", cts.Token);

        await Should.ThrowAsync<OperationCanceledException>(second.WaitAsync(Wait, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ANotification_CanBeCancelled_WhileTheOutputIsBlocked()
    {
        await using var connection = new JsonRpcConnection(Stream.Null, new HangingStream());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var notify = connection.NotifyAsync(
            "log", new LogParams("info", "x", null), ProtocolJsonContext.Default.LogParams, cts.Token);

        await Should.ThrowAsync<OperationCanceledException>(notify.WaitAsync(Wait, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AWriteThatFails_FailsTheRequest()
    {
        await using var connection = new JsonRpcConnection(Stream.Null, new HangingStream(fail: true));

        var request = Echo(connection, "x", TestContext.Current.CancellationToken);

        await Should.ThrowAsync<IOException>(request.WaitAsync(Wait, TestContext.Current.CancellationToken));
    }

    /// <summary>An output the other end has stopped reading: a write never completes (or, with fail, throws).</summary>
    private sealed class HangingStream(bool fail = false) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            fail ? throw new IOException("The pipe is broken.") : new ValueTask(new TaskCompletionSource().Task);
    }

    private static async Task<string> ReadLineAsync(Stream input)
    {
        var bytes = new List<byte>();
        var buffer = new byte[1];
        using var cts = new CancellationTokenSource(Wait);
        while (true)
        {
            var n = await input.ReadAsync(buffer, cts.Token);
            if (n == 0 || buffer[0] == (byte)'\n') break;
            bytes.Add(buffer[0]);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
