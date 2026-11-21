using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ignis.Plugins.Protocol;
using Ignis.Plugins.Sdk;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using SdkHost = Ignis.Plugins.Sdk.PluginHost;

namespace Ignis.Plugins.Tests;

/// <summary>
/// The C# SDK end to end: a plugin run with <c>PluginHost.RunAsync</c> on one end of a <see cref="StreamPair"/>,
/// a <see cref="JsonRpcConnection"/> playing Ignis on the other.
/// </summary>
public sealed class SdkPluginHostTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<ResultsUpdateParams> _updates = new();
    private readonly ConcurrentQueue<LogParams> _logs = new();
    private readonly List<Stream> _streams = [];
    private readonly List<JsonRpcConnection> _connections = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        foreach (var connection in _connections)
            await connection.DisposeAsync();
        foreach (var stream in _streams)
            await stream.DisposeAsync();
        _cts.Dispose();
    }

    // ---- harness ---------------------------------------------------------------------------------

    private sealed record Session(JsonRpcConnection Ignis, Task Plugin, Stream IgnisOutput);

    /// <summary>Starts <paramref name="plugin"/> and an Ignis end, not yet initialized.</summary>
    private Session Start(object plugin, Func<Stream, Stream>? wrapPluginInput = null, TimeProvider? time = null)
    {
        var (a, b) = StreamPair.Create();
        _streams.AddRange([a.Input, a.Output, b.Input, b.Output]);

        var ignis = new JsonRpcConnection(a.Input, a.Output);
        _connections.Add(ignis);
        ignis.OnNotification("results/update", ProtocolJsonContext.Default.ResultsUpdateParams, p =>
        {
            _updates.Enqueue(p);
            return Task.CompletedTask;
        });
        ignis.OnNotification("log", ProtocolJsonContext.Default.LogParams, p =>
        {
            _logs.Enqueue(p);
            return Task.CompletedTask;
        });
        // As Ignis does, so a plugin with a startup reads its (empty) settings without a warning in the log.
        ignis.OnRequest(
            ProtocolInfo.HostSettingsGet,
            ProtocolJsonContext.Default.EmptyParams,
            ProtocolJsonContext.Default.PluginSettingsValues,
            (_, _) => Task.FromResult(new PluginSettingsValues(new Dictionary<string, JsonElement>(), new Dictionary<string, string>())));
        _ = Task.Run(() => ignis.RunAsync(_cts.Token));

        var pluginInput = wrapPluginInput is null ? b.Input : wrapPluginInput(b.Input);
        var run = Task.Run(() => SdkHost.RunAsync(plugin, pluginInput, b.Output, time ?? TimeProvider.System, _cts.Token));
        return new Session(ignis, run, a.Output);
    }

    private static Task<InitializeResult> InitializeAsync(Session s, int[]? versions = null, string dataDirectory = @"C:\data")
    {
        var request = new InitializeParams(versions ?? [1], "1.2.3", "test.plugin", dataDirectory, "dark", "nb-NO");
        return s.Ignis.RequestAsync(
            ProtocolInfo.Initialize,
            request,
            ProtocolJsonContext.Default.InitializeParams,
            ProtocolJsonContext.Default.InitializeResult,
            TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken);
    }

    private async Task<Session> StartInitialized(object plugin)
    {
        var s = Start(plugin);
        await InitializeAsync(s);
        return s;
    }

    private static Task<QueryResult> QueryAsync(Session s, string text = "x", string queryId = "q1", CancellationToken? ct = null) =>
        s.Ignis.RequestAsync(
            ProtocolInfo.Query,
            new QueryParams(queryId, text, null, "global"),
            ProtocolJsonContext.Default.QueryParams,
            ProtocolJsonContext.Default.QueryResult,
            ct ?? TestContext.Current.CancellationToken);

    private static async Task<T> Within<T>(Task<T> task) =>
        await task.WaitAsync(Wait, TestContext.Current.CancellationToken);

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            deadline.Elapsed.ShouldBeLessThan(Wait, "the condition was not met in time");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    // ---- test plugins ----------------------------------------------------------------------------

    private sealed class QueryPlugin(Func<PluginQuery, CancellationToken, IAsyncEnumerable<PluginResult>> query) : IQueryHandler
    {
        public IAsyncEnumerable<PluginResult> QueryAsync(PluginQuery q, CancellationToken ct) => query(q, ct);
    }

    private static async IAsyncEnumerable<PluginResult> Yield(params PluginResult[] results)
    {
        foreach (var r in results)
            yield return r;
        await Task.CompletedTask;
    }

    private static PluginResult R(string id, string title) => new(id, title);

    // ---- initialize ------------------------------------------------------------------------------

    [Fact]
    public void PluginContext_HasNoPublicConstructor_APluginIsHandedOne()
    {
        typeof(PluginContext).GetConstructors().ShouldBeEmpty();
    }

    [Fact]
    public async Task Initialize_ChoosesTheHighestCommonProtocol()
    {
        var s = Start(new QueryPlugin((_, _) => Yield()));

        var result = await InitializeAsync(s, [7, 1]);

        result.ProtocolVersion.ShouldBe(1);
        result.Capabilities.Query.ShouldBeTrue();
        result.Capabilities.Items.ShouldBeFalse();
        result.Capabilities.Fallback.ShouldBeFalse();
    }

    [Fact]
    public async Task Initialize_OfAPluginWithoutAQueryHandler_OffersNoQueries()
    {
        var s = Start(new object());

        var result = await InitializeAsync(s);

        result.Capabilities.Query.ShouldBeFalse();
    }

    [Fact]
    public async Task Initialize_WithNoCommonProtocol_AnswersUnsupportedProtocol_AndStops()
    {
        var s = Start(new QueryPlugin((_, _) => Yield()));

        var ex = await Should.ThrowAsync<JsonRpcException>(InitializeAsync(s, [7]));

        ex.Code.ShouldBe(ProtocolInfo.UnsupportedProtocol);
        await s.Plugin.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AQueryBeforeInitialize_AnswersInvalidParams()
    {
        var s = Start(new QueryPlugin((_, _) => Yield(R("r1", "x"))));

        var ex = await Should.ThrowAsync<JsonRpcException>(Within(QueryAsync(s)));

        ex.Code.ShouldBe(ProtocolInfo.InvalidParams);
        ex.Message.ShouldBe("not initialized");
    }

    private sealed class StartupPlugin : IPluginStartup, IQueryHandler
    {
        public PluginContext? Context;
        public bool StartedBeforeQuery;

        public Task StartAsync(PluginContext context, CancellationToken ct)
        {
            Context = context;
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<PluginResult> QueryAsync(PluginQuery query, [EnumeratorCancellation] CancellationToken ct)
        {
            StartedBeforeQuery = Context is not null;
            yield return R("r1", Context!.DataDirectory);
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task StartAsync_IsCalledWithTheContext_BeforeTheFirstQuery()
    {
        var plugin = new StartupPlugin();
        var s = Start(plugin);
        await InitializeAsync(s, dataDirectory: @"C:\plugin-data");

        var answer = await Within(QueryAsync(s));

        plugin.StartedBeforeQuery.ShouldBeTrue();
        answer.Results[0].Title.ShouldBe(@"C:\plugin-data");
        plugin.Context!.IgnisVersion.ShouldBe("1.2.3");
        plugin.Context.Culture.ShouldBe("nb-NO");
        plugin.Context.Theme.ShouldBe("dark");
    }

    // ---- queries ---------------------------------------------------------------------------------

    [Fact]
    public async Task AFastQuery_IsAnsweredOnceWithDone()
    {
        var s = await StartInitialized(new QueryPlugin((_, _) => Yield(R("r1", "One"), R("r2", "Two"))));

        var answer = await Within(QueryAsync(s));
        await Task.Delay(300, TestContext.Current.CancellationToken);

        answer.Done.ShouldBeTrue();
        answer.Results.Select(r => r.Title).ShouldBe(["One", "Two"]);
        _updates.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheQueryTextAndReason_ReachThePlugin()
    {
        PluginQuery? seen = null;
        var s = await StartInitialized(new QueryPlugin((q, _) =>
        {
            seen = q;
            return Yield();
        }));

        await Within(s.Ignis.RequestAsync(
            ProtocolInfo.Query,
            new QueryParams("q1", "2+2", "=", "keyword"),
            ProtocolJsonContext.Default.QueryParams,
            ProtocolJsonContext.Default.QueryResult,
            TestContext.Current.CancellationToken));

        seen.ShouldBe(new PluginQuery("2+2", "=", "keyword"));
    }

    private static async IAsyncEnumerable<PluginResult> SlowThenSecond([EnumeratorCancellation] CancellationToken ct)
    {
        yield return R("r1", "First");
        await Task.Delay(600, ct);
        yield return R("r2", "Second");
    }

    [Fact]
    public async Task ASlowQuery_AnswersWithinAQuarterSecond_ThenStreamsUpdates()
    {
        var s = await StartInitialized(new QueryPlugin((_, ct) => SlowThenSecond(ct)));

        var watch = Stopwatch.StartNew();
        var answer = await Within(QueryAsync(s));
        // A generous bound (the SDK answers after its 250 ms window; a loaded machine may be slow) ...
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));

        // ... and the order, which is what matters: the answer came while the plugin was still working (done: false,
        // only the first result), and the second result followed as an update, not in the answer.
        answer.Done.ShouldBeFalse();
        answer.Results.Select(r => r.Title).ShouldBe(["First"]);

        await Eventually(() => _updates.Any(u => u.Done));
        var updates = _updates.ToArray();
        updates.ShouldAllBe(u => u.QueryId == "q1");
        updates.SelectMany(u => u.Results).Select(r => r.Title).ShouldBe(["Second"]);
        updates[^1].Done.ShouldBeTrue();
        updates.Take(updates.Length - 1).ShouldAllBe(u => !u.Done);
    }

    private static async IAsyncEnumerable<PluginResult> ThinkingThenAnswer([EnumeratorCancellation] CancellationToken ct)
    {
        yield return R("r1", "Thinking");
        await Task.Delay(600, ct);
        yield return R("r1", "Answer");
    }

    [Fact]
    public async Task YieldingTheSameIdAgain_SendsTheReplacement()
    {
        var s = await StartInitialized(new QueryPlugin((_, ct) => ThinkingThenAnswer(ct)));

        var answer = await Within(QueryAsync(s));

        answer.Results.Single().Title.ShouldBe("Thinking");
        await Eventually(() => _updates.Any(u => u.Done));
        var replacement = _updates.SelectMany(u => u.Results).Single();
        replacement.Id.ShouldBe("r1");
        replacement.Title.ShouldBe("Answer");
    }

    [Fact]
    public async Task TheSameIdTwiceInOneBatch_IsSentOnce_WithTheLastValue()
    {
        var s = await StartInitialized(new QueryPlugin((_, _) =>
            Yield(R("r1", "Thinking"), R("r2", "Other"), R("r1", "Answer"))));

        var answer = await Within(QueryAsync(s));

        answer.Results.Select(r => r.Title).ShouldBe(["Answer", "Other"]);
    }

    private sealed class GatedBatchPlugin(int count) : IQueryHandler
    {
        public readonly TaskCompletionSource FirstYielded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AllYielded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<PluginResult> QueryAsync(PluginQuery query, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return R("r0", "first");
            FirstYielded.TrySetResult();
            await Gate.Task.WaitAsync(ct);
            for (var i = 1; i <= count; i++)
                yield return new PluginResult($"r{i}", "big") { Subtitle = new string('s', 2000) };
            AllYielded.TrySetResult();
        }
    }

    [Fact]
    public async Task ABatchOverTheBudget_IsSplitAcrossUpdates_TheLastCarryingDone()
    {
        // Fake time, so everything the plugin yields after the answer lands in one batch of the update loop.
        var time = new FakeTimeProvider();
        var plugin = new GatedBatchPlugin(1000);
        var s = Start(plugin, time: time);
        await InitializeAsync(s);

        var answerTask = QueryAsync(s);
        await plugin.FirstYielded.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken); // the answer window's timer exists by now
        time.Advance(QueryStreamer.FirstAnswerWindow);
        var answer = await Within(answerTask);
        answer.Done.ShouldBeFalse();

        plugin.Gate.SetResult();
        await plugin.AllYielded.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken); // the enumeration has ended too
        time.Advance(QueryStreamer.UpdateInterval);
        await Eventually(() => _updates.Any(u => u.Done));

        var updates = _updates.ToArray();
        updates.Length.ShouldBeGreaterThan(1);
        updates.Take(updates.Length - 1).ShouldAllBe(u => !u.Done);
        updates[^1].Done.ShouldBeTrue();
        foreach (var update in updates)
        {
            var bytes = update.Results.Sum(r => JsonSerializer.SerializeToUtf8Bytes(r, ProtocolJsonContext.Default.ResultDto).Length);
            bytes.ShouldBeLessThanOrEqualTo(1024 * 1024);
        }

        updates.SelectMany(u => u.Results).Select(r => r.Id).ShouldBe(Enumerable.Range(1, 1000).Select(n => $"r{n}"));
    }

    [Fact]
    public async Task AFastAnswerOverFourMegabytes_IsPaged_TheFirstPageAsTheAnswer_TheRestAsUpdates()
    {
        // About 5 MB of results, all yielded at once: well within the first answer's window.
        var results = Enumerable.Range(1, 2500)
            .Select(n => new PluginResult($"r{n}", "big") { Subtitle = new string('s', 2000) })
            .ToArray();
        var s = await StartInitialized(new QueryPlugin((_, _) => Yield(results)));

        var answer = await Within(QueryAsync(s));

        answer.Done.ShouldBeFalse();
        answer.Results.ShouldNotBeEmpty();
        PageBytes(answer.Results).ShouldBeLessThanOrEqualTo(1024 * 1024);

        await Eventually(() => _updates.Any(u => u.Done));
        var updates = _updates.ToArray();
        updates[^1].Done.ShouldBeTrue();
        updates.Take(updates.Length - 1).ShouldAllBe(u => !u.Done);
        updates.ShouldAllBe(u => PageBytes(u.Results) <= 1024 * 1024);

        answer.Results.Concat(updates.SelectMany(u => u.Results)).Select(r => r.Id)
            .ShouldBe(Enumerable.Range(1, 2500).Select(n => $"r{n}"));
    }

    [Fact]
    public async Task AResultTooLargeToSend_InTheFirstAnswer_IsLeftOutAndLogged()
    {
        var s = await StartInitialized(new QueryPlugin((_, _) => Yield(
            R("r1", "small"),
            new PluginResult("huge", "huge") { Subtitle = new string('s', 1024 * 1024 + 1) },
            R("r2", "small too"))));

        var answer = await Within(QueryAsync(s));

        answer.Done.ShouldBeTrue();
        answer.Results.Select(r => r.Id).ShouldBe(["r1", "r2"]);
        await Eventually(() => _logs.Any(l => l.Message.Contains("'huge' is too large to send")));
    }

    private static int PageBytes(IEnumerable<ResultDto> results) =>
        results.Sum(r => JsonSerializer.SerializeToUtf8Bytes(r, ProtocolJsonContext.Default.ResultDto).Length);

    private static async IAsyncEnumerable<PluginResult> WaitForCancel(TaskCompletionSource<bool> cancelled, [EnumeratorCancellation] CancellationToken ct)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
            cancelled.TrySetResult(true);
            throw;
        }

        yield break;
    }

    [Fact]
    public async Task CancellingAQuery_CancelsTheEnumeration()
    {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var s = await StartInitialized(new QueryPlugin((_, ct) => WaitForCancel(cancelled, ct)));
        using var cancel = new CancellationTokenSource();

        var query = QueryAsync(s, ct: cancel.Token);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(query);
        (await cancelled.Task.WaitAsync(Wait, TestContext.Current.CancellationToken)).ShouldBeTrue();
    }

    private static async IAsyncEnumerable<PluginResult> StreamUntilCancelled(TaskCompletionSource<bool> cancelled, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return R("r1", "First");
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
            cancelled.TrySetResult(true);
            throw;
        }
    }

    private static Task CancelQueryAsync(Session s, string queryId) =>
        s.Ignis.NotifyAsync(
            ProtocolInfo.QueryCancel,
            new QueryCancelParams(queryId),
            ProtocolJsonContext.Default.QueryCancelParams,
            TestContext.Current.CancellationToken);

    [Fact]
    public async Task QueryCancel_StopsAStreamingQuery()
    {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var s = await StartInitialized(new QueryPlugin((_, ct) => StreamUntilCancelled(cancelled, ct)));
        var answer = await Within(QueryAsync(s));
        answer.Done.ShouldBeFalse();

        await CancelQueryAsync(s, "q1");

        (await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken)).ShouldBeTrue();
        await Task.Delay(300, TestContext.Current.CancellationToken);
        _updates.Where(u => u.QueryId == "q1").ShouldBeEmpty();
    }

    [Fact]
    public async Task QueryCancel_ForAnUnknownQuery_IsIgnored()
    {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var s = await StartInitialized(new QueryPlugin((_, ct) => StreamUntilCancelled(cancelled, ct)));
        await Within(QueryAsync(s));

        await CancelQueryAsync(s, "nope");
        await Task.Delay(300, TestContext.Current.CancellationToken);

        cancelled.Task.IsCompleted.ShouldBeFalse();
        var next = await Within(QueryAsync(s, "again", "q2"));
        next.Results.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task ANewQuery_DoesNotCancelAnEarlierOneStillStreaming()
    {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var s = await StartInitialized(new QueryPlugin((q, ct) =>
            q.Text == "slow" ? StreamUntilCancelled(cancelled, ct) : Yield(R("r2", "Next"))));

        (await Within(QueryAsync(s, "slow", "q1"))).Done.ShouldBeFalse();
        var second = await Within(QueryAsync(s, "fast", "q2"));
        await Task.Delay(300, TestContext.Current.CancellationToken);

        second.Results.Single().Title.ShouldBe("Next");
        cancelled.Task.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task Shutdown_CancelsAStreamingQuery()
    {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var s = await StartInitialized(new QueryPlugin((_, ct) => StreamUntilCancelled(cancelled, ct)));
        await Within(QueryAsync(s));

        await Within(s.Ignis.RequestAsync(
            ProtocolInfo.Shutdown,
            new EmptyParams(),
            ProtocolJsonContext.Default.EmptyParams,
            ProtocolJsonContext.Default.EmptyResult,
            TestContext.Current.CancellationToken));

        (await cancelled.Task.WaitAsync(Wait, TestContext.Current.CancellationToken)).ShouldBeTrue();
    }

    private static async IAsyncEnumerable<PluginResult> Throw(string text)
    {
        await Task.Yield();
        if (text == "boom")
            throw new InvalidOperationException("boom happened");
        yield return R("r1", "fine");
    }

    [Fact]
    public async Task AQueryThatThrows_IsLogged_AndTheNextQueryWorks()
    {
        var s = await StartInitialized(new QueryPlugin((q, _) => Throw(q.Text)));

        var ex = await Should.ThrowAsync<JsonRpcException>(Within(QueryAsync(s, "boom")));
        ex.Code.ShouldBe(ProtocolInfo.InternalError);
        await Eventually(() => !_logs.IsEmpty);
        var log = _logs.First();
        log.Level.ShouldBe("error");
        log.Exception.ShouldNotBeNull().ShouldContain("boom happened");

        var next = await Within(QueryAsync(s, "ok", "q2"));
        next.Results.Single().Title.ShouldBe("fine");
    }

    private static async IAsyncEnumerable<PluginResult> ThrowAfterTheAnswer([EnumeratorCancellation] CancellationToken ct)
    {
        yield return R("r1", "First");
        await Task.Delay(400, ct);
        throw new InvalidOperationException("late boom");
    }

    [Fact]
    public async Task AQueryThatThrowsAfterItsAnswer_IsLogged_AndEndsWithAFinalUpdate()
    {
        var s = await StartInitialized(new QueryPlugin((_, ct) => ThrowAfterTheAnswer(ct)));

        var answer = await Within(QueryAsync(s));

        answer.Done.ShouldBeFalse();
        await Eventually(() => _updates.Any(u => u.Done));
        _logs.ShouldContain(l => l.Level == "error" && l.Exception != null && l.Exception.Contains("late boom"));
    }

    // ---- actions ---------------------------------------------------------------------------------

    private sealed class ActionPlugin(ActionOutcome outcome) : IActionHandler
    {
        public PluginActionRequest? Seen;

        public Task<ActionOutcome> InvokeAsync(PluginActionRequest request, CancellationToken ct)
        {
            Seen = request;
            return Task.FromResult(outcome);
        }
    }

    private static Task<InvokeActionResult> InvokeAsync(Session s) =>
        Within(s.Ignis.RequestAsync(
            ProtocolInfo.InvokeAction,
            new InvokeActionParams("r1", "go", "q1"),
            ProtocolJsonContext.Default.InvokeActionParams,
            ProtocolJsonContext.Default.InvokeActionResult,
            TestContext.Current.CancellationToken));

    [Fact]
    public async Task InvokeAction_ReachesTheActionHandler()
    {
        var plugin = new ActionPlugin(new ActionOutcome(true, "next"));
        var s = await StartInitialized(plugin);

        var result = await InvokeAsync(s);

        plugin.Seen.ShouldBe(new PluginActionRequest("r1", "go"));
        result.Outcome.ShouldBe("keepOpen");
        result.SetQuery.ShouldBe("next");
    }

    [Fact]
    public async Task InvokeAction_WhichHides_AnswersHide()
    {
        var s = await StartInitialized(new ActionPlugin(ActionOutcome.Hide));

        var result = await InvokeAsync(s);

        result.Outcome.ShouldBe("hide");
        result.SetQuery.ShouldBeNull();
    }

    [Fact]
    public async Task InvokeAction_WithoutAnActionHandler_AnswersMethodNotFound()
    {
        var s = await StartInitialized(new QueryPlugin((_, _) => Yield()));

        var ex = await Should.ThrowAsync<JsonRpcException>(InvokeAsync(s));

        ex.Code.ShouldBe(ProtocolInfo.MethodNotFound);
    }

    [Fact]
    public async Task Actions_AreSentWithTheirKinds()
    {
        var result = new PluginResult("r1", "4")
        {
            Subtitle = "sum",
            IconPath = @"C:\icon.png",
            Score = 90,
            Autocomplete = "4+",
            PreviewMarkdown = "# four",
            Actions =
            [
                PluginAction.Copy("4"),
                PluginAction.Open("https://example.com"),
                PluginAction.Launch("calc.exe", ["/x"], title: "Run"),
                PluginAction.SetQuery("5", "Five"),
                PluginAction.Custom("c1", "Custom") with { KeepOpen = true },
            ],
        };
        var s = await StartInitialized(new QueryPlugin((_, _) => Yield(result)));

        var dto = (await Within(QueryAsync(s))).Results.Single();

        dto.Subtitle.ShouldBe("sum");
        dto.Icon!.Path.ShouldBe(@"C:\icon.png");
        dto.Score.ShouldBe(90);
        dto.Autocomplete.ShouldBe("4+");
        dto.Preview!.Markdown.ShouldBe("# four");
        var actions = dto.Actions!;
        actions.Select(a => a.Kind).ShouldBe(["copy", "open", "launch", "setQuery", null]);
        actions[0].Text.ShouldBe("4");
        actions[0].Title.ShouldBe("Copy");
        actions[0].Default.ShouldBeTrue();
        actions.Skip(1).ShouldAllBe(a => !a.Default);
        actions[1].Target.ShouldBe("https://example.com");
        actions[2].Command.ShouldBe("calc.exe");
        actions[2].Args.ShouldBe(["/x"]);
        actions[3].Text.ShouldBe("5");
        actions[4].Id.ShouldBe("c1");
        actions[4].Outcome.ShouldBe("keepOpen");
        actions[0].Outcome.ShouldBe("hide");
        actions.Select(a => a.Id).Distinct().Count().ShouldBe(5);
    }

    [Fact]
    public async Task AnActionsShortcutConfirmationAndWorkingDirectory_GoOverTheWire()
    {
        var result = new PluginResult("r1", "x")
        {
            Actions =
            [
                PluginAction.Custom("delete", "Delete") with
                {
                    Shortcut = "Ctrl+D",
                    Confirm = new ActionConfirmation("Delete board?", "This can't be undone.", "Delete"),
                },
                PluginAction.Custom("plain", "Plain") with { Confirm = new ActionConfirmation("Sure?", "Really?") },
                PluginAction.Launch("tool.exe", ["a"], workingDirectory: @"C:\work"),
                PluginAction.Launch("other.exe"),
                PluginAction.Launch("calc.exe", ["/x"], "Start"),
            ],
        };
        var s = await StartInitialized(new QueryPlugin((_, _) => Yield(result)));

        var actions = (await Within(QueryAsync(s))).Results.Single().Actions!;

        actions[0].Shortcut.ShouldBe("Ctrl+D");
        actions[0].Confirm.ShouldBe(new ConfirmDto("Delete board?", "This can't be undone.", "Delete"));
        actions[1].Shortcut.ShouldBeNull();
        actions[1].Confirm.ShouldBe(new ConfirmDto("Sure?", "Really?", null));
        actions[2].Command.ShouldBe("tool.exe");
        actions[2].Args.ShouldBe(["a"]);
        actions[2].WorkingDirectory.ShouldBe(@"C:\work");
        actions[2].Title.ShouldBe("Launch");
        actions[3].Args.ShouldBeNull();
        actions[4].Title.ShouldBe("Start", "the third argument is the title, as in Copy and Open");
        actions[4].WorkingDirectory.ShouldBeNull();
        actions[3].WorkingDirectory.ShouldBeNull();
        actions[3].Title.ShouldBe("Launch");
    }

    [Fact]
    public async Task ACustomAction_SendsNoOutcome_UnlessItHidesAtOnceOrKeepsOpen()
    {
        var result = new PluginResult("r1", "x")
        {
            Actions =
            [
                PluginAction.Custom("plain", "Plain"),
                PluginAction.Custom("hide", "Hide") with { HideAtOnce = true },
                PluginAction.Custom("keep", "Keep") with { KeepOpen = true },
                PluginAction.Copy("c"),
                PluginAction.Copy("k") with { KeepOpen = true },
            ],
        };
        var s = await StartInitialized(new QueryPlugin((_, _) => Yield(result)));

        var actions = (await Within(QueryAsync(s))).Results.Single().Actions!;

        actions.Select(a => a.Outcome).ShouldBe([null, "hide", "keepOpen", "hide", "keepOpen"]);
    }

    [Fact]
    public async Task PreviewTextAndImage_GoOverTheWire()
    {
        var results = new[]
        {
            new PluginResult("md", "a") { PreviewMarkdown = "# a" },
            new PluginResult("text", "b") { PreviewText = "plain" },
            new PluginResult("image", "c") { PreviewImagePath = @"C:\p\c.png" },
            new PluginResult("all", "d") { PreviewMarkdown = "m", PreviewText = "t", PreviewImagePath = @"C:\i.png" },
            new PluginResult("none", "e"),
        };
        var s = await StartInitialized(new QueryPlugin((_, _) => Yield(results)));

        var dtos = (await Within(QueryAsync(s))).Results.ToDictionary(r => r.Id);

        dtos["md"].Preview.ShouldBe(new PreviewDto("# a", null, null));
        dtos["text"].Preview.ShouldBe(new PreviewDto(null, "plain", null));
        dtos["image"].Preview.ShouldBe(new PreviewDto(null, null, @"C:\p\c.png"));
        dtos["all"].Preview.ShouldBe(new PreviewDto("m", "t", @"C:\i.png"));
        dtos["none"].Preview.ShouldBeNull();
    }

    private sealed class FallbackPlugin : IQueryHandler, IFallbackHandler
    {
        public IAsyncEnumerable<PluginResult> QueryAsync(PluginQuery query, CancellationToken ct) =>
            Yield(R("q", $"query:{query.Reason}:{query.Text}"));

        public IAsyncEnumerable<PluginResult> FallbackAsync(PluginQuery query, CancellationToken ct) =>
            Yield(R("f", $"fallback:{query.Reason}:{query.Text}"));
    }

    private sealed class OnlyFallbackPlugin : IFallbackHandler
    {
        public IAsyncEnumerable<PluginResult> FallbackAsync(PluginQuery query, CancellationToken ct) =>
            Yield(R("f", "fallback:" + query.Text));
    }

    private static Task<QueryResult> QueryWithReasonAsync(Session s, string reason, string text = "x") =>
        s.Ignis.RequestAsync(
            ProtocolInfo.Query,
            new QueryParams("q1", text, null, reason),
            ProtocolJsonContext.Default.QueryParams,
            ProtocolJsonContext.Default.QueryResult,
            TestContext.Current.CancellationToken);

    [Fact]
    public async Task AFallbackQuery_GoesToTheFallbackHandler()
    {
        var s = await StartInitialized(new FallbackPlugin());

        var fallback = await Within(QueryWithReasonAsync(s, "fallback", "abc"));
        var global = await Within(QueryWithReasonAsync(s, "global", "abc"));

        fallback.Results.Single().Title.ShouldBe("fallback:fallback:abc");
        fallback.Done.ShouldBeTrue();
        global.Results.Single().Title.ShouldBe("query:global:abc");
    }

    [Fact]
    public async Task AFallbackOnlyPlugin_AnswersAFallbackQuery_AndNothingToOtherQueries()
    {
        var s = await StartInitialized(new OnlyFallbackPlugin());

        var fallback = await Within(QueryWithReasonAsync(s, "fallback", "abc"));
        var keyword = await Within(QueryWithReasonAsync(s, "keyword", "abc"));

        fallback.Results.Single().Title.ShouldBe("fallback:abc");
        keyword.Results.ShouldBeEmpty();
        keyword.Done.ShouldBeTrue();
    }

    [Fact]
    public async Task APluginWithAFallbackHandler_SaysSoAtTheHandshake()
    {
        var withFallback = Start(new FallbackPlugin());
        var onlyFallback = Start(new OnlyFallbackPlugin());
        var without = Start(new QueryPlugin((_, _) => Yield()));

        (await InitializeAsync(withFallback)).Capabilities.Fallback.ShouldBeTrue();
        (await InitializeAsync(onlyFallback)).Capabilities.Fallback.ShouldBeTrue();
        (await InitializeAsync(without)).Capabilities.Fallback.ShouldBeFalse();
    }

    [Fact]
    public async Task AFallbackQuery_ToAPluginWithoutAFallbackHandler_GoesToQueryAsync()
    {
        var s = await StartInitialized(new QueryPlugin((q, _) => Yield(R("q", $"{q.Reason}:{q.Text}"))));

        var answer = await Within(QueryWithReasonAsync(s, "fallback", "abc"));

        answer.Results.Single().Title.ShouldBe("fallback:abc");
    }

    [Fact]
    public async Task AnExplicitlyMarkedDefaultAction_IsTheOnlyDefault()
    {
        var result = new PluginResult("r1", "x")
        {
            Actions = [PluginAction.Copy("a"), PluginAction.Copy("b") with { IsDefault = true }],
        };
        var s = await StartInitialized(new QueryPlugin((_, _) => Yield(result)));

        var actions = (await Within(QueryAsync(s))).Results.Single().Actions!;

        actions.Select(a => a.Default).ShouldBe([false, true]);
        actions.Select(a => a.Id).Distinct().Count().ShouldBe(2);
    }

    // ---- logging and shutdown --------------------------------------------------------------------

    private sealed class LoggingPlugin : IPluginStartup
    {
        public IPluginLogger? Logger;

        public Task StartAsync(PluginContext context, CancellationToken ct)
        {
            Logger = context.Logger;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Logger_SendsLogNotifications()
    {
        var plugin = new LoggingPlugin();
        await StartInitialized(plugin);

        plugin.Logger!.Debug("d");
        plugin.Logger.Info("i");
        plugin.Logger.Warn("x");
        plugin.Logger.Error("e", new InvalidOperationException("why"));

        await Eventually(() => _logs.Count == 4);
        var logs = _logs.ToArray();
        logs[0].ShouldBe(new LogParams("debug", "d", null));
        logs[1].ShouldBe(new LogParams("info", "i", null));
        logs[2].ShouldBe(new LogParams("warn", "x", null));
        logs[3].Level.ShouldBe("error");
        logs[3].Exception.ShouldNotBeNull().ShouldContain("why");
    }

    private sealed class LogInQueryPlugin(int length) : IPluginStartup, IQueryHandler
    {
        private IPluginLogger? _logger;

        public Task StartAsync(PluginContext context, CancellationToken ct)
        {
            _logger = context.Logger;
            return Task.CompletedTask;
        }

        public IAsyncEnumerable<PluginResult> QueryAsync(PluginQuery query, CancellationToken ct)
        {
            _logger!.Info(new string('x', length));
            return Yield(R("r1", "done"));
        }
    }

    [Fact]
    public async Task ALogLineOverTheLimit_IsReplacedByAShortLine_AndThePluginKeepsRunning()
    {
        var s = await StartInitialized(new LogInQueryPlugin(5_000_000));

        var result = await Within(QueryAsync(s));

        result.Results.Single().Title.ShouldBe("done");
        await Eventually(() => _logs.Any(l => l.Level == "warn"));
        var log = _logs.Single();
        log.Level.ShouldBe("warn");
        log.Message.ShouldBe("A log message of 5000000 characters was too large to send and was left out.");
    }

    private sealed class DisposablePlugin : IQueryHandler, IAsyncDisposable
    {
        public volatile bool Disposed;

        public IAsyncEnumerable<PluginResult> QueryAsync(PluginQuery query, CancellationToken ct) => Yield();

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void RunOverStreamsAsync_IsPublic_SoAPluginCanBeTestedWithoutIgnis()
    {
        var method = typeof(SdkHost).GetMethod(
            "RunOverStreamsAsync", [typeof(object), typeof(Stream), typeof(Stream), typeof(CancellationToken)]);
        method.ShouldNotBeNull().IsPublic.ShouldBeTrue();
    }

    [Fact]
    public async Task Shutdown_DisposesThePlugin_AndRunAsyncReturns()
    {
        var plugin = new DisposablePlugin();
        var s = await StartInitialized(plugin);

        await Within(s.Ignis.RequestAsync(
            ProtocolInfo.Shutdown,
            new EmptyParams(),
            ProtocolJsonContext.Default.EmptyParams,
            ProtocolJsonContext.Default.EmptyResult,
            TestContext.Current.CancellationToken));

        plugin.Disposed.ShouldBeTrue();
        await s.Plugin.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
    }

    /// <summary>Like a console's stdin: a read does not stop when its token is cancelled.</summary>
    private sealed class DeafStream(Stream inner) : Stream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, CancellationToken.None);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, CancellationToken.None);

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Shutdown_ReturnsEvenWhenTheInputReadIgnoresCancellation()
    {
        var s = Start(new DisposablePlugin(), input => new DeafStream(input));
        await InitializeAsync(s);

        await Within(s.Ignis.RequestAsync(
            ProtocolInfo.Shutdown,
            new EmptyParams(),
            ProtocolJsonContext.Default.EmptyParams,
            ProtocolJsonContext.Default.EmptyResult,
            TestContext.Current.CancellationToken));

        await s.Plugin.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task UnsupportedProtocol_ReturnsEvenWhenTheInputReadIgnoresCancellation()
    {
        var s = Start(new DisposablePlugin(), input => new DeafStream(input));

        await Should.ThrowAsync<JsonRpcException>(InitializeAsync(s, [7]));

        await s.Plugin.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    private static async IAsyncEnumerable<PluginResult> WithAThrowingCancelCallback([EnumeratorCancellation] CancellationToken ct)
    {
        ct.Register(() => throw new InvalidOperationException("bad callback"));
        yield return R("r1", "First");
        await Task.Delay(Timeout.Infinite, ct);
    }

    [Fact]
    public async Task ACancelCallbackThatThrows_DoesNotBreakTheConnection_WhenARequestIsCancelled()
    {
        var s = await StartInitialized(new QueryPlugin((q, ct) =>
            q.Text == "hang" ? WithAThrowingCancelCallback(ct) : Yield(R("r1", "fine"))));
        using var cancel = new CancellationTokenSource();

        var hung = QueryAsync(s, "hang", "q1", cancel.Token);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(hung);

        var next = await Within(QueryAsync(s, "ok", "q2"));
        next.Results.Single().Title.ShouldBe("fine");
        await Eventually(() => _logs.Any(l => l.Exception != null && l.Exception.Contains("bad callback")));
    }

    private sealed class ThrowingCallbackPlugin : IQueryHandler, IAsyncDisposable
    {
        public volatile bool Disposed;

        public IAsyncEnumerable<PluginResult> QueryAsync(PluginQuery query, CancellationToken ct) =>
            WithAThrowingCancelCallback(ct);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task ACancelCallbackThatThrows_DoesNotStopShutdown()
    {
        var plugin = new ThrowingCallbackPlugin();
        var s = await StartInitialized(plugin);
        (await Within(QueryAsync(s))).Done.ShouldBeFalse();

        await Within(s.Ignis.RequestAsync(
            ProtocolInfo.Shutdown,
            new EmptyParams(),
            ProtocolJsonContext.Default.EmptyParams,
            ProtocolJsonContext.Default.EmptyResult,
            TestContext.Current.CancellationToken));

        plugin.Disposed.ShouldBeTrue();
        await s.Plugin.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    // ---- action ids ------------------------------------------------------------------------------

    [Fact]
    public void BuiltInActions_GetReservedIds_ThatNeverCollideWithCustomOnes()
    {
        var dto = new PluginResult("r", "t")
        {
            Actions = [PluginAction.Copy("a"), PluginAction.Custom("copy", "Mine"), PluginAction.Copy("b"), PluginAction.Open("x")],
        }.ToDto();

        dto.Actions!.Select(a => a.Id).ShouldBe(["$copy", "copy", "$copy.1", "$open"]);
    }

    [Fact]
    public void ACustomActionsId_IsNeverRenamed()
    {
        var dto = new PluginResult("r", "t")
        {
            Actions = [PluginAction.Custom("go", "Go"), PluginAction.Custom("go.1", "Other")],
        }.ToDto();

        dto.Actions!.Select(a => a.Id).ShouldBe(["go", "go.1"]);
    }

    [Fact]
    public void TwoCustomActionsWithTheSameId_AreRejected()
    {
        var result = new PluginResult("r", "t")
        {
            Actions = [PluginAction.Custom("go", "Go"), PluginAction.Custom("go", "Again")],
        };

        Should.Throw<ArgumentException>(() => result.ToDto());
    }

    [Fact]
    public void ACustomIdWithTheReservedPrefix_IsRejected()
    {
        Should.Throw<ArgumentException>(() => PluginAction.Custom("$copy", "Sneaky"));
    }

    private sealed class SyncDisposablePlugin : IDisposable
    {
        public volatile bool Disposed;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task WhenTheInputEnds_ThePluginIsDisposed_AndRunAsyncReturns()
    {
        var plugin = new SyncDisposablePlugin();
        var s = await StartInitialized(plugin);

        await s.IgnisOutput.DisposeAsync();

        await s.Plugin.WaitAsync(Wait, TestContext.Current.CancellationToken);
        plugin.Disposed.ShouldBeTrue();
    }
}
